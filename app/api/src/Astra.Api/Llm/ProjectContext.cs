using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Astra.Api.Llm;

// ─── W4: the project's own documentation as background for the spec and code prompts ────────────────────────────────

/// <summary>A module page (doc section kind <c>module</c>, one per source file) as the prompt builders read it.</summary>
/// <param name="FilePath">The file the page was written for (<c>payload.filePath</c>); null on rows that do not carry it.</param>
/// <param name="Markdown">The page body without the injected dependency diagram (<c>payload.markdown</c>, else the rendered markdown).</param>
public sealed record ModuleDocInput(
    Guid SectionId,
    string ModuleName,
    string? FilePath,
    string State,
    Guid SourceVersionId,
    DateTimeOffset UpdatedAt,
    string Markdown);

/// <summary>One glossary entry (doc section kind <c>glossary</c>, one per term).</summary>
public sealed record GlossaryEntryInput(
    Guid SectionId,
    string Term,
    string Definition,
    string State,
    Guid SourceVersionId,
    DateTimeOffset UpdatedAt);

/// <summary>A glossary entry chosen for a unit, with how often its term occurs in the unit's source.</summary>
public sealed record GlossaryHit(GlossaryEntryInput Entry, int Occurrences);

/// <summary>Which prompt the background is written into: the spec extraction, a canonical package, or a faithful 1:1 conversion.</summary>
public enum ProjectContextUse { Spec, Code, Faithful }

/// <summary>
/// The project context chosen for one code unit: its module page (capped) and the glossary entries whose terms its
/// source uses (capped). Rendered as one background section of the USER turn — never the cached system block — and
/// recorded as metadata on the spec / package (<see cref="ProjectContextRules.ToMetadata"/>).
/// </summary>
public sealed record UnitProjectContext(
    ModuleDocInput? ModuleDoc,
    string? ModulePage,
    bool ModulePageTruncated,
    IReadOnlyList<GlossaryHit> Glossary,
    int GlossaryUsedInSource,
    bool GlossaryTruncated)
{
    public static readonly UnitProjectContext Empty = new(null, null, false, Array.Empty<GlossaryHit>(), 0, false);

    public bool HasModulePage => !string.IsNullOrWhiteSpace(ModulePage);
    public bool HasGlossary => Glossary.Count > 0;
    public bool IsEmpty => !HasModulePage && !HasGlossary;
}

/// <summary>
/// Why a package was (or was not) generated from a pattern template — the approved (PRODUCTION) archetype proposal of
/// the pattern cluster the unit belongs to, when the project's decision says to use pattern templates.
/// </summary>
/// <param name="ArchetypeId">The template archetype to use; null = the default pick (exactly as before W4).</param>
/// <param name="Reason">One plain sentence, recorded in the package's metadata and notes.</param>
public sealed record TemplateChoice(
    string? ArchetypeId,
    string Reason,
    Guid? ProposalId = null,
    Guid? ClusterId = null,
    string? ClusterLabel = null)
{
    public bool Applied => !string.IsNullOrEmpty(ArchetypeId);

    public static TemplateChoice None(string reason) => new(null, reason);
}

/// <summary>A pattern cluster of the latest successful pattern run, as the template chooser reads it.</summary>
public sealed record TemplateCluster(Guid Id, string Label, string SuggestedArchetypeName, IReadOnlyCollection<Guid> MemberIds);

/// <summary>An archetype proposal (Phase 14 authoring) of the project, as the template chooser reads it.</summary>
public sealed record TemplateProposal(
    Guid Id,
    Guid PatternClusterId,
    string ArchetypeId,
    string TargetStack,
    string SourceSchema,
    string State,
    IReadOnlyCollection<string> Matches,
    DateTimeOffset? DecidedAt);

