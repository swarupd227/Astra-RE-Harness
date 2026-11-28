using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Astra.Api.Copilot;
using Astra.Api.Llm;
using Astra.Api.Llm.Prompts;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Astra.Api.Validation.Quality;

/// <summary>One finding as the triage agent explains it.</summary>
public sealed record TriageItem(
    string FindingKey, string Rule, string Severity, string Source, string File, int? Line, string Message,
    string Plain, string Impact, string Recommendation, string Rationale,
    /// <summary><c>ai</c> (the triage agent wrote it) or <c>rules</c> (taken from the rule's own text).</summary>
    string WrittenBy,
    QualityTriage.DecisionView? Decision);

/// <summary>The triage of one quality run.</summary>
public sealed record QualityTriage(
    string Schema, Guid RunId, Guid ScaffoldId, string Routine, string Model, decimal CostUsd, DateTimeOffset CreatedAt,
    IReadOnlyList<TriageItem> Items, bool CanDecide)
{
    public const string SchemaId = "quality-triage/v1";
    public sealed record DecisionView(Guid Id, string Kind, string Reason, string By, DateTimeOffset At);
}

/// <summary>
/// The triage agent of the QUALITY gate: for one run, it explains each finding in plain language, says what could go
/// wrong and recommends fix / accept the risk / likely a false positive, so the person deciding (an SME or Admin)
/// does not have to read tool jargon. It is advisory — it never changes a verdict or records a decision. One forced
/// tool call on the support model (Haiku), rate-limited, priced and recorded as an <see cref="LlmCall"/>; items are
/// keyed by the finding's index, unknown indices are dropped and a finding the model skipped is explained from the
/// rule's own text. Without the Anthropic provider (mock, e2e) every item is written from the rule's text.
/// </summary>
public sealed class QualityTriageService
{
    private const string ToolName = "explain_findings";
    public const int MaxFindings = 40;
    private const int ContextLines = 3;
    public static readonly string[] Recommendations = ["fix", "accept-risk", "likely-false-positive"];

    private readonly AppDbContext _db;
    private readonly IBlobClient _blob;
    private readonly IHttpClientFactory _httpFactory;
    private readonly AnthropicOptions _anthropic;
    private readonly AnthropicRateLimiter _limiter;
    private readonly PromptLibrary _prompts;
    private readonly ICopilotBrain _brain;
    private readonly IConfiguration _config;
    private readonly ILogger<QualityTriageService> _log;

    public QualityTriageService(AppDbContext db, IBlobClient blob, IHttpClientFactory httpFactory, IOptions<AnthropicOptions> anthropic,
        AnthropicRateLimiter limiter, PromptLibrary prompts, ICopilotBrain brain, IConfiguration config, ILogger<QualityTriageService> log)
    {
        _db = db;
        _blob = blob;
        _httpFactory = httpFactory;
        _anthropic = anthropic.Value;
        _limiter = limiter;
        _prompts = prompts;
        _brain = brain;
        _config = config;
        _log = log;
    }

    private string Model => _config["Quality:TriageModel"] is { Length: > 0 } m ? m : "claude-haiku-4-5-20251001";

    private bool AiAvailable => _brain.Name == "anthropic" && !string.IsNullOrWhiteSpace(_anthropic.ApiKey)
                                && _prompts.GetLatest("common", "quality", "triage") is not null;

    /// <summary>The finding of a quality run, read back from its metrics.</summary>
    public sealed record RunFinding(string Rule, string Severity, string Category, string Source, string File, int? Line,
        string Message, string Why, string Fix, string Key);

