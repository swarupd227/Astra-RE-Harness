using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Astra.Api.Llm;
using Astra.Api.Llm.CleanArchitecture;
using Astra.Api.Llm.Prompts;
using Astra.Api.Persistence.Entities;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Options;

namespace Astra.Api.Assembly;

/// <summary>One line-range edit: lines <c>StartLine..EndLine</c> (1-based, inclusive) of <c>Path</c>, which read <c>Original</c>, become <c>Replacement</c>.</summary>
public sealed record ReconcileEdit(string Path, int StartLine, int EndLine, string Original, string Replacement, string Reason);

/// <summary>What one reconcile call is given: one file that does not compile in the assembled application, its errors, and the declarations they name.</summary>
public sealed record ReconcileRequest(string Path, string Content, IReadOnlyList<CleanLayers.CompileError> Errors, string Declarations);

/// <summary>The edits a reconcile call proposed, the call record to store (null without a model), and why it failed when it did.</summary>
public sealed record ReconcileAnswer(IReadOnlyList<ReconcileEdit> Edits, LlmCall? Call, string? Error = null);

/// <summary>
/// Units of one application are converted one at a time, each against stubs of the others; assembled, a caller's code
/// can disagree with the callee's real conversion (a stub took <c>short</c>, the real routine takes an enum; a stub made
/// an array field a method). Reconciling adapts the call sites to the real declarations, one file at a time.
/// </summary>
public interface IAssemblyReconciler
{
    string Name { get; }
    Task<ReconcileAnswer> ReconcileAsync(ReconcileRequest request, CancellationToken ct);
}

/// <summary>Without a model (mock provider, e2e): proposes nothing, so the assembly reports its compile errors as before.</summary>
public sealed class MockAssemblyReconciler : IAssemblyReconciler
{
    public string Name => "mock";
    public Task<ReconcileAnswer> ReconcileAsync(ReconcileRequest request, CancellationToken ct) => Task.FromResult(new ReconcileAnswer([], null));
}

/// <summary>The pure parts of reconciling: which files may change, what the errors name, and applying checked edits.</summary>
public static class AssemblyReconcile
{
    public const int MaxEditLines = 30;
    private const int MaxDeclarationChars = 30_000;

    /// <summary>The files an edit may touch: the application's C# under src/, never the runtime, the host, provenance, pages or tests.</summary>
    public static bool Editable(string path) =>
        path.StartsWith("src/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.Ordinal)
        && !path.StartsWith("src/Vb6Runtime/", StringComparison.Ordinal) && !path.StartsWith("src/Host/", StringComparison.Ordinal)
        && path != "src/Provenance.cs";

    private static readonly Regex Quoted = new(@"'([^']+)'", RegexOptions.Compiled);
    private static readonly Regex Identifier = new(@"\b[A-Za-z_][A-Za-z0-9_]*\b", RegexOptions.Compiled);
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "if", "else", "return", "new", "null", "true", "false", "string", "short", "int", "long", "bool", "double", "float",
        "decimal", "object", "var", "void", "static", "public", "private", "internal", "ref", "out", "in", "default", "this",
        "for", "foreach", "while", "do", "switch", "case", "break", "continue", "try", "catch", "finally", "throw", "using",
        "namespace", "class", "struct", "enum", "char", "byte", "is", "as", "typeof", "Strings", "Conversion", "Vb", "Err",
    };