/// <summary>
/// W4 — pure rules: which module page and glossary entries go into a unit's prompts, how they are capped and rendered,
/// what is recorded about them, and which pattern template a package is generated from. No I/O; the loader
/// (<see cref="ProjectContextLoader"/>) reads the rows and hands them here.
/// </summary>
public static class ProjectContextRules
{
    /// <summary>Rough characters per token for English prose and code (the caps are stated in tokens).</summary>
    public const int CharsPerToken = 4;
    /// <summary>The module page is capped at about 2,000 tokens.</summary>
    public const int ModulePageMaxTokens = 2000;
    /// <summary>The glossary entries are capped at about 1,000 tokens.</summary>
    public const int GlossaryMaxTokens = 1000;
    /// <summary>At most this many glossary terms per unit, the most used first.</summary>
    public const int GlossaryMaxTerms = 40;
    /// <summary>A single definition is cut at this length.</summary>
    public const int DefinitionMaxChars = 300;

    public static int ModulePageMaxChars => ModulePageMaxTokens * CharsPerToken;
    public static int GlossaryMaxChars => GlossaryMaxTokens * CharsPerToken;

    /// <summary>The heading the background section starts with (tests and the prompt docs refer to it).</summary>
    public const string Heading = "## Project background (module page and glossary — background, not evidence)";

    private static readonly HashSet<string> Unusable = new(StringComparer.OrdinalIgnoreCase) { "REJECTED", "SUPERSEDED" };

    // ── module page ─────────────────────────────────────────────────────

    /// <summary>
    /// The module page for a unit's file: a page written for exactly that path, else (rows without a path) a page whose
    /// module name is the file's name. Rejected and superseded pages never count. Among several, the one written
    /// against the unit's own source version first, then signed before draft, then the newest.
    /// </summary>
    public static ModuleDocInput? PickModuleDoc(IEnumerable<ModuleDocInput> docs, string relativePath, Guid sourceVersionId)
    {
        var path = NormalizePath(relativePath);
        var module = Path.GetFileNameWithoutExtension(path);
        return docs
            .Where(d => !Unusable.Contains(d.State))
            .Where(d => d.FilePath is { Length: > 0 } fp
                ? string.Equals(NormalizePath(fp), path, StringComparison.OrdinalIgnoreCase)
                : string.Equals(d.ModuleName, module, StringComparison.OrdinalIgnoreCase))
            .Where(d => !string.IsNullOrWhiteSpace(d.Markdown))
            .OrderByDescending(d => d.SourceVersionId == sourceVersionId)
            .ThenByDescending(d => d.State == "SIGNED")
            .ThenByDescending(d => d.UpdatedAt)
            .FirstOrDefault();
    }

    private static readonly Regex MermaidBlock = new(@"```mermaid[\s\S]*?```", RegexOptions.Compiled);
    private static readonly Regex BlankRuns = new(@"\n{3,}", RegexOptions.Compiled);

    /// <summary>The page body for the prompt: diagrams dropped, cut at a line boundary under the cap.</summary>
    public static (string Text, bool Truncated) RenderModulePage(ModuleDocInput doc, int maxChars)
    {
        var text = MermaidBlock.Replace(doc.Markdown.Replace("\r\n", "\n"), "");
        text = BlankRuns.Replace(text, "\n\n").Trim();
        if (text.Length <= maxChars) return (text, false);
        var cut = text.LastIndexOf('\n', Math.Max(0, maxChars - 1));
        if (cut < maxChars / 2) cut = maxChars;
        return (text[..cut].TrimEnd() + "\n\n… (the rest of the page is left out to keep the prompt short)", true);
    }

    // ── glossary ────────────────────────────────────────────────────────

