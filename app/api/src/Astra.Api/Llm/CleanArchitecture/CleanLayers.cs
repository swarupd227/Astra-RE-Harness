using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Astra.Api.Llm.CleanArchitecture;

/// <summary>
/// The pure rules of the Clean Architecture stage, which turns a green 1:1 (<c>dotnet10-faithful</c>) package into a
/// layered one (<see cref="TargetStack"/>). Only the unit's own class files are rewritten — each into a facade with the
/// same public surface plus new files under <c>src/Domain|Application|Infrastructure/&lt;Class&gt;/</c> — so the 1:1
/// claim tests, the runtime, the stubs, the pages and the project files are carried over byte for byte and the same
/// tests judge the layered code. A part that never compiles falls back to its 1:1 file. Everything here is pure.
/// </summary>
public static class CleanLayers
{
    /// <summary>The target stack of a layered package (a scaffold row of its own; the 1:1 row is the reference).</summary>
    public const string TargetStack = "dotnet10-clean";

    public static readonly string[] Layers = ["Domain", "Application", "Infrastructure"];

    /// <summary>True for a stack a layered package can be made from.</summary>
    public static bool CanRestructure(string? targetStack) =>
        targetStack is not null && targetStack.StartsWith("dotnet10-faithful", StringComparison.OrdinalIgnoreCase);

    public static bool IsLayered(string? targetStack) =>
        string.Equals(targetStack, TargetStack, StringComparison.OrdinalIgnoreCase);

    private static readonly Regex OwnFile = new(@"^src/(?<cls>[A-Za-z_][A-Za-z0-9_]*)(?:\.Part(?<n>\d+))?\.cs$", RegexOptions.Compiled);

    /// <summary>One file of the unit's own class, in the order it is restructured (the declarations file first).</summary>
    public sealed record OwnPart(int Number, string Path, string ClassName);

    /// <summary>
    /// The unit's own class files: <c>src/X.cs</c> and <c>src/X.PartN.cs</c> of the class most files belong to (not
    /// Provenance, the runtime, stubs, exemplars or pages), declarations file first, then parts by number.
    /// </summary>
    public static IReadOnlyList<OwnPart> OwnParts(IReadOnlyDictionary<string, string> files)
    {
        var own = files.Keys
            .Select(p => (Path: p, M: OwnFile.Match(p)))
            .Where(x => x.M.Success && x.Path != "src/Provenance.cs")
            .Select(x => (x.Path, Cls: x.M.Groups["cls"].Value, N: x.M.Groups["n"].Success ? int.Parse(x.M.Groups["n"].Value) : 1))
            .ToList();
        if (own.Count == 0) return [];
        var cls = own.GroupBy(x => x.Cls).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
        return own.Where(x => x.Cls == cls).OrderBy(x => x.N).ThenBy(x => x.Path.Length)
            .Select((x, i) => new OwnPart(i + 1, x.Path, cls)).ToList();
    }

    /// <summary>The folder a part's layered files must sit in: <c>src/&lt;Layer&gt;/&lt;Class&gt;/</c>.</summary>
    public static bool IsLayerPath(string path, string className) =>
        Layers.Any(l => path.StartsWith($"src/{l}/{className}/", StringComparison.Ordinal))
        && path.EndsWith(".cs", StringComparison.Ordinal) && !path.Contains("..", StringComparison.Ordinal);

    public static string? LayerOf(string path) =>
        Layers.FirstOrDefault(l => path.StartsWith($"src/{l}/", StringComparison.Ordinal));

