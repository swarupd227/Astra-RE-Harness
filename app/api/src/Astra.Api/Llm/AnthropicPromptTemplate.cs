using System.Text;
using Astra.Api.Llm.Prompts;

namespace Astra.Api.Llm;

/// <summary>
/// Thin shim around <see cref="PromptLibrary"/>. The actual prompt body
/// lives on disk under <c>Llm/Prompts/&lt;schema&gt;/&lt;target&gt;/extract.v&lt;N&gt;.md</c>
/// as of Phase #3b — this class just resolves the right file and runs
/// template substitution. Kept as a static helper so the rest of the
/// codebase doesn't have to thread the library through every call site
/// (the library is a singleton; we resolve it at the boot of the
/// extraction pipeline and pass the library plus an explicit version
/// pin through to <see cref="Build"/>).
/// </summary>
public static class AnthropicPromptTemplate
{
    public sealed record Built(string System, string User, string PromptId, string Version);

    /// <summary>
    /// Build the (system, user) pair for an extraction request. The caller
    /// supplies the loaded prompt — typically resolved via
    /// <see cref="PromptLibrary.Get"/> or <see cref="PromptLibrary.GetLatest"/>
    /// in <c>ExtractionPipeline</c>.
    /// </summary>
    public static Built Build(PromptLibrary lib, PromptLibrary.LoadedPrompt prompt, ExtractionRequest req)
    {
        var scope = EnclosingScopeParser.FromName(req.SubroutineName);
        var rendered = lib.Render(prompt, new Dictionary<string, string?>
        {
            ["subroutineName"] = req.SubroutineName,
            ["sourcePath"] = req.SourcePath,
            ["lineCount"] = req.LineCount.ToString(),
            // With the unit's lines known, the source is numbered so the model reads citations off the text instead
            // of counting (claims were cited one line off: backlog E15/E19).
            ["sourceText"] = req.UnitLineStart is null ? req.SourceText : NumberLines(req.SourceText),
            // Phase 7.0 — structured cross-routine context. Empty
            // string when no neighbourhood was supplied, so the
            // template's "## Neighbourhood" section collapses cleanly.
            // W4 — the project's module page and glossary follow it as background (not evidence). Every extract prompt
            // places {{neighbourhood}} in its # User section, so this per-unit text never touches the cached system block.
            ["neighbourhood"] = UnitLocation(req) + RenderNeighbourhood(req.Neighbourhood) + WithBreak(req.ProjectContext),
            // VBA in an Office document: the host workbook's view of the routine (empty otherwise).
            ["hostContext"] = req.HostContext ?? "",
            // Phase 15.2 — these placeholders existed in the Delphi/C++/VB6/
            // C#/PHP/ABL prompts since Phase 9 but nothing ever supplied
            // them, so Claude saw the literal "{{rtlMappingTable}}" text.
            ["enclosingModule"] = Path.GetFileNameWithoutExtension(req.SourcePath),
            ["enclosingClass"] = scope.Class ?? "(not available)",
            ["namespace"] = scope.Namespace ?? "(global)",
            ["rtlMappingTable"] = MappingTableOrNote(lib, prompt.SourceSchema, "rtl-mapping.json"),
            ["stlMappingTable"] = MappingTableOrNote(lib, prompt.SourceSchema, "stl-mapping.json"),
            ["comProgIdRegistry"] = MappingTableOrNote(lib, prompt.SourceSchema, "com-progid-registry.json"),
        });
        return new(rendered.System, rendered.User, rendered.PromptId, rendered.Version);
    }