    public static IReadOnlyList<RunFinding> ReadFindings(string? metricsJson)
    {
        var list = new List<RunFinding>();
        if (string.IsNullOrWhiteSpace(metricsJson)) return list;
        using var doc = JsonDocument.Parse(metricsJson);
        if (!doc.RootElement.TryGetProperty("findings", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var f in arr.EnumerateArray())
        {
            string S(string n) => f.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int? line = f.TryGetProperty("line", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : null;
            var key = S("findingKey") is { Length: > 0 } k ? k : QualityDecisions.FindingKey(S("rule"), S("file"), S("message"));
            list.Add(new(S("rule"), S("severity"), S("category"), S("source") is { Length: > 0 } src ? src : "rule", S("file"), line,
                S("message"), S("why"), S("fix"), key));
        }
        return list;
    }

    /// <summary>The latest triage of a run, or null when it has not been triaged.</summary>
    public async Task<QualityTriage?> GetAsync(Guid runId, bool canDecide, CancellationToken ct)
    {
        var row = await _db.QualityTriages.AsNoTracking().Where(t => t.ValidationRunId == runId)
            .OrderByDescending(t => t.CreatedAt).FirstOrDefaultAsync(ct);
        return row is null ? null : await ToTriageAsync(row, canDecide, ct);
    }

    public async Task<QualityTriage> TriageAsync(ValidationRun run, string? actor, bool canDecide, CancellationToken ct)
    {
        var scaffold = await _db.Scaffolds.AsNoTracking().Include(s => s.Spec).ThenInclude(sp => sp!.Subroutine)
            .FirstAsync(s => s.Id == run.ScaffoldId, ct);
        var routine = scaffold.Spec?.Subroutine?.Name ?? scaffold.Id.ToString();
        var findings = Order(ReadFindings(run.MetricsJson)).Take(MaxFindings).ToList();

        var items = new Dictionary<int, (string Plain, string Impact, string Recommendation, string Rationale)>();
        var model = "rule text (no AI)";
        Guid? callId = null;
        var cost = 0m;
        if (findings.Count > 0 && AiAvailable)
        {
            try
            {
                var files = await LoadFilesAsync(scaffold.PackageBlobUri, ct);
                (items, model, callId, cost) = await AskAsync(routine, scaffold.TargetPlatform, findings, files, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Quality triage call failed for run {Run}", run.Id);
                model = $"rule text (the triage agent could not run: {Short(ex.Message)})";
            }
        }

        var result = findings.Select((f, i) =>
        {
            var byAi = items.TryGetValue(i, out var it);
            var (plain, impact, recommendation, rationale) = byAi ? it : Fallback(f);
            return new
            {
                f.Key, f.Rule, f.Severity, f.Source, f.File, f.Line, f.Message,
                Plain = plain, Impact = impact, Recommendation = recommendation, Rationale = rationale, WrittenBy = byAi ? "ai" : "rules",
            };
        }).ToList();
        var row = new QualityTriageRow
        {
            Id = Guid.NewGuid(),
            ValidationRunId = run.Id,
            ScaffoldId = scaffold.Id,
            ItemsJson = JsonSerializer.Serialize(new { schema = QualityTriage.SchemaId, routine, items = result }),
            Model = model.Length <= 100 ? model : model[..100],
            LlmCallId = callId,
            CostUsd = cost,
            CreatedBy = actor,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _db.QualityTriages.Add(row);
        await _db.SaveChangesAsync(ct);
        return await ToTriageAsync(row, canDecide, ct);
    }

    /// <summary>Blocking-weight findings first, then by severity; AI findings after the tools' and rules' of equal weight.</summary>
    internal static IEnumerable<RunFinding> Order(IEnumerable<RunFinding> findings) =>
        findings.OrderBy(f => Array.IndexOf(QualityRules.Severities, f.Severity) is var i && i < 0 ? 99 : i)
            .ThenBy(f => f.Source == "ai" ? 1 : 0).ThenBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line ?? 0);

    /// <summary>The explanation when no model wrote one: the rule's own reason and fix, recommending a fix.</summary>
    internal static (string Plain, string Impact, string Recommendation, string Rationale) Fallback(RunFinding f) =>
        (f.Why.Length > 0 ? f.Why : f.Message,
         f.Severity switch
         {
             "blocker" or "critical" => "Serious: this blocks the quality gate until it is fixed or an SME accepts the risk.",
             "major" => "A likely defect or a real risk if left as it is.",
             _ => "Low: worth fixing, unlikely to hurt users on its own.",
         },
         "fix",
         f.Fix.Length > 0 ? f.Fix : "Change the code so the finding no longer applies.");

    private async Task<QualityTriage> ToTriageAsync(QualityTriageRow row, bool canDecide, CancellationToken ct)
    {
        var decisions = QualityDecisions.Active(await _db.QualityDecisions.AsNoTracking()
            .Where(d => d.ScaffoldId == row.ScaffoldId && d.RevokedAt == null).ToListAsync(ct));
        using var doc = JsonDocument.Parse(row.ItemsJson);
        var routine = doc.RootElement.TryGetProperty("routine", out var r) ? r.GetString() ?? "" : "";
        var items = new List<TriageItem>();
        if (doc.RootElement.TryGetProperty("items", out var arr))
            foreach (var x in arr.EnumerateArray())
            {
                string S(string n) => x.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                int? line = x.TryGetProperty("Line", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : null;
                var key = S("Key");
                var d = decisions.TryGetValue(key, out var dec) ? new QualityTriage.DecisionView(dec.Id, dec.Decision, dec.Reason, dec.DecidedBy, dec.DecidedAt) : null;
                items.Add(new(key, S("Rule"), S("Severity"), S("Source"), S("File"), line, S("Message"), S("Plain"), S("Impact"),
                    S("Recommendation"), S("Rationale"), S("WrittenBy"), d));
            }
        return new(QualityTriage.SchemaId, row.ValidationRunId, row.ScaffoldId, routine, row.Model, row.CostUsd, row.CreatedAt, items, canDecide);
    }

    private async Task<IReadOnlyDictionary<string, string>> LoadFilesAsync(string packageBlobUri, CancellationToken ct)
    {
        var text = await _blob.GetTextAsync(packageBlobUri, ct);
        using var manifest = JsonDocument.Parse(text);
        return manifest.RootElement.GetProperty("files").EnumerateArray()
            .Select(f => (Path: (f.GetProperty("path").GetString() ?? "").Replace('\\', '/'), Content: f.GetProperty("content").GetString() ?? ""))
            .Where(f => f.Path.Length > 0)
            .GroupBy(f => f.Path).ToDictionary(g => g.Key, g => g.First().Content);
    }

    /// <summary>The findings as the triage agent reads them, each with the code around its line.</summary>
    internal static string RenderFindings(IReadOnlyList<RunFinding> findings, IReadOnlyDictionary<string, string> files)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < findings.Count; i++)
        {
            var f = findings[i];
            sb.Append($"### [{i}] {f.Severity} · {f.Source} · {f.Rule} · {f.File}{(f.Line is { } ln ? $":{ln}" : "")}\n");
            sb.Append($"Message: {f.Message}\n");
            if (f.Why.Length > 0) sb.Append($"Tool's reason: {f.Why}\n");
            if (f.Fix.Length > 0) sb.Append($"Suggested fix: {f.Fix}\n");
            if (f.Line is { } line && files.TryGetValue(f.File.Replace('\\', '/'), out var content))
            {
                var lines = content.Replace("\r\n", "\n").Split('\n');
                var from = Math.Max(1, line - ContextLines);
                var to = Math.Min(lines.Length, line + ContextLines);
                sb.Append("```\n");
                for (var n = from; n <= to; n++) sb.Append(n == line ? "> " : "  ").Append(n).Append("| ").Append(lines[n - 1]).Append('\n');
                sb.Append("```\n");
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Keeps one well-formed item per known finding index.</summary>
    internal static Dictionary<int, (string Plain, string Impact, string Recommendation, string Rationale)> ParseItems(string toolInputJson, int findingCount)
    {
        var result = new Dictionary<int, (string, string, string, string)>();
        try
        {
            using var doc = JsonDocument.Parse(toolInputJson);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) return result;
            foreach (var x in arr.EnumerateArray())
            {
                if (!x.TryGetProperty("index", out var ix) || ix.ValueKind != JsonValueKind.Number || !ix.TryGetInt32(out var i)) continue;
                if (i < 0 || i >= findingCount || result.ContainsKey(i)) continue;
                string S(string n) => x.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
                var rec = S("recommendation");
                if (!Recommendations.Contains(rec) || S("plain").Length == 0) continue;
                result[i] = (S("plain"), S("impact"), rec, S("rationale"));
            }
        }
        catch (JsonException) { }
        return result;
    }

    private async Task<(Dictionary<int, (string, string, string, string)>, string, Guid?, decimal)> AskAsync(
        string routine, string targetStack, IReadOnlyList<RunFinding> findings, IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        var prompt = _prompts.GetLatest("common", "quality", "triage")!;
        var rendered = _prompts.Render(prompt, new Dictionary<string, string?>
        {
            ["routineName"] = routine,
            ["targetStack"] = targetStack,
            ["findings"] = RenderFindings(findings, files),
        });
        var str = new Dictionary<string, object?> { ["type"] = "string" };
        var body = new Dictionary<string, object?>
        {
            ["model"] = Model,
            ["max_tokens"] = 8192,
            ["temperature"] = 0,
            ["system"] = new[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = rendered.System, ["cache_control"] = new { type = "ephemeral" } } },
            ["tools"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["name"] = ToolName,
                    ["description"] = "Explain every finding in plain language with a recommendation.",
                    ["input_schema"] = new Dictionary<string, object?>
                    {
                        ["type"] = "object",
                        ["required"] = new[] { "items" },
                        ["properties"] = new Dictionary<string, object?>
                        {
                            ["items"] = new Dictionary<string, object?>
                            {
                                ["type"] = "array",
                                ["items"] = new Dictionary<string, object?>
                                {
                                    ["type"] = "object",
                                    ["required"] = new[] { "index", "plain", "impact", "recommendation", "rationale" },
                                    ["properties"] = new Dictionary<string, object?>
                                    {
                                        ["index"] = new Dictionary<string, object?> { ["type"] = "integer" },
                                        ["plain"] = str, ["impact"] = str, ["rationale"] = str,
                                        ["recommendation"] = new Dictionary<string, object?> { ["type"] = "string", ["enum"] = Recommendations },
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
        var http = _httpFactory.CreateClient("anthropic-copilot");
        var response = await AnthropicHttp.SendWithRetryAsync(
            http, () => AnthropicHttp.BuildMessagesRequest(_anthropic, JsonSerializer.Serialize(body)),
            _limiter, cacheKey: $"quality-triage:{prompt.Version}", _log, ct, maxAttempts: 2);
        sw.Stop();
        using var doc = JsonDocument.Parse(response.Body);
        var input = AnthropicHttp.ReadToolInput(doc.RootElement) ?? "{}";
        var usage = AnthropicHttp.ReadUsage(doc.RootElement);
        var modelUsed = usage.Model ?? Model;
        var cost = ModelPricing.Estimate("anthropic", modelUsed, usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheCreationTokens);
        var call = new LlmCall
        {
            Id = Guid.NewGuid(),
            Provider = "anthropic",
            Model = modelUsed,
            PromptTemplateId = prompt.PromptId,
            PromptTemplateVersion = prompt.Version,
            ProviderConfigVersion = "quality-triage",
            InputTokens = usage.InputTokens,
            OutputTokens = usage.OutputTokens,
            CacheReadTokens = usage.CacheReadTokens,
            CacheCreationTokens = usage.CacheCreationTokens,
            LatencyMs = sw.ElapsedMilliseconds,
            CostUsd = cost,
            Status = "success",
            CalledAt = DateTimeOffset.UtcNow,
        };
        _db.LlmCalls.Add(call);
        await _db.SaveChangesAsync(CancellationToken.None);
        return (ParseItems(input, findings.Count), modelUsed, call.Id, cost);
    }

    private static string Short(string s)
    {
        var i = s.IndexOf("\"message\":\"", StringComparison.Ordinal);
        if (i >= 0) { var rest = s[(i + 11)..]; var end = rest.IndexOf('"'); if (end > 0) return rest[..end]; }
        return s.Length <= 120 ? s : s[..120];
    }
}