    /// <summary>
    /// The glossary entries whose term occurs in the unit's source (as a whole word or phrase, any case), the most used
    /// first; one entry per term (signed before draft, then the newest), capped at <paramref name="maxTerms"/> and
    /// <paramref name="maxChars"/> of rendered text. Returns the chosen entries, how many terms the source uses in all,
    /// and whether some were left out.
    /// </summary>
    public static (IReadOnlyList<GlossaryHit> Hits, int UsedInSource, bool Truncated) SelectGlossary(
        IEnumerable<GlossaryEntryInput> entries, string unitSource, int maxTerms, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(unitSource)) return (Array.Empty<GlossaryHit>(), 0, false);
        var byTerm = entries
            .Where(e => !Unusable.Contains(e.State) && !string.IsNullOrWhiteSpace(e.Term) && !string.IsNullOrWhiteSpace(e.Definition))
            .GroupBy(e => e.Term.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(e => e.State == "SIGNED").ThenByDescending(e => e.UpdatedAt).First());
        var used = byTerm
            .Select(e => new GlossaryHit(e, Occurrences(e.Term, unitSource)))
            .Where(h => h.Occurrences > 0)
            .OrderByDescending(h => h.Occurrences)
            .ThenBy(h => h.Entry.Term, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var chosen = new List<GlossaryHit>();
        var chars = 0;
        foreach (var h in used)
        {
            if (chosen.Count >= maxTerms) break;
            var line = GlossaryLine(h.Entry);
            if (chars + line.Length > maxChars) break;
            chosen.Add(h);
            chars += line.Length;
        }
        return (chosen, used.Count, chosen.Count < used.Count);
    }