    /// <summary>The names the errors are about: quoted in their messages, and the identifiers on the lines they point at.</summary>
    public static IReadOnlySet<string> NamesIn(IEnumerable<CleanLayers.CompileError> errors, IReadOnlyDictionary<string, string> files)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in errors)
        {
            foreach (Match q in Quoted.Matches(e.Message))
                foreach (Match id in Identifier.Matches(q.Groups[1].Value))
                    names.Add(id.Value);
            if (files.TryGetValue(e.Path, out var content) && LineAt(content, e.Line) is { } line)
                foreach (Match id in Identifier.Matches(line))
                    names.Add(id.Value);
        }
        names.ExceptWith(Keywords);
        return names;
    }

    /// <summary>
    /// The declarations of <paramref name="names"/> anywhere in the application (signatures, no bodies), each with its
    /// file and line, so a call site can be adapted to the real member. A type is shown with its members.
    /// </summary>
    public static string Declarations(IReadOnlyDictionary<string, string> files, IReadOnlySet<string> names)
    {
        var sb = new StringBuilder();
        foreach (var (path, content) in files.OrderBy(f => f.Key.StartsWith("src/Stubs/", StringComparison.Ordinal)).ThenBy(f => f.Key, StringComparer.Ordinal))
        {
            if (!path.EndsWith(".cs", StringComparison.Ordinal) || !path.StartsWith("src/", StringComparison.Ordinal)) continue;
            var root = CSharpSyntaxTree.ParseText(content).GetCompilationUnitRoot();
            foreach (var t in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                var lineOf = (Microsoft.CodeAnalysis.SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                var typeKind = t switch { EnumDeclarationSyntax => "enum", TypeDeclarationSyntax td => td.Keyword.Text, _ => "type" };
                if (names.Contains(t.Identifier.Text))
                {
                    sb.Append($"// {path}:{lineOf(t)}\n{t.Modifiers} {typeKind} {t.Identifier.Text}{t.BaseList} {{".Trim()).Append('\n');
                    if (t is EnumDeclarationSyntax e) sb.Append("    ").Append(string.Join(", ", e.Members.Select(m => m.ToString().Trim()))).Append('\n');
                    else if (t is TypeDeclarationSyntax td)
                        foreach (var m in td.Members.Take(60))
                            if (CleanLayers.Signature(m) is { } s) sb.Append("    ").Append(s).Append('\n');
                    sb.Append("}\n");
                    continue;
                }
                if (t is not TypeDeclarationSyntax owner) continue;
                foreach (var m in owner.Members)
                {
                    var name = m switch
                    {
                        MethodDeclarationSyntax x => x.Identifier.Text,
                        PropertyDeclarationSyntax x => x.Identifier.Text,
                        FieldDeclarationSyntax x => x.Declaration.Variables.Select(v => v.Identifier.Text).FirstOrDefault(names.Contains),
                        _ => null,
                    };
                    if (name is null || !names.Contains(name) || CleanLayers.Signature(m) is not { } sig) continue;
                    sb.Append($"// {path}:{lineOf(m)} in {typeKind} {owner.Identifier.Text}\n").Append(sig).Append('\n');
                }
            }
            if (sb.Length > MaxDeclarationChars) { sb.Append("// … (more declarations not shown)\n"); break; }
        }
        return sb.Length == 0 ? "(none found: the names are not declared anywhere in the application)" : sb.ToString();
    }

    /// <summary>The file with every line numbered (<c>  12| code</c>), as the model is shown it.</summary>
    public static string Numbered(string content)
    {
        var lines = Lines(content);
        var width = lines.Length.ToString().Length;
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Length; i++) sb.Append((i + 1).ToString().PadLeft(width)).Append("| ").Append(lines[i]).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Applies the edits that check out: an editable file the application has, a range inside it of at most
    /// <see cref="MaxEditLines"/> lines, an <c>Original</c> that matches those lines (whitespace aside), and no overlap with
    /// an edit already accepted. Each file's edits are applied bottom up so line numbers stay true. Returns the new
    /// files and, per edit, whether it was applied and why not.
    /// </summary>
    public static (Dictionary<string, string> Files, IReadOnlyList<(ReconcileEdit Edit, string? Rejected)> Outcomes) Apply(
        IReadOnlyDictionary<string, string> files, IEnumerable<ReconcileEdit> edits)
    {
        var result = new Dictionary<string, string>(files, StringComparer.Ordinal);
        var outcomes = new List<(ReconcileEdit, string?)>();
        var accepted = new List<ReconcileEdit>();
        foreach (var e in edits)
        {
            string? why = null;
            if (!Editable(e.Path)) why = "not a file an edit may change";
            else if (!files.TryGetValue(e.Path, out var content)) why = "no such file";
            else
            {
                var lines = Lines(content);
                if (e.StartLine < 1 || e.EndLine < e.StartLine || e.EndLine > lines.Length) why = "line range outside the file";
                else if (e.EndLine - e.StartLine + 1 > MaxEditLines) why = $"more than {MaxEditLines} lines";
                else if (Squash(string.Join("\n", lines[(e.StartLine - 1)..e.EndLine])) != Squash(e.Original)) why = "the original text does not match those lines";
                else if (accepted.Any(a => a.Path == e.Path && a.StartLine <= e.EndLine && e.StartLine <= a.EndLine)) why = "overlaps another edit";
            }
            outcomes.Add((e, why));
            if (why is null) accepted.Add(e);
        }
        foreach (var group in accepted.GroupBy(a => a.Path))
        {
            var lines = Lines(result[group.Key]).ToList();
            foreach (var e in group.OrderByDescending(a => a.StartLine))
            {
                lines.RemoveRange(e.StartLine - 1, e.EndLine - e.StartLine + 1);
                lines.InsertRange(e.StartLine - 1, Lines(e.Replacement.TrimEnd('\r', '\n')));
            }
            result[group.Key] = string.Join("\n", lines) + "\n";
        }
        return (result, outcomes);
    }

    /// <summary>The tool input's edits; anything malformed is skipped.</summary>
    public static IReadOnlyList<ReconcileEdit> ParseEdits(string toolInputJson, string defaultPath)
    {
        var result = new List<ReconcileEdit>();
        try
        {
            using var doc = JsonDocument.Parse(toolInputJson);
            if (!doc.RootElement.TryGetProperty("edits", out var edits) || edits.ValueKind != JsonValueKind.Array) return result;
            foreach (var e in edits.EnumerateArray())
            {
                string Str(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                int Int(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
                if (!e.TryGetProperty("replacement", out var r) || r.ValueKind != JsonValueKind.String) continue;
                var path = Str("path");
                result.Add(new ReconcileEdit(path.Length == 0 ? defaultPath : path.Replace('\\', '/'), Int("startLine"), Int("endLine"),
                    Str("original"), r.GetString()!, Str("reason")));
            }
        }
        catch (JsonException) { }
        return result;
    }

    /// <summary>A markdown section listing what reconciling changed, appended to ASSEMBLY.md.</summary>
    public static string Describe(IReadOnlyList<(int Round, ReconcileEdit Edit)> applied, int errorsBefore, int errorsAfter, IReadOnlyList<string> notes)
    {
        var sb = new StringBuilder("\n## Reconciled at assembly\n\n");
        sb.Append("Each unit was converted against stubs of the others; these call sites were adapted to the real conversions so the ")
          .Append($"application builds ({errorsBefore} compile error line(s) before, {errorsAfter} after). Behaviour is not changed: only call shapes.\n\n");
        foreach (var (round, e) in applied)
            sb.Append($"- round {round}: `{e.Path}` lines {e.StartLine}–{e.EndLine}: {(e.Reason.Length > 0 ? e.Reason : "adapted to the real declaration")}\n");
        foreach (var n in notes) sb.Append("- ").Append(n).Append('\n');
        return sb.ToString();
    }

    private static string[] Lines(string content)
    {
        var l = content.Replace("\r\n", "\n").Split('\n');
        return l.Length > 1 && l[^1].Length == 0 ? l[..^1] : l;
    }

    private static string? LineAt(string content, int line) => Lines(content) is var l && line >= 1 && line <= l.Length ? l[line - 1] : null;

    private static string Squash(string s) => Regex.Replace(s, @"\s+", "");
}

/// <summary>
/// One forced tool call per failing file (Sonnet, temperature 0, system block cached) through the shared Anthropic
/// send and rate limiter. The answer is line-range edits, checked against the file before any is applied.
/// </summary>
public sealed class AnthropicAssemblyReconciler : IAssemblyReconciler
{
    private const string ToolName = "emit_reconcile_edits";

    private readonly IHttpClientFactory _httpFactory;
    private readonly AnthropicOptions _anthropic;
    private readonly AnthropicRateLimiter _limiter;
    private readonly PromptLibrary _prompts;
    private readonly ILogger<AnthropicAssemblyReconciler> _log;

    public AnthropicAssemblyReconciler(IHttpClientFactory httpFactory, IOptions<AnthropicOptions> anthropic, AnthropicRateLimiter limiter,
        PromptLibrary prompts, ILogger<AnthropicAssemblyReconciler> log)
    {
        _httpFactory = httpFactory;
        _anthropic = anthropic.Value;
        _limiter = limiter;
        _prompts = prompts;
        _log = log;
    }

    public string Name => "anthropic";

    public async Task<ReconcileAnswer> ReconcileAsync(ReconcileRequest r, CancellationToken ct)
    {
        var prompt = _prompts.GetLatest("common", FaithfulConversion.Stack, "assembly-reconcile")
                     ?? throw new InvalidOperationException("The reconcile prompt (common/dotnet10-faithful/assembly-reconcile) is missing.");
        var rendered = _prompts.Render(prompt, new Dictionary<string, string?>
        {
            ["path"] = r.Path,
            ["errors"] = string.Join("\n", r.Errors.Select(e => $"{e.Path}({e.Line}): {e.Code}: {e.Message}")),
            ["file"] = AssemblyReconcile.Numbered(r.Content),
            ["declarations"] = r.Declarations,
            ["maxLines"] = AssemblyReconcile.MaxEditLines.ToString(),
        });

        Dictionary<string, object?> Prop(string type) => new() { ["type"] = type };
        var body = new Dictionary<string, object?>
        {
            ["model"] = _anthropic.Model,
            ["max_tokens"] = 16_000,
            ["temperature"] = 0,
            ["system"] = new[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = rendered.System, ["cache_control"] = new { type = "ephemeral" } } },
            ["tools"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["name"] = ToolName,
                    ["description"] = "Line-range edits that make the file compile against the real declarations, without changing behaviour.",
                    ["input_schema"] = new Dictionary<string, object?>
                    {
                        ["type"] = "object",
                        ["required"] = new[] { "edits" },
                        ["properties"] = new Dictionary<string, object?>
                        {
                            ["edits"] = new Dictionary<string, object?>
                            {
                                ["type"] = "array",
                                ["items"] = new Dictionary<string, object?>
                                {
                                    ["type"] = "object",
                                    ["required"] = new[] { "path", "startLine", "endLine", "original", "replacement", "reason" },
                                    ["properties"] = new Dictionary<string, object?>
                                    {
                                        ["path"] = Prop("string"),
                                        ["startLine"] = Prop("integer"),
                                        ["endLine"] = Prop("integer"),
                                        ["original"] = Prop("string"),
                                        ["replacement"] = Prop("string"),
                                        ["reason"] = Prop("string"),
                                    },
                                },
                            },
                        },
                    },
                },
            },
            ["tool_choice"] = new Dictionary<string, object?> { ["type"] = "tool", ["name"] = ToolName },
            ["messages"] = new[] { new Dictionary<string, object?> { ["role"] = "user", ["content"] = rendered.User } },
        };

        var sw = Stopwatch.StartNew();
        string responseBody;
        try
        {
            var http = _httpFactory.CreateClient("anthropic-scaffold-generate");
            var response = await AnthropicHttp.SendWithRetryAsync(
                http, () => AnthropicHttp.BuildMessagesRequest(_anthropic, JsonSerializer.Serialize(body)),
                _limiter, cacheKey: $"assembly-reconcile:{prompt.Version}", _log, ct, maxAttempts: 3);
            responseBody = response.Body;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Reconcile call failed for {Path}", r.Path);
            return new ReconcileAnswer([], null, ex.Message);
        }
        sw.Stop();

        using var doc = JsonDocument.Parse(responseBody);
        var usage = AnthropicHttp.ReadUsage(doc.RootElement);
        var modelUsed = usage.Model ?? _anthropic.Model;
        var call = new LlmCall
        {
            Id = Guid.NewGuid(),
            Provider = "anthropic",
            Model = modelUsed,
            PromptTemplateId = prompt.PromptId,
            PromptTemplateVersion = prompt.Version,
            ProviderConfigVersion = "assembly-reconcile",
            InputTokens = usage.InputTokens,
            OutputTokens = usage.OutputTokens,
            CacheReadTokens = usage.CacheReadTokens,
            CacheCreationTokens = usage.CacheCreationTokens,
            LatencyMs = sw.ElapsedMilliseconds,
            CostUsd = ModelPricing.Estimate("anthropic", modelUsed, usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheCreationTokens),
            Status = "success",
            CalledAt = DateTimeOffset.UtcNow,
        };
        var stop = doc.RootElement.TryGetProperty("stop_reason", out var sr) ? sr.GetString() : null;
        if (stop == "max_tokens")
            return new ReconcileAnswer([], call, $"the answer ran out of output ({usage.OutputTokens:N0} tokens)");
        return new ReconcileAnswer(AssemblyReconcile.ParseEdits(AnthropicHttp.ReadToolInput(doc.RootElement) ?? "{}", r.Path), call);
    }
}