    /// <summary>Each line prefixed with its 1-based number and "| ", the numbers right-aligned.</summary>
    public static string NumberLines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var width = lines.Length.ToString().Length;
        var sb = new StringBuilder(text.Length + lines.Length * (width + 2));
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append((i + 1).ToString().PadLeft(width)).Append("| ").Append(lines[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Which lines of the file ARE the unit, and how the numbered source reads. Empty when the unit's lines are
    /// unknown. One file can hold two units of the same name (an abstract declaration and its body); this says which.
    /// </summary>
    public static string UnitLocation(ExtractionRequest req)
    {
        if (req.UnitLineStart is not { } start) return "";
        var end = req.UnitLineEnd ?? start;
        return $"## The code unit\n\n`{req.SubroutineName}` is lines {start}–{end} of this file. Specify THAT unit; the " +
               "rest of the file is context. Every source line below starts with its line number and \"| \" — cite " +
               "those numbers exactly as written (never count lines yourself), and never copy the prefix into code " +
               "you quote. State each fact once: a side effect, edge case or output that only restates an invariant " +
               "is left out, and a short unit gets a short spec — coverage targets are upper bounds, not quotas.\n\n";
    }

    private static string WithBreak(string? section) =>
        string.IsNullOrWhiteSpace(section) ? "" : section.TrimEnd() + "\n\n";

    private static string MappingTableOrNote(PromptLibrary lib, string sourceSchema, string fileName) =>
        lib.TryReadAsset(sourceSchema, fileName)
        ?? $"(no curated {fileName} is registered for {sourceSchema}; map by your own knowledge and flag uncertainty as an open question)";

    /// <summary>
    /// Render the structured <see cref="Neighbourhood"/> as a markdown
    /// block the LLM can parse. We use a deterministic layout so the
    /// portion of the user message that comes BEFORE the per-routine
    /// source remains cache-stable across calls for the same
    /// neighbourhood — important when prompt caching lands here later.
    /// </summary>
    public static string RenderNeighbourhood(Neighbourhood? nbh)
    {
        if (nbh is null || nbh.IsEmpty) return "";
        var sb = new StringBuilder();
        sb.AppendLine("## Neighbourhood (structured cross-routine context from the parser's call graph + COMMON refs)");
        sb.AppendLine();
        sb.AppendLine("This subroutine does NOT exist in isolation. The following information was extracted at parse time from the rest of the corpus. Use it as INPUT to your extraction: callees become `side_effects` / `io_side_effects` candidates; callers establish how this routine is invoked; COMMON-block declarers point at shared-state contracts.");
        sb.AppendLine();
        if (nbh.Callees.Count > 0)
        {
            sb.AppendLine("### Callees (routines this one CALLs)");
            foreach (var c in nbh.Callees) AppendRoutine(sb, c);
            sb.AppendLine();
        }
        if (nbh.Callers.Count > 0)
        {
            sb.AppendLine("### Callers (routines that CALL this one)");
            foreach (var c in nbh.Callers) AppendRoutine(sb, c);
            sb.AppendLine();
        }
        if (nbh.CommonBlocks.Count > 0)
        {
            sb.AppendLine("### COMMON blocks referenced (shared storage)");
            foreach (var b in nbh.CommonBlocks)
            {
                sb.Append("- `/").Append(b.Name).Append("/`");
                if (!string.IsNullOrEmpty(b.DeclaringRoutine))
                {
                    sb.Append(" — first declared in `").Append(b.DeclaringRoutine).Append("`");
                    if (!string.IsNullOrEmpty(b.DeclaringRoutineSourcePath))
                        sb.Append(" (").Append(b.DeclaringRoutineSourcePath).Append(")");
                    if (!string.IsNullOrEmpty(b.DeclaringRoutineSignature))
                        sb.AppendLine().Append("    signature: `").Append(b.DeclaringRoutineSignature).Append("`");
                }
                sb.AppendLine();
            }
            sb.AppendLine();
        }
        if (nbh.SiblingsInFile.Count > 0)
        {
            sb.AppendLine("### Siblings in the same source file (likely tightly coupled)");
            foreach (var s in nbh.SiblingsInFile) AppendRoutine(sb, s);
            sb.AppendLine();
        }
        sb.Append(RenderRoutes(nbh.Routes));
        return sb.ToString();
    }

    /// <summary>
    /// The routes the routine serves, read from the project's route table. Each is an <c>http_contracts</c>
    /// candidate when the schema has that kind: the method and path come from here (they are usually declared in
    /// another file); the parameters, responses and status codes come from the routine's own lines, cited as usual.
    /// </summary>
    public static string RenderRoutes(IReadOnlyList<ServedRoute> routes)
    {
        if (routes.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine("### Routes this routine serves (from the project's route table)");
        sb.AppendLine("Each route below is a candidate HTTP contract. Take its method and path from this list — they are declared elsewhere, not in the source below — and read its parameters, responses and status codes from the routine's own lines, citing them as usual. A `dispatcher` is a script whose statements pick the handler by a request parameter.");
        foreach (var r in routes)
        {
            sb.Append("- `").Append(r.Name).Append("` — ").Append(r.Role);
            var where = new List<string>();
            if (!string.IsNullOrEmpty(r.DeclaredIn)) where.Add($"declared in {r.DeclaredIn}");
            if (!string.IsNullOrEmpty(r.Detector)) where.Add(r.Detector!);
            if (!string.IsNullOrEmpty(r.Parameter)) where.Add($"request parameter `{r.Parameter}` = `{r.Value}`");
            if (where.Count > 0) sb.Append(" (").Append(string.Join("; ", where)).Append(')');
            sb.AppendLine();
        }
        sb.AppendLine();
        return sb.ToString();
    }

    private static void AppendRoutine(StringBuilder sb, RoutineRef r)
    {
        sb.Append("- `").Append(r.Name).Append("`");
        if (r.Resolution == "external") sb.Append(" *(external — not in this corpus)*");
        if (!string.IsNullOrEmpty(r.SourcePath)) sb.Append(" (").Append(r.SourcePath).Append(")");
        sb.AppendLine();
        if (!string.IsNullOrEmpty(r.Signature)) sb.Append("    signature: `").Append(r.Signature).AppendLine("`");
        if (!string.IsNullOrEmpty(r.SpecSummary)) sb.Append("    spec: ").AppendLine(r.SpecSummary);
        if (r.KnownSideEffects.Count > 0)
        {
            sb.AppendLine("    side effects (from spec):");
            foreach (var se in r.KnownSideEffects.Take(3)) sb.Append("      - ").AppendLine(se);
        }
    }
}