    /// <summary>
    /// What a part's answer may change: its own facade file (exactly its path) and new files in its class's layer
    /// folders. Anything else — tests, runtime, stubs, project files, another part's file — is dropped and named.
    /// </summary>
    public static (Dictionary<string, string> Accepted, List<string> Dropped) Accept(
        IEnumerable<(string Path, string Content)> answer, OwnPart part)
    {
        var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
        var dropped = new List<string>();
        foreach (var (raw, content) in answer)
        {
            var path = raw.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(content)) { dropped.Add(path); continue; }
            if (path == part.Path || IsLayerPath(path, part.ClassName)) accepted[path] = content;
            else dropped.Add(path);
        }
        return (accepted, dropped);
    }

    /// <summary>
    /// The declarations a set of files makes — namespace, type headers and member signatures, no bodies — so a later
    /// part reuses the types and members earlier parts wrote instead of redeclaring them.
    /// </summary>
    public static string Outline(IEnumerable<KeyValuePair<string, string>> files)
    {
        var sb = new StringBuilder();
        foreach (var (path, content) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var root = CSharpSyntaxTree.ParseText(content).GetCompilationUnitRoot();
            sb.Append("// ").Append(path).Append('\n');
            var ns = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();
            if (ns is not null) sb.Append("namespace ").Append(ns).Append(";\n");
            foreach (var t in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                var keyword = t switch
                {
                    EnumDeclarationSyntax => "enum",
                    RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record",
                    TypeDeclarationSyntax td => td.Keyword.Text,
                    _ => "type",
                };
                sb.Append($"{t.Modifiers} {keyword} {t.Identifier.Text}{(t as TypeDeclarationSyntax)?.TypeParameterList}{t.BaseList}".Trim()).Append(" {\n");
                if (t is EnumDeclarationSyntax e)
                    sb.Append("    ").Append(string.Join(", ", e.Members.Select(m => m.Identifier.Text))).Append('\n');
                else if (t is TypeDeclarationSyntax td)
                    foreach (var m in td.Members)
                        if (Signature(m) is { } s) sb.Append("    ").Append(s).Append('\n');
                sb.Append("}\n");
            }
        }
        return sb.ToString();
    }

    internal static string? Signature(MemberDeclarationSyntax m) => m switch
    {
        MethodDeclarationSyntax x => $"{x.Modifiers} {x.ReturnType} {x.Identifier}{x.TypeParameterList}{x.ParameterList};".Trim(),
        ConstructorDeclarationSyntax x => $"{x.Modifiers} {x.Identifier}{x.ParameterList};".Trim(),
        PropertyDeclarationSyntax x => $"{x.Modifiers} {x.Type} {x.Identifier} {{ {(x.AccessorList is null ? "get;" : string.Join(" ", x.AccessorList.Accessors.Select(a => a.Keyword.Text + ";")))} }}".Trim(),
        FieldDeclarationSyntax x => $"{x.Modifiers} {x.Declaration.Type} {string.Join(", ", x.Declaration.Variables.Select(v => v.Identifier.Text))};".Trim(),
        _ => null,
    };

    private static readonly Regex ErrorLine = new(
        @"(?<file>[^\s:(]+\.cs)\((?<line>\d+),(?<col>\d+)\):\s*error\s+(?<code>CS\d+):\s*(?<msg>[^\[\r\n]*)", RegexOptions.Compiled);

    /// <summary>A compile error, its file given as a package path when the log's path ends with one.</summary>
    public sealed record CompileError(string Path, int Line, string Code, string Message);

    public static IReadOnlyList<CompileError> Errors(string log, IEnumerable<string> packagePaths)
    {
        var paths = packagePaths.OrderByDescending(p => p.Length).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<CompileError>();
        foreach (Match m in ErrorLine.Matches(log))
        {
            var file = m.Groups["file"].Value.Replace('\\', '/');
            var path = paths.FirstOrDefault(p => file.EndsWith("/" + p, StringComparison.Ordinal) || file == p) ?? file;
            var e = new CompileError(path, int.Parse(m.Groups["line"].Value), m.Groups["code"].Value, m.Groups["msg"].Value.Trim());
            if (seen.Add($"{e.Path}:{e.Line}:{e.Code}:{e.Message}")) result.Add(e);
        }
        return result;
    }

    /// <summary>
    /// The package to compile: the 1:1 files, with each restructured part's facade in place of its file and its layer
    /// files added. Parts not in <paramref name="restructured"/> keep their 1:1 file (the fallback).
    /// </summary>
    public static Dictionary<string, string> Compose(IReadOnlyDictionary<string, string> original,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> restructured, IReadOnlyList<OwnPart> parts)
    {
        var files = new Dictionary<string, string>(original, StringComparer.Ordinal);
        foreach (var part in parts)
        {
            if (!restructured.TryGetValue(part.Number, out var written)) continue;
            foreach (var (path, content) in written)
                if (path == part.Path || IsLayerPath(path, part.ClassName)) files[path] = content;
        }
        return files;
    }

    /// <summary>The parts whose files (their facade or a layer file they wrote) the errors are in.</summary>
    public static IReadOnlySet<int> PartsWithErrors(IEnumerable<CompileError> errors,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> restructured, IReadOnlyList<OwnPart> parts)
    {
        var owner = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            owner[part.Path] = part.Number;
            if (restructured.TryGetValue(part.Number, out var written))
                foreach (var path in written.Keys) owner.TryAdd(path, part.Number);
        }
        return errors.Select(e => owner.TryGetValue(e.Path, out var n) ? n : 0).Where(n => n > 0 && restructured.ContainsKey(n)).ToHashSet();
    }

    /// <summary>One converted routine as it sits in the layered code: layer, file, member and the VB6 lines it came from.</summary>
    public sealed record MapRow(string Layer, string File, string Member, string SourceUnit, string Routine, int LineStart, int LineEnd);

    /// <summary>
    /// Layered member → 1:1 routine → source lines, read from the <c>[SourceRoutine]</c> attributes the layered files
    /// carry (each moved routine keeps the attribute of the 1:1 member it came from). Deterministic, not model-written.
    /// </summary>
    public static IReadOnlyList<MapRow> LayerMap(IReadOnlyDictionary<string, string> files)
    {
        var rows = new List<MapRow>();
        foreach (var (path, content) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (LayerOf(path) is not { } layer) continue;
            var root = CSharpSyntaxTree.ParseText(content).GetCompilationUnitRoot();
            foreach (var m in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
            {
                var name = m switch
                {
                    MethodDeclarationSyntax x => x.Identifier.Text,
                    PropertyDeclarationSyntax x => x.Identifier.Text,
                    ConstructorDeclarationSyntax x => x.Identifier.Text,
                    _ => null,
                };
                if (name is null) continue;
                var owner = m.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "";
                foreach (var a in m.AttributeLists.SelectMany(l => l.Attributes))
                {
                    var an = a.Name.ToString();
                    if (an is not ("SourceRoutine" or "SourceRoutineAttribute" or "Faithful.Provenance.SourceRoutine") || a.ArgumentList is not { Arguments.Count: >= 4 } args) continue;
                    string Str(int i) => args.Arguments[i].Expression is LiteralExpressionSyntax l ? l.Token.ValueText : args.Arguments[i].Expression.ToString();
                    int Int(int i) => int.TryParse(Str(i), out var v) ? v : 0;
                    rows.Add(new MapRow(layer, path, $"{owner}.{name}", Str(0), Str(1), Int(2), Int(3)));
                }
            }
        }
        return rows;
    }

    /// <summary>The report written into the layered package as CLEAN-ARCHITECTURE.md.</summary>
    public static string Describe(string className, string sourceScaffoldId, IReadOnlyList<OwnPart> parts,
        IReadOnlySet<int> layeredParts, IReadOnlyList<MapRow> map, IReadOnlyList<string> notes)
    {
        var sb = new StringBuilder();
        sb.Append($"# {className}: clean architecture\n\n");
        sb.Append($"Restructured from the 1:1 package `{sourceScaffoldId}`, which is kept unchanged as the reference. ");
        sb.Append("The class keeps its public surface as a facade (so the 1:1 claim tests run unchanged against this code); ");
        sb.Append("its logic moved into `src/Domain`, `src/Application` and `src/Infrastructure`.\n\n");
        sb.Append($"Parts restructured: {layeredParts.Count} of {parts.Count}.");
        var kept = parts.Where(p => !layeredParts.Contains(p.Number)).Select(p => $"`{p.Path}`").ToList();
        sb.Append(kept.Count == 0 ? "\n\n" : $" Still 1:1 (their restructure did not compile or pass the tests): {string.Join(", ", kept)}.\n\n");
        foreach (var n in notes) sb.Append("- ").Append(n).Append('\n');
        if (notes.Count > 0) sb.Append('\n');
        sb.Append("## Where each routine went\n\n| Layer | Member | File | VB6 routine | Lines |\n|---|---|---|---|---|\n");
        foreach (var r in map.OrderBy(r => Array.IndexOf(Layers, r.Layer)).ThenBy(r => r.Member, StringComparer.Ordinal))
            sb.Append($"| {r.Layer} | `{r.Member}` | `{r.File}` | {r.SourceUnit} · `{r.Routine}` | {r.LineStart}–{r.LineEnd} |\n");
        if (map.Count == 0) sb.Append("| — | (no routine moved) | | | |\n");
        return sb.ToString();
    }
}
