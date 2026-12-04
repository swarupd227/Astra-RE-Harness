using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Astra.Api.Llm.Archetypes;
using Astra.Api.Persistence.Entities;

namespace Astra.Api.Llm;

/// <summary>
/// WS3 Mode A — faithful 1:1 conversion. Instead of substituting one routine
/// into a canonical archetype package (which re-shapes the code into a "REST
/// resource" or an "SMTP wrapper"), the routine's whole source UNIT is
/// converted into one target file: same types, same routine names, same
/// order, same call graph — only the syntax and casing become idiomatic.
/// The unit's signed specs ride along as guardrails (their claims must hold
/// and are cited), so every claim still becomes a named test and the four
/// gates run unchanged.
///
/// The mode is expressed as the target stack <see cref="Stack"/>: that single
/// naming choice reuses the prompt-family fallback, the validators' dotnet
/// branch, the (spec, target) uniqueness of scaffolds, and the target picker
/// in the UI without touching any of them.
/// </summary>
public static class FaithfulConversion
{
    public const string Stack = "dotnet10-faithful";
    public const string Mode = "faithful-1to1";
    public const string PromptKind = "faithful-transform";
    public const string ToolName = "emit_package";

    /// <summary>The archetype file that only shows the model the target
    /// shape; it is never carried into a generated package.</summary>
    public const string ExemplarPath = "src/Unit.cs";

    /// <summary>One call has to return the whole unit; past this many source
    /// lines even the raised output budget is hit and the package would be
    /// cut off mid-file, so the provider refuses up front with a reason.</summary>
    public const int MaxUnitLines = 1200;

    /// <summary>Output budget for a unit (the routine-scale default is 16k):
    /// a 600-line unit with stubs is 15-20k tokens of C#, so the answer is
    /// streamed and allowed 32k unless the configured cap is higher.</summary>
    public const int MaxOutputTokens = 32768;