    /// <summary>
    /// How often a glossary term occurs in source text: whole words only (a letter or digit on either side is not a
    /// boundary; an underscore is, so <c>POL</c> is found in <c>POL_NO</c>), any case, the words of a phrase separated
    /// by any whitespace. Terms shorter than two characters never match.
    /// </summary>
    public static int Occurrences(string term, string source)
    {
        var t = term.Trim();
        if (t.Length < 2) return 0;
        var words = t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape);
        var pattern = $"(?<![A-Za-z0-9]){string.Join(@"\s+", words)}(?![A-Za-z0-9])";
        try
        {
            return Regex.Matches(source, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)).Count;
        }
        catch (RegexMatchTimeoutException)
        {
            return 0;
        }
    }

    private static string GlossaryLine(GlossaryEntryInput e)
    {
        var def = OneLine(e.Definition);
        if (def.Length > DefinitionMaxChars) def = def[..DefinitionMaxChars].TrimEnd() + "…";
        return $"- **{OneLine(e.Term)}** — {def}\n";
    }

    // ── the unit's context ──────────────────────────────────────────────

    /// <summary>
    /// The routine's own lines of its file (1-based, inclusive) — what the glossary is matched against; the whole text
    /// when the range is unknown or out of bounds.
    /// </summary>
    public static string UnitSlice(string fileText, int lineStart, int lineEnd)
    {
        if (string.IsNullOrEmpty(fileText) || lineStart < 1 || lineEnd < lineStart) return fileText ?? "";
        var lines = fileText.Replace("\r\n", "\n").Split('\n');
        if (lineStart > lines.Length) return fileText;
        var end = Math.Min(lineEnd, lines.Length);
        return string.Join("\n", lines[(lineStart - 1)..end]);
    }

    /// <summary>Choose and cap a unit's module page and glossary entries.</summary>
    public static UnitProjectContext Build(
        IEnumerable<ModuleDocInput> moduleDocs,
        IEnumerable<GlossaryEntryInput> glossary,
        string relativePath,
        Guid sourceVersionId,
        string unitSource,
        int? modulePageMaxChars = null,
        int? glossaryMaxChars = null,
        int? glossaryMaxTerms = null)
    {
        var doc = PickModuleDoc(moduleDocs, relativePath, sourceVersionId);
        string? page = null;
        var pageCut = false;
        if (doc is not null) (page, pageCut) = RenderModulePage(doc, modulePageMaxChars ?? ModulePageMaxChars);
        var (hits, used, glossCut) = SelectGlossary(glossary, unitSource, glossaryMaxTerms ?? GlossaryMaxTerms, glossaryMaxChars ?? GlossaryMaxChars);
        return new UnitProjectContext(string.IsNullOrWhiteSpace(page) ? null : doc, page, pageCut, hits, used, glossCut);
    }

    /// <summary>
    /// The background section for a prompt's user turn; empty when there is nothing to say (the prompt then reads
    /// exactly as before W4). It states plainly that this is background, not evidence: a spec still cites the
    /// source's own lines, and code keeps the signed spec as its ground truth.
    /// </summary>
    public static string Render(UnitProjectContext ctx, ProjectContextUse use)
    {
        if (ctx.IsEmpty) return "";
        var sb = new StringBuilder();
        sb.AppendLine(Heading);
        sb.AppendLine();
        sb.AppendLine(use switch
        {
            ProjectContextUse.Spec =>
                "The project's documentation below was written from the source by an earlier pass and may be a draft. Use it to understand the domain " +
                "and to word the spec in the project's own vocabulary. It is NOT evidence: every claim must still cite lines of the source file below, " +
                "and a citation always names lines of that source — never this background. Something you can only support from this background is not " +
                "a claim: leave it out, or ask it as an open question.",
            ProjectContextUse.Code =>
                "The project's documentation below was written from the source by an earlier pass and may be a draft. The signed spec stays the ground " +
                "truth for behaviour; nothing here adds behaviour. Use it to name things: where the signed spec does not name a class, method, field or " +
                "message itself, prefer the glossary's expansion of a term (for example a field the source calls `POL_NO` becomes `policyNumber` when the " +
                "glossary says POL = policy), and keep names consistent with the module page.",
            _ =>
                "The project's documentation below was written from the source by an earlier pass and may be a draft. This is a faithful 1:1 conversion: " +
                "every type, member and routine keeps the source's own name. Use the background only to understand the code and to write clearer " +
                "comments; it adds no behaviour and renames nothing.",
        });
        sb.AppendLine();
        if (ctx.HasModulePage)
        {
            var d = ctx.ModuleDoc!;
            sb.Append("### Module page: `").Append(d.ModuleName).Append('`');
            if (!string.IsNullOrEmpty(d.FilePath)) sb.Append(" (").Append(d.FilePath).Append(')');
            sb.Append(" — ").Append(d.State.ToLowerInvariant()).AppendLine();
            sb.AppendLine();
            sb.AppendLine(ctx.ModulePage!.Trim());
            sb.AppendLine();
        }
        if (ctx.HasGlossary)
        {
            sb.Append("### Glossary terms this code uses");
            if (ctx.GlossaryTruncated) sb.Append(" (the ").Append(ctx.Glossary.Count).Append(" most used of ").Append(ctx.GlossaryUsedInSource).Append(')');
            sb.AppendLine();
            sb.AppendLine();
            foreach (var h in ctx.Glossary) sb.Append(GlossaryLine(h.Entry));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>Approximate tokens of a rendered section (characters / 4).</summary>
    public static int ApproxTokens(string rendered) => (rendered.Length + CharsPerToken - 1) / CharsPerToken;

    // ── metadata ────────────────────────────────────────────────────────

    /// <summary>
    /// What is recorded on the spec / package (<c>context_json</c>): which doc sections were supplied (ids, states,
    /// source versions, last update), how much text, whether it was cut, and for code the template choice.
    /// </summary>
    public static string ToMetadata(UnitProjectContext ctx, string rendered, TemplateChoice? template = null)
    {
        var root = new JsonObject
        {
            ["v"] = 1,
            ["approxTokens"] = ApproxTokens(rendered),
            ["moduleDoc"] = ctx.HasModulePage
                ? new JsonObject
                {
                    ["sectionId"] = ctx.ModuleDoc!.SectionId.ToString(),
                    ["moduleName"] = ctx.ModuleDoc.ModuleName,
                    ["filePath"] = ctx.ModuleDoc.FilePath,
                    ["state"] = ctx.ModuleDoc.State,
                    ["sourceVersionId"] = ctx.ModuleDoc.SourceVersionId.ToString(),
                    ["updatedAt"] = ctx.ModuleDoc.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                    ["chars"] = ctx.ModulePage!.Length,
                    ["truncated"] = ctx.ModulePageTruncated,
                }
                : null,
            ["glossary"] = ctx.HasGlossary
                ? new JsonObject
                {
                    ["entries"] = new JsonArray(ctx.Glossary.Select(h => (JsonNode)new JsonObject
                    {
                        ["sectionId"] = h.Entry.SectionId.ToString(),
                        ["term"] = h.Entry.Term,
                        ["state"] = h.Entry.State,
                        ["sourceVersionId"] = h.Entry.SourceVersionId.ToString(),
                        ["updatedAt"] = h.Entry.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                        ["occurrences"] = h.Occurrences,
                    }).ToArray()),
                    ["usedInSource"] = ctx.GlossaryUsedInSource,
                    ["truncated"] = ctx.GlossaryTruncated,
                }
                : null,
        };
        if (template is not null)
            root["template"] = new JsonObject
            {
                ["applied"] = template.Applied,
                ["archetypeId"] = template.ArchetypeId,
                ["proposalId"] = template.ProposalId?.ToString(),
                ["clusterId"] = template.ClusterId?.ToString(),
                ["clusterLabel"] = template.ClusterLabel,
                ["reason"] = template.Reason,
            };
        return root.ToJsonString();
    }

    /// <summary>What a recorded <c>context_json</c> says was used (for the workflow's coverage counts). Null/unreadable = nothing.</summary>
    public static (bool ModuleDoc, bool Glossary, bool Template) ReadUse(string? contextJson)
    {
        if (string.IsNullOrWhiteSpace(contextJson)) return (false, false, false);
        try
        {
            using var doc = JsonDocument.Parse(contextJson);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return (false, false, false);
            var module = r.TryGetProperty("moduleDoc", out var m) && m.ValueKind == JsonValueKind.Object;
            var gloss = r.TryGetProperty("glossary", out var g) && g.ValueKind == JsonValueKind.Object;
            var template = r.TryGetProperty("template", out var t) && t.ValueKind == JsonValueKind.Object
                && t.TryGetProperty("applied", out var a) && a.ValueKind == JsonValueKind.True;
            return (module, gloss, template);
        }
        catch (JsonException)
        {
            return (false, false, false);
        }
    }

    /// <summary>One line for a package's notes and the scaffold card: "Pattern template x · module page y · 12 glossary terms".</summary>
    public static string Note(string? contextJson)
    {
        if (string.IsNullOrWhiteSpace(contextJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(contextJson);
            var r = doc.RootElement;
            var parts = new List<string>();
            if (r.TryGetProperty("template", out var t) && t.ValueKind == JsonValueKind.Object)
                parts.Add(t.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString()! : "");
            if (r.TryGetProperty("moduleDoc", out var m) && m.ValueKind == JsonValueKind.Object)
                parts.Add($"Module page `{Str(m, "moduleName")}` ({Str(m, "state").ToLowerInvariant()}) given as background.");
            if (r.TryGetProperty("glossary", out var g) && g.ValueKind == JsonValueKind.Object
                && g.TryGetProperty("entries", out var e) && e.ValueKind == JsonValueKind.Array)
                parts.Add($"{e.GetArrayLength()} glossary term{(e.GetArrayLength() == 1 ? "" : "s")} given as background.");
            return string.Join(" ", parts.Where(p => p.Length > 0));
        }
        catch (JsonException)
        {
            return "";
        }
    }

    // ── pattern templates ───────────────────────────────────────────────

    /// <summary>
    /// The pattern template a canonical package is generated from. Applied only when the project's decision says to use
    /// pattern templates, the unit belongs to a pattern cluster (by member id, else by an approved template that names
    /// the unit), and that pattern has an approved (PRODUCTION) template for the same target stack and source language.
    /// Otherwise the reason says why and generation picks the archetype exactly as before.
    /// </summary>
    /// <param name="useTemplates">The active decision's <c>use_templates</c>; null = no decision recorded.</param>
    public static TemplateChoice ChooseTemplate(
        bool? useTemplates,
        string targetStack,
        string sourceSchema,
        Guid unitId,
        string unitName,
        IReadOnlyList<TemplateCluster> clusters,
        IReadOnlyList<TemplateProposal> proposals)
    {
        if (useTemplates is null) return TemplateChoice.None("No decision is recorded, so the default archetype was used.");
        if (useTemplates == false) return TemplateChoice.None("The decision does not use pattern templates, so the default archetype was used.");
        if (FaithfulConversion.IsFaithful(targetStack))
            return TemplateChoice.None("A faithful 1:1 conversion keeps its own build shell; pattern templates apply to canonical generation.");

        bool Approved(TemplateProposal p) =>
            p.State == "PRODUCTION"
            && string.Equals(p.TargetStack, targetStack, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(p.SourceSchema) || string.IsNullOrEmpty(sourceSchema)
                || string.Equals(p.SourceSchema, sourceSchema, StringComparison.OrdinalIgnoreCase));
        // A proposal counts for a cluster by id, or by the archetype id the cluster suggested (the same rule as the
        // Plan gate: a re-run of the pattern analysis gives the same pattern a new cluster id).
        static bool For(TemplateCluster c, TemplateProposal p) =>
            p.PatternClusterId == c.Id || (c.SuggestedArchetypeName.Length > 0 && p.ArchetypeId == c.SuggestedArchetypeName);

        var cluster = clusters.Where(c => c.MemberIds.Contains(unitId)).OrderByDescending(c => c.MemberIds.Count).FirstOrDefault();
        if (cluster is null)
        {
            // A re-ingested project gives its units new ids; an approved template still names its members.
            var byName = proposals.Where(Approved)
                .Where(p => p.Matches.Any(m => string.Equals(m, unitName, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(p => p.DecidedAt).FirstOrDefault();
            if (byName is null)
                return TemplateChoice.None($"`{unitName}` is in no pattern with an approved template, so the default archetype was used.");
            var named = clusters.FirstOrDefault(c => For(c, byName));
            return new TemplateChoice(byName.ArchetypeId,
                $"Pattern template `{byName.ArchetypeId}` (approved) was used: the decision uses pattern templates and the template names `{unitName}`.",
                byName.Id, named?.Id, named?.Label);
        }

        var forCluster = proposals.Where(p => For(cluster, p)).ToList();
        var approved = forCluster.Where(Approved).OrderByDescending(p => p.DecidedAt).FirstOrDefault();
        if (approved is not null)
            return new TemplateChoice(approved.ArchetypeId,
                $"Pattern template `{approved.ArchetypeId}` (approved) was used: the decision uses pattern templates and `{unitName}` belongs to the pattern “{cluster.Label}”.",
                approved.Id, cluster.Id, cluster.Label);
        var otherStack = forCluster.FirstOrDefault(p => p.State == "PRODUCTION"
            && !string.Equals(p.TargetStack, targetStack, StringComparison.OrdinalIgnoreCase));
        var otherSource = forCluster.FirstOrDefault(p => p.State == "PRODUCTION");
        var reason = otherStack is not null
            ? $"The pattern “{cluster.Label}” has an approved template for {otherStack.TargetStack}, not {targetStack}, so the default archetype was used."
            : otherSource is not null
                ? $"The pattern “{cluster.Label}” has an approved template for {otherSource.SourceSchema} source, not {sourceSchema}, so the default archetype was used."
            : forCluster.Count > 0
                ? $"The pattern “{cluster.Label}” has a template that is not approved yet ({string.Join(", ", forCluster.Select(p => p.State.ToLowerInvariant()).Distinct())}), so the default archetype was used."
                : $"The pattern “{cluster.Label}” has no template yet, so the default archetype was used.";
        return new TemplateChoice(null, reason, null, cluster.Id, cluster.Label);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static string NormalizePath(string p)
    {
        var s = p.Replace('\\', '/');
        while (s.StartsWith("./", StringComparison.Ordinal)) s = s[2..];
        return s.TrimStart('/');
    }

    private static string OneLine(string s) => Regex.Replace(s.Trim(), @"\s+", " ");

    private static string Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