    /// <summary>Every placeholder the faithful prompt may use — the test
    /// suite checks the prompt on disk against this list so a typo can never
    /// leave a literal <c>{{name}}</c> in what the model reads.</summary>
    public static readonly string[] PromptVariables =
    {
        "unitName", "unitPath", "className", "namespace", "anchorRoutine",
        "routineCount", "signedCount", "unitRoutinesJson", "unitSpecsJson",
        "unitSourceText", "mappingTable", "exemplarSource", "provenanceSource", "partNote", "partSuffix", "projectSymbols",
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static bool IsFaithful(string? targetStack) =>
        targetStack is not null && targetStack.StartsWith(Stack, StringComparison.OrdinalIgnoreCase);

    /// <summary>Files under this folder show the model the target shape (an archetype may carry several: a module,
    /// a form's logic, a form's page); like <see cref="ExemplarPath"/> they are never shipped.</summary>
    public const string ExemplarFolder = "src/Exemplar/";

    public static bool IsExemplar(string path)
    {
        var p = path.Replace('\\', '/');
        return string.Equals(p, ExemplarPath, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(ExemplarFolder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What the prompt shows as the shape exemplar: the single <see cref="ExemplarPath"/> file as plain text (its
    /// prompt wraps it in a fence), or, when the archetype has an exemplar folder, each file under its own heading
    /// and fence.
    /// </summary>
    public static string ExemplarSourceOf(IEnumerable<(string Path, string Language, string Content)> files)
    {
        var list = files.Where(f => IsExemplar(f.Path)).ToList();
        var folder = list.Where(f => f.Path.Replace('\\', '/').StartsWith(ExemplarFolder, StringComparison.OrdinalIgnoreCase)).ToList();
        if (folder.Count == 0) return list.FirstOrDefault().Content ?? "";
        var sb = new StringBuilder();
        foreach (var f in folder)
        {
            var fence = f.Path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) ? "razor" : "csharp";
            sb.Append("### ").Append(f.Path.Replace('\\', '/')).Append("\n```").Append(fence).Append('\n')
              .Append(f.Content.TrimEnd()).Append("\n```\n\n");
        }
        return sb.ToString().TrimEnd();
    }

    // ────────────────────────────────────────────────────────────────────
    // VB6: one project-wide namespace, classes named by VB_Name
    // ────────────────────────────────────────────────────────────────────

    /// <summary>Every VB6 unit converts into this namespace: VB6 has one project-wide scope, and a module's public
    /// members are visible everywhere without its name.</summary>
    public const string Vb6Namespace = "Faithful.Vb6App";

    private static readonly System.Text.RegularExpressions.Regex VbNameAttribute = new(
        @"^\s*Attribute\s+VB_Name\s*=\s*""([^""]+)""", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A VB6 unit's own name (its <c>Attribute VB_Name</c>), which is what other code calls it by.</summary>
    public static string? Vb6NameOf(string? sourceText)
    {
        if (string.IsNullOrEmpty(sourceText)) return null;
        var m = VbNameAttribute.Match(sourceText);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    /// <summary>
    /// What a unit's conversion depends on: its source text, its signed specs and the target. Two routines of the same
    /// unit with the same key get the same package, so the second one reuses the first instead of a new model call.
    /// </summary>
    /// <summary>Bumped whenever the faithful prompts or a faithful archetype's runtime change, so a package made
    /// before the change is never reused for a sibling routine after it.</summary>
    public const int UnitKeyVersion = 5;

    public static string UnitKey(string sourceText, UnitContext unit, string targetStack)
    {
        var sb = new StringBuilder();
        sb.Append("v").Append(UnitKeyVersion).Append('\n').Append(targetStack).Append('\n').Append(sourceText.Replace("\r\n", "\n")).Append('\n');
        foreach (var s in unit.SignedSpecs.OrderBy(s => s.Routine, StringComparer.Ordinal).ThenBy(s => s.SpecJson, StringComparer.Ordinal))
            sb.Append(s.Routine).Append('\u0001').Append(s.SpecJson).Append('\n');
        return "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    /// <summary>The unit as the language names it: for VB6 the class is the VB_Name and the namespace is shared.</summary>
    public static UnitContext ForLanguage(UnitContext unit, string? sourceSchema, string? sourceText)
    {
        if (!string.Equals(sourceSchema, "vb6", StringComparison.OrdinalIgnoreCase)) return unit;
        var name = Vb6NameOf(sourceText);
        return unit with
        {
            ClassName = name is null ? unit.ClassName : IdentifierOf(name),
            Namespace = Vb6Namespace,
        };
    }

    // ────────────────────────────────────────────────────────────────────
    // Unit context — what the pipeline gathers, what the provider narrates
    // ────────────────────────────────────────────────────────────────────

    public sealed record UnitRoutine(
        Guid Id,
        string Name,
        string Signature,
        int LineStart,
        int LineEnd,
        IReadOnlyList<string> Calls,
        /// <summary>SIGNED, or the current draft's state, or "none".</summary>
        string SpecState,
        Guid? SpecId);

    public sealed record UnitSpec(string Routine, string SpecJson);

    public sealed record UnitContext(
        string UnitName,
        string UnitPath,
        string ClassName,
        string Namespace,
        IReadOnlyList<UnitRoutine> Routines,
        IReadOnlyList<UnitSpec> SignedSpecs)
    {
        public int SignedCount => SignedSpecs.Count;

        /// <summary>Inventory the model must convert completely, in source order.</summary>
        public string RoutinesJson() => JsonSerializer.Serialize(
            Routines.Select(r => new
            {
                name = r.Name,
                signature = r.Signature,
                lines = $"{r.LineStart}-{r.LineEnd}",
                calls = r.Calls.Count == 0 ? null : r.Calls,
                spec = r.SpecState,
            }),
            JsonOpts);

        /// <summary>The signed specs, each labelled with its routine; with <paramref name="routines"/>, only theirs.</summary>
        public string SpecsJson(IReadOnlyCollection<string>? routines = null)
        {
            var items = new List<object>(SignedSpecs.Count);
            foreach (var s in SignedSpecs.Where(s => routines is null || routines.Contains(s.Routine)))
            {
                JsonElement spec;
                try { using var doc = JsonDocument.Parse(s.SpecJson); spec = doc.RootElement.Clone(); }
                catch (JsonException) { continue; }
                items.Add(new { routine = s.Routine, spec });
            }
            return JsonSerializer.Serialize(items, JsonOpts);
        }

        /// <summary>Union of every claim id across the unit's signed specs —
        /// the closed vocabulary for <c>[SpecClaim]</c> citations.</summary>
        public HashSet<string> ClaimIds()
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in SignedSpecs) ids.UnionWith(ClaimIdsOf(s.SpecJson));
            return ids;
        }
    }

    /// <summary>
    /// Gather the unit around one routine: every routine of the same source
    /// file in line order, and for each the SIGNED spec if one exists (the
    /// newest, when a routine was signed more than once), else the state of
    /// its newest live draft so the prompt can say which routines are
    /// converted from source alone.
    /// </summary>
    public static UnitContext Build(string unitPath, IEnumerable<Subroutine> routines, IEnumerable<Spec> specs)
    {
        var byRoutine = specs
            .Where(s => !string.Equals(s.State, "SUPERSEDED", StringComparison.OrdinalIgnoreCase))
            .GroupBy(s => s.SubroutineId)
            .ToDictionary(g => g.Key, g =>
                g.OrderByDescending(s => string.Equals(s.State, "SIGNED", StringComparison.OrdinalIgnoreCase))
                 .ThenByDescending(s => s.CreatedAt)
                 .First());

        var unitName = UnitNameOf(unitPath);
        var list = new List<UnitRoutine>();
        var signed = new List<UnitSpec>();
        foreach (var r in routines.OrderBy(r => r.LineStart).ThenBy(r => r.Name, StringComparer.Ordinal))
        {
            byRoutine.TryGetValue(r.Id, out var spec);
            var state = spec is null ? "none" : spec.State.ToUpperInvariant();
            list.Add(new UnitRoutine(r.Id, r.Name, r.Signature, r.LineStart, r.LineEnd, CallsOf(r.CalledSubroutines), state, spec?.Id));
            if (spec is not null && state == "SIGNED")
                signed.Add(new UnitSpec(r.Name, spec.SpecJson.RootElement.GetRawText()));
        }
        return new UnitContext(unitName, unitPath, ClassNameFor(unitName), NamespaceFor(unitName), list, signed);
    }

    public static string UnitNameOf(string sourcePath)
    {
        var p = (sourcePath ?? "").Replace('\\', '/');
        var last = p.LastIndexOf('/');
        var file = last >= 0 ? p[(last + 1)..] : p;
        var dot = file.LastIndexOf('.');
        return dot > 0 ? file[..dot] : file;
    }

    public static string ClassNameFor(string unitName) => IdentifierOf(unitName);

    public static string NamespaceFor(string unitName) => $"Faithful.{IdentifierOf(unitName)}";

    /// <summary>A C# identifier from a unit name: invalid characters become
    /// underscores, a leading digit gets one, and nothing becomes "Unit".</summary>
    public static string IdentifierOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Unit";
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.Trim())
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        if (char.IsDigit(sb[0])) sb.Insert(0, '_');
        return sb.ToString();
    }

    /// <summary>The parser records callees as a JSON array of names, or of
    /// objects carrying a <c>name</c>; either way, distinct names in order.</summary>
    public static IReadOnlyList<string> CallsOf(JsonDocument? calledSubroutines)
    {
        if (calledSubroutines is null || calledSubroutines.RootElement.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var el in calledSubroutines.RootElement.EnumerateArray())
        {
            string? n = el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Object when el.TryGetProperty("name", out var v) && v.ValueKind == JsonValueKind.String => v.GetString(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(n) && seen.Add(n)) list.Add(n);
        }
        return list;
    }

    /// <summary>Every <c>id</c> across a spec's claim sections.</summary>
    public static HashSet<string> ClaimIdsOf(string specJson)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(specJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return ids;
            foreach (var section in doc.RootElement.EnumerateObject())
            {
                if (section.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in section.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("id", out var idEl)
                        && idEl.ValueKind == JsonValueKind.String
                        && idEl.GetString() is { Length: > 0 } id)
                        ids.Add(id);
                }
            }
        }
        catch (JsonException)
        {
            // An unparseable spec contributes no ids; citations then fall
            // through the filter, which is the honest outcome.
        }
        return ids;
    }

    // ────────────────────────────────────────────────────────────────────
    // Units too large for one answer: converted in parts (partial classes)
    // ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// One model call's share of a unit. Part 1 writes the declarations (and, for a form, its page); each later part
    /// writes a run of routines into its own partial-class file. A unit that fits in one answer is one part with an
    /// empty <see cref="Note"/>.
    /// </summary>
    public sealed record UnitPart(
        int Number, int Count, string Note, string SourceText, string RoutinesJson,
        IReadOnlyList<string> RoutineNames, string MainFile, string? SpecsJson = null);

    /// <summary>Most characters of signed specs one call carries (about 45k tokens): a unit whose specs are larger is
    /// split into parts even when its source is short, and each part carries only its own routines' specs.</summary>
    public const int MaxSpecCharsPerPart = 160_000;

    /// <summary>Languages whose unit is one class, so a part can be a partial-class file (VB6 today).</summary>
    public static bool SupportsParts(string? sourceSchema) =>
        string.Equals(sourceSchema, "vb6", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Splits a unit into parts of at most <paramref name="maxLines"/> source lines of routines each, in source order
    /// (a routine is never split; one longer than the budget is a part of its own). Pure: the same unit always gives
    /// the same parts, so a retry or a repair asks the same questions.
    /// </summary>
    public static IReadOnlyList<UnitPart> PlanParts(UnitContext unit, string sourceText, int maxLines = MaxUnitLines, int maxSpecChars = MaxSpecCharsPerPart)
    {
        var lines = sourceText.Replace("\r\n", "\n").Split('\n');
        var main = $"src/{unit.ClassName}.cs";
        var specChars = unit.SignedSpecs.GroupBy(s => s.Routine, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(s => s.SpecJson.Length), StringComparer.Ordinal);
        if ((lines.Length <= maxLines && specChars.Values.Sum() <= maxSpecChars) || unit.Routines.Count == 0)
            return [new UnitPart(1, 1, "", sourceText, unit.RoutinesJson(), unit.Routines.Select(r => r.Name).ToList(), main)];

        var routines = unit.Routines.OrderBy(r => r.LineStart).ToList();
        var firstStart = Math.Max(1, routines[0].LineStart);
        var declarations = string.Join('\n', lines.Take(firstStart - 1));

        var groups = new List<List<UnitRoutine>>();
        var current = new List<UnitRoutine>();
        var size = 0;
        var specSize = 0;
        foreach (var r in routines)
        {
            var len = Math.Max(1, r.LineEnd - r.LineStart + 1);
            var spec = specChars.GetValueOrDefault(r.Name);
            if (current.Count > 0 && (size + len > maxLines || specSize + spec > maxSpecChars))
            {
                groups.Add(current);
                current = new List<UnitRoutine>();
                size = 0;
                specSize = 0;
            }
            current.Add(r);
            size += len;
            specSize += spec;
        }
        if (current.Count > 0) groups.Add(current);

        var count = groups.Count + 1;
        var isModule = unit.UnitPath.EndsWith(".bas", StringComparison.OrdinalIgnoreCase);
        var isForm = unit.UnitPath.EndsWith(".frm", StringComparison.OrdinalIgnoreCase);
        var kind = isModule ? $"public static partial class {unit.ClassName}" : isForm ? $"public partial class {unit.ClassName} : VbForm" : $"public partial class {unit.ClassName}";
        var partOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var g = 0; g < groups.Count; g++)
            foreach (var r in groups[g]) partOf[$"{r.Name}@{r.LineStart}"] = g + 2;

        string Inventory() => JsonSerializer.Serialize(
            routines.Select(r => new
            {
                name = r.Name,
                signature = r.Signature,
                lines = $"{r.LineStart}-{r.LineEnd}",
                calls = r.Calls.Count == 0 ? null : r.Calls,
                spec = r.SpecState,
                part = partOf[$"{r.Name}@{r.LineStart}"],
            }),
            JsonOpts);
        var inventory = Inventory();

        var parts = new List<UnitPart>
        {
            new(1, count,
                $"\n**This unit is too large for one answer, so it is converted in {count} parts.** You are writing PART 1 of {count}: " +
                $"the declarations only — {(isForm ? "the control fields, the constructor (Caption and size) and the page src/View_" + unit.ClassName + ".razor" : "module-level variables, constants, Types, Enums and Declares")} — " +
                $"as `{main}` declaring `{kind}` with NO routines (parts 2–{count} write them, each in its own partial file; " +
                "the inventory's `part` says which). Stub every other unit or library the declarations use. The source below is the unit's declarations section.",
                declarations, inventory, Array.Empty<string>(), main, "[]"),
        };
        for (var g = 0; g < groups.Count; g++)
        {
            var number = g + 2;
            var file = $"src/{unit.ClassName}.Part{number}.cs";
            var names = groups[g].Select(r => r.Name).ToList();
            var body = new StringBuilder(declarations);
            body.Append("\n\n' ─── (routines of other parts omitted) ───\n");
            foreach (var r in groups[g])
            {
                body.Append($"\n' ─── lines {r.LineStart}-{r.LineEnd} ───\n");
                body.Append(string.Join('\n', lines.Skip(r.LineStart - 1).Take(Math.Max(1, r.LineEnd - r.LineStart + 1))));
                body.Append('\n');
            }
            parts.Add(new UnitPart(number, count,
                $"\n**This unit is too large for one answer, so it is converted in {count} parts.** You are writing PART {number} of {count}: " +
                $"ONLY these routines, in source order: {string.Join(", ", names)} — as `{file}` declaring `{kind}` " +
                "with those members only (same modifiers as part 1). The declarations are already written in part 1 (its C# is shown below " +
                "with every stub written so far): use them, never redeclare them. Stub only members that are still missing, in NEW files named " +
                $"`src/Stubs/…/<Name>.Part{number}.cs` that declare the same partial type with only the new members.",
                body.ToString(), inventory, names, file, unit.SpecsJson(names)));
        }
        return parts;
    }

    /// <summary>The C# earlier parts wrote (part 1's declarations and every stub), shown to a later part so it uses
    /// the same names and never declares a member twice.</summary>
    public static string EarlierPartsSection(IEnumerable<PackageFile> written, string mainFile)
    {
        var sb = new StringBuilder();
        foreach (var f in written.Where(f => string.Equals(f.Path, mainFile, StringComparison.OrdinalIgnoreCase)
                                             || f.Path.StartsWith("src/Stubs/", StringComparison.OrdinalIgnoreCase)))
            sb.Append("\n### ").Append(f.Path).Append("\n```csharp\n").Append(f.Content.TrimEnd()).Append("\n```\n");
        // Routines earlier parts already converted: their C# signatures (no bodies), so a call from this part passes
        // `ref` and the right types exactly as the converted callee declares them.
        var signatures = written
            .Where(f => !string.Equals(f.Path, mainFile, StringComparison.OrdinalIgnoreCase)
                        && !f.Path.StartsWith("src/Stubs/", StringComparison.OrdinalIgnoreCase)
                        && f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .SelectMany(f => FaithfulParts.MemberSignatures(f.Content))
            .ToList();
        if (signatures.Count > 0)
            sb.Append("\n### Routines earlier parts converted (signatures; call them exactly so)\n```csharp\n")
              .Append(string.Join('\n', signatures)).Append("\n```\n");
        return sb.Length == 0 ? "" : "\n\n## Written by earlier parts (use these names; do not redeclare)\n" + sb;
    }

    /// <summary>
    /// A part sometimes writes a routine the plan gave to another part (it saw the call and "helpfully" converted the
    /// callee). The dedupe keeps the first copy, so that stray copy — often with a wrong signature — would replace the
    /// owner's own version and every repair of the owner would change nothing. Here a routine declared in a part's main
    /// file that belongs to another part is removed, whenever that other part's main file declares it. Pure.
    /// </summary>
    public static List<PackageFile> DropMisplacedRoutines(List<PackageFile> files, IReadOnlyList<UnitPart> parts, string className)
    {
        if (parts.Count <= 1) return files;
        var owner = new Dictionary<string, UnitPart>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in parts)
            foreach (var r in p.RoutineNames) owner.TryAdd(r, p);
        var mainIndex = parts.ToDictionary(p => p, p => files.FindIndex(f => string.Equals(f.Path, p.MainFile, StringComparison.OrdinalIgnoreCase)));
        var declaredIn = new Dictionary<UnitPart, HashSet<string>>();
        var roots = new Dictionary<UnitPart, Microsoft.CodeAnalysis.SyntaxNode>();
        foreach (var p in parts)
        {
            if (mainIndex[p] < 0) continue;
            var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(files[mainIndex[p]].Content).GetRoot();
            roots[p] = root;
            declaredIn[p] = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax>()
                .Where(t => t.Identifier.Text == className).SelectMany(t => t.Members).Select(FaithfulParts.RoutineName)
                .Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var result = files.ToList();
        foreach (var (p, root) in roots)
        {
            var stray = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax>()
                .Where(t => t.Identifier.Text == className)
                .SelectMany(t => t.Members.Where(m => m is Microsoft.CodeAnalysis.CSharp.Syntax.BaseMethodDeclarationSyntax))
                .Where(m =>
                {
                    var n = FaithfulParts.RoutineName(m);
                    return n.Length > 0 && owner.TryGetValue(n, out var o) && o != p
                        && declaredIn.TryGetValue(o, out var theirs) && theirs.Contains(n);
                })
                .ToList();
            if (stray.Count == 0) continue;
            var cleaned = Microsoft.CodeAnalysis.SyntaxNodeExtensions.RemoveNodes(root, stray, Microsoft.CodeAnalysis.SyntaxRemoveOptions.KeepNoTrivia)!;
            result[mainIndex[p]] = result[mainIndex[p]] with { Content = cleaned.ToFullString() };
        }
        return result;
    }

    /// <summary>Adds a part's files to the package: a path already written keeps its first content (a later part may
    /// only add files), and its claim citations are merged.</summary>
    public static List<PackageFile> MergeParts(IEnumerable<IReadOnlyList<PackageFile>> parts)
    {
        var result = new List<PackageFile>();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts)
            foreach (var f in part)
            {
                if (index.TryGetValue(f.Path, out var i))
                {
                    var existing = result[i];
                    result[i] = existing with { DerivedFromClaimIds = existing.DerivedFromClaimIds.Union(f.DerivedFromClaimIds).ToArray() };
                    continue;
                }
                index[f.Path] = result.Count;
                result.Add(f);
            }
        return result;
    }

    // ────────────────────────────────────────────────────────────────────
    // Prompt + tool
    // ────────────────────────────────────────────────────────────────────

    /// <summary>The curated type/idiom mapping table each source language
    /// ships next to its prompt directories — the same asset its own extract
    /// prompt already cites, so the faithful path is consistent with it.
    /// Fortran and PHP have no curated table today; the prompt says so.</summary>
    public static string? MappingAssetFileName(string sourceSchema) => sourceSchema.ToLowerInvariant() switch
    {
        "delphi" => "rtl-mapping.json",
        "cpp" => "stl-mapping.json",
        "vb6" => "com-progid-registry.json",
        _ => null,
    };

    public static Dictionary<string, string?> PromptVariablesFor(
        ScaffoldRequest request, UnitContext unit, string exemplarSource, string provenanceSource, string? mappingTable,
        UnitPart? part = null) =>
        new()
        {
            ["partNote"] = part?.Note ?? "",
            ["projectSymbols"] = request.ProjectSymbols ?? "(no project symbol table for this language)",
            ["partSuffix"] = part is { Count: > 1, Number: > 1 } ? $"Part{part.Number}" : "",
            ["unitName"] = unit.UnitName,
            ["unitPath"] = unit.UnitPath,
            ["className"] = unit.ClassName,
            ["namespace"] = unit.Namespace,
            ["anchorRoutine"] = request.SubroutineName,
            ["routineCount"] = unit.Routines.Count.ToString(),
            ["signedCount"] = unit.SignedCount.ToString(),
            ["unitRoutinesJson"] = part?.RoutinesJson ?? unit.RoutinesJson(),
            ["unitSpecsJson"] = part?.SpecsJson ?? unit.SpecsJson(),
            ["unitSourceText"] = part?.SourceText ?? request.OriginalSourceText,
            ["mappingTable"] = mappingTable ?? "(no curated mapping table is registered for this source language — map types and idioms using standard knowledge of the language and cite an open question for anything ambiguous)",
            ["exemplarSource"] = exemplarSource,
            ["provenanceSource"] = provenanceSource,
        };

    /// <summary>The forced tool the model answers with. Its input is
    /// serialised by the API, so file contents full of quotes and
    /// backslashes can never arrive as malformed JSON.</summary>
    public static Dictionary<string, object?> EmitPackageTool() => new()
    {
        ["name"] = ToolName,
        ["description"] = "Return the converted unit as a package: one entry per file, each with its full content. " +
                          "Emit the converted unit file first, then any stub files; never emit .csproj or test files.",
        ["input_schema"] = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["files"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["items"] = new Dictionary<string, object?>
                    {
                        ["type"] = "object",
                        ["properties"] = new Dictionary<string, object?>
                        {
                            ["path"] = new Dictionary<string, object?> { ["type"] = "string" },
                            ["language"] = new Dictionary<string, object?> { ["type"] = "string" },
                            ["content"] = new Dictionary<string, object?> { ["type"] = "string" },
                            ["derivedFromClaimIds"] = new Dictionary<string, object?>
                            {
                                ["type"] = "array",
                                ["items"] = new Dictionary<string, object?> { ["type"] = "string" },
                            },
                        },
                        ["required"] = new[] { "path", "content" },
                    },
                },
            },
            ["required"] = new[] { "files" },
        },
    };

    /// <summary>
    /// The failed package's source files, rendered under the repair hint so
    /// the model fixes what exists instead of rewriting the unit and making
    /// fresh mistakes. Only the model's own files (src/, not the shell).
    /// </summary>
    /// <summary>
    /// The files of the failed package that belong to one part of a unit converted in parts: part 1 owns the main
    /// file, the page, the un-numbered tests and the stubs it wrote; part N owns <c>X.PartN.cs</c>, stubs named
    /// <c>….PartN.cs</c> and <c>XClaimTestsPartN.cs</c>. A repair round keeps these when the model answers a part with
    /// no files (it judged the part needed no change), instead of losing the whole round. Pure.
    /// </summary>
    public static List<PackageFile> PreviousPartFiles(string? filesJson, UnitPart part, string className)
    {
        var result = new List<PackageFile>();
        if (string.IsNullOrWhiteSpace(filesJson)) return result;
        var numbered = new System.Text.RegularExpressions.Regex(@"\.Part(\d+)\.cs$|ClaimTestsPart(\d+)\.cs$");
        try
        {
            using var doc = JsonDocument.Parse(filesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var f in doc.RootElement.EnumerateArray())
            {
                var path = f.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()!.Replace('\\', '/') : "";
                var content = f.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
                if (path.Length == 0 || content.Length == 0 || IsReserved(path) || path.EndsWith("Provenance.cs", StringComparison.OrdinalIgnoreCase)) continue;
                if (!path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) && !path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)) continue;
                if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)) continue;
                var m = numbered.Match(path);
                var owner = m.Success ? int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : 1;
                if (owner != part.Number) continue;
                if (part.Number == 1 && path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)
                    && !path.EndsWith($"{className}ClaimTests.cs", StringComparison.OrdinalIgnoreCase)) continue;
                var claims = f.TryGetProperty("derivedFromClaimIds", out var d) && d.ValueKind == JsonValueKind.Array
                    ? d.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                    : Array.Empty<string>();
                result.Add(new PackageFile(path, path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) ? "razor" : "csharp", content, claims));
            }
        }
        catch (JsonException)
        {
            return new List<PackageFile>();
        }
        return result;
    }

    /// <summary>
    /// In a repair round of a unit converted in parts: the part's previous files when the repair hint names files of
    /// the failed package but none of this part's (its code compiled and passed; only other parts need the model), else
    /// null (regenerate it). A hint that names no package file at all regenerates every part. Pure.
    /// </summary>
    public static List<PackageFile>? KeepUntouchedPart(string? repairHint, string? filesJson, UnitPart part, string className)
    {
        if (string.IsNullOrWhiteSpace(repairHint) || part.Count <= 1) return null;
        var mine = PreviousPartFiles(filesJson, part, className);
        if (mine.Count == 0) return null;
        var all = new List<string>();
        for (var n = 1; n <= part.Count; n++)
            all.AddRange(PreviousPartFiles(filesJson, part with { Number = n }, className).Select(f => f.Path));
        static bool Named(string hint, string path) => hint.Contains(path, StringComparison.OrdinalIgnoreCase);
        if (!all.Any(p => Named(repairHint, p))) return null;
        return mine.Any(f => Named(repairHint, f.Path)) ? null : mine;
    }

    /// <summary>The routines of one part a repair can be limited to, with their current C# and the part's file before.</summary>
    public sealed record RoutineRepair(IReadOnlyList<string> Names, string CurrentCode, PackageFile Previous, IReadOnlyList<PackageFile>? Stubs = null);

    /// <summary>
    /// In a repair of a unit converted in parts: when every error the hint places in this part's files falls inside a
    /// few routines of its main file (at most <paramref name="maxRoutines"/>), those routines — so the model rewrites
    /// them alone and the rest of a large part, which compiled, is kept byte for byte. Null when the errors are
    /// elsewhere too (a stub, a declaration, a test) or spread over more routines: then the part is regenerated. Pure.
    /// </summary>
    public static RoutineRepair? RoutinesToRepair(string? repairHint, string? filesJson, UnitPart part, string className, int maxRoutines = 20)
    {
        if (string.IsNullOrWhiteSpace(repairHint) || part.Count <= 1 || part.Number == 1) return null;
        var mine = PreviousPartFiles(filesJson, part, className);
        var main = mine.FirstOrDefault(f => string.Equals(f.Path, part.MainFile, StringComparison.OrdinalIgnoreCase));
        if (main is null) return null;
        var locations = System.Text.RegularExpressions.Regex.Matches(repairHint, @"`(?<f>[^`\s:]+):(?<l>\d+)`")
            .Select(m => (File: m.Groups["f"].Value.Replace('\\', '/'), Line: int.Parse(m.Groups["l"].Value)))
            .ToList();
        var ownFiles = mine.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = locations.Where(l => ownFiles.Contains(l.File)).ToList();
        // Errors in this part's stub files (small) are repaired with the routines: the stub is shown and returned whole.
        var stubs = mine.Where(f => f.Path.StartsWith("src/Stubs/", StringComparison.OrdinalIgnoreCase)
                                    && all.Any(l => string.Equals(l.File, f.Path, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
        var here = all.Where(l => string.Equals(l.File, main.Path, StringComparison.OrdinalIgnoreCase)).ToList();
        if (all.Count == 0 || here.Count + all.Count(l => stubs.Any(s => string.Equals(s.Path, l.File, StringComparison.OrdinalIgnoreCase))) != all.Count) return null;
        // Only stub errors: just those stub files are repaired; the part's code is kept as it is.
        if (here.Count == 0) return stubs.Count == 0 ? null : new RoutineRepair([], "", main, stubs);

        var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(main.Content).GetRoot();
        var text = root.SyntaxTree.GetText();
        var members = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.BaseMethodDeclarationSyntax>().Cast<Microsoft.CodeAnalysis.SyntaxNode>()
            .Concat(root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax>())
            .ToList();
        var hit = new List<Microsoft.CodeAnalysis.SyntaxNode>();
        foreach (var (_, line) in here)
        {
            var m = members.FirstOrDefault(x =>
            {
                var span = text.Lines.GetLinePositionSpan(x.FullSpan);
                return line - 1 >= span.Start.Line && line - 1 <= span.End.Line;
            });
            if (m is null) return null;                 // an error outside any routine: regenerate the part
            if (!hit.Contains(m)) hit.Add(m);
            // An error on a call to one of this file's own routines (an argument that does not fit its parameter) may be
            // the callee's fault — its signature drifted from the source (ref string[,] for a 1-D VB6 array) while the
            // caller is right: the callee is repaired with it, so the model can fix whichever side the source contradicts.
            var calls = m.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
                .Where(i => { var s = text.Lines.GetLinePositionSpan(i.Span); return line - 1 >= s.Start.Line && line - 1 <= s.End.Line; })
                .Select(i => i.Expression is Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax id ? id.Identifier.Text : null)
                .Where(n => n is not null);
            foreach (var callee in calls)
                foreach (var c in members.Where(x => FaithfulParts.RoutineName(x) == callee))
                    if (!hit.Contains(c)) hit.Add(c);
        }
        var names = hit.Select(FaithfulParts.RoutineName).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0 || names.Count > maxRoutines) return null;
        // Every overload of a named routine is rewritten with it (a fix may add or merge overloads).
        var code = string.Join("\n\n", members.Where(x => names.Contains(FaithfulParts.RoutineName(x))).Select(x => x.ToFullString().Trim()));
        return new RoutineRepair(names, code, main, stubs);
    }

    public static string PreviousPackageSection(string? filesJson)
    {
        if (string.IsNullOrWhiteSpace(filesJson)) return "";
        var sb = new StringBuilder();
        try
        {
            using var doc = JsonDocument.Parse(filesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return "";
            foreach (var f in doc.RootElement.EnumerateArray())
            {
                var path = f.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()!.Replace('\\', '/') : "";
                var content = f.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
                if (!path.StartsWith("src/", StringComparison.OrdinalIgnoreCase)) continue;
                if (path.EndsWith("Provenance.cs", StringComparison.OrdinalIgnoreCase) || IsReserved(path) || content.Length == 0) continue;
                sb.Append("\n\n### ").Append(path).Append("\n```csharp\n").Append(content.TrimEnd()).Append("\n```");
            }
        }
        catch (JsonException)
        {
            return "";
        }
        if (sb.Length == 0) return "";
        return "\n\n## The package that failed — edit it\n\nThese are the files the gate compiled. Fix the errors above in place and " +
               "return every file again, changing nothing else: same paths, same members, same order." + sb;
    }

    // ────────────────────────────────────────────────────────────────────
    // Package assembly
    // ────────────────────────────────────────────────────────────────────

    public sealed record PackageFile(string Path, string Language, string Content, string[] DerivedFromClaimIds);

    /// <summary>Files from the tool call's input: paths normalised, language
    /// defaulting to C#, citations filtered to ids that exist in the unit's
    /// signed specs. Empty on anything unparseable.</summary>
    public static List<PackageFile> ParseToolFiles(string? toolInputJson, HashSet<string> validClaimIds)
    {
        var result = new List<PackageFile>();
        if (string.IsNullOrWhiteSpace(toolInputJson)) return result;
        try
        {
            using var doc = JsonDocument.Parse(toolInputJson);
            if (!doc.RootElement.TryGetProperty("files", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var path = ReadString(item, "path").Replace('\\', '/').TrimStart('/');
                if (path.Length == 0 || path.Contains("..") || !seen.Add(path)) continue;
                var content = ReadString(item, "content");
                if (content.Length == 0) continue;
                var language = ReadString(item, "language");
                if (language.Length == 0) language = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? "csharp" : "text";
                var claims = item.TryGetProperty("derivedFromClaimIds", out var c) && c.ValueKind == JsonValueKind.Array
                    ? c.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0 && validClaimIds.Contains(s)).Distinct().ToArray()
                    : Array.Empty<string>();
                result.Add(new PackageFile(path, language, content, claims));
            }
        }
        catch (JsonException)
        {
            // Keep whatever parsed before the failure.
        }
        return result;
    }

    /// <summary>
    /// The model writes source; the archetype supplies the build shell (the
    /// two project files, the provenance attributes, the test placeholder the
    /// test-pack generator anchors on). Archetype files are carried unless
    /// the model produced the same path or the file is the shape exemplar.
    /// </summary>
    /// <summary>Files the archetype owns outright: the reviewed compatibility runtime and the provenance attributes.
    /// A package always carries the archetype's current copy; a model's version of them is dropped.</summary>
    public static bool IsReserved(string path)
    {
        var p = path.Replace('\\', '/');
        return p.StartsWith("src/Vb6Runtime/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, "src/Provenance.cs", StringComparison.OrdinalIgnoreCase);
    }

    public static List<PackageFile> MergeWithArchetype(
        IReadOnlyList<PackageFile> generated, ArchetypeRegistry.LoadedArchetype archetype)
    {
        var result = new List<PackageFile>(generated.Where(f => !IsReserved(f.Path)));
        var have = new HashSet<string>(result.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var f in archetype.Files)
        {
            var path = f.Path.Replace('\\', '/');
            if (IsExemplar(path) || have.Contains(path)) continue;
            result.Add(new PackageFile(path, f.Language, f.Content, Array.Empty<string>()));
            have.Add(path);
        }
        return result;
    }

    private static string ReadString(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";
}
