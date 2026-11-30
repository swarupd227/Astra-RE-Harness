using System.Text.Json;
using Astra.Api.Llm.Archetypes;
using Astra.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Llm;

/// <summary>
/// W4 — reads what <see cref="ProjectContextRules"/> needs for one code unit: the project's module pages and glossary
/// entries (doc sections), and for code generation the active decision, the latest successful pattern run's clusters and
/// the project's archetype proposals. Best effort throughout: a prompt is never refused or delayed because the
/// background could not be read — it is built without it and the reason is logged.
/// </summary>
public sealed class ProjectContextLoader
{
    private readonly ILogger<ProjectContextLoader> _log;
    private readonly ArchetypeRegistry? _archetypes;

    public ProjectContextLoader(ILogger<ProjectContextLoader> log, ArchetypeRegistry? archetypes = null)
    {
        _log = log;
        _archetypes = archetypes;
    }

    /// <summary>The module page and the glossary entries for a unit, capped (see <see cref="ProjectContextRules.Build"/>).</summary>
    /// <param name="unitSource">The text the glossary terms are matched against: the routine's own lines, or the whole unit.</param>
    public async Task<UnitProjectContext> ForUnitAsync(
        AppDbContext db, Guid corpusId, Guid sourceVersionId, string relativePath, string unitSource, CancellationToken ct)
    {
        try
        {
            var module = Path.GetFileNameWithoutExtension(relativePath.Replace('\\', '/'));
            var moduleRows = await db.DocSections.AsNoTracking()
                .Where(d => d.CorpusId == corpusId && d.SectionKind == "module" && d.ModuleName == module
                            && d.State != "REJECTED" && d.State != "SUPERSEDED")
                .Select(d => new { d.Id, d.ModuleName, d.State, d.SourceVersionId, d.UpdatedAt, d.PayloadJson, d.RenderedMarkdown })
                .ToListAsync(ct);
            var modules = moduleRows.Select(r => new ModuleDocInput(
                r.Id, r.ModuleName ?? module, Str(r.PayloadJson, "filePath"), r.State, r.SourceVersionId, r.UpdatedAt,
                Str(r.PayloadJson, "markdown") is { Length: > 0 } md ? md : r.RenderedMarkdown ?? "")).ToList();

            var glossaryRows = await db.DocSections.AsNoTracking()
                .Where(d => d.CorpusId == corpusId && d.SectionKind == "glossary" && d.State != "REJECTED" && d.State != "SUPERSEDED")
                .Select(d => new { d.Id, d.State, d.SourceVersionId, d.UpdatedAt, d.PayloadJson, d.RenderedMarkdown })
                .ToListAsync(ct);
            var glossary = glossaryRows.Select(r => new GlossaryEntryInput(
                r.Id, Str(r.PayloadJson, "term") ?? "", Str(r.PayloadJson, "definition") ?? DefinitionFromMarkdown(r.RenderedMarkdown),
                r.State, r.SourceVersionId, r.UpdatedAt)).ToList();

            return ProjectContextRules.Build(modules, glossary, relativePath, sourceVersionId, unitSource);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not read the module page / glossary for {Path}; prompting without them", relativePath);
            return UnitProjectContext.Empty;
        }
    }

    /// <summary>
    /// The pattern template for a unit's canonical package (see <see cref="ProjectContextRules.ChooseTemplate"/>). An
    /// approved template that the live registry does not hold yet is registered from its proposal row; if that fails,
    /// the default pick is used and the reason says so.
    /// </summary>
    public async Task<TemplateChoice> ChooseTemplateAsync(
        AppDbContext db, Guid corpusId, Guid unitId, string unitName, string targetStack, string sourceSchema, CancellationToken ct)
    {
        try
        {
            var decision = await db.ProjectDecisions.AsNoTracking()
                .Where(d => d.CorpusId == corpusId && d.SupersededAt == null)
                .OrderByDescending(d => d.DecidedAt)
                .Select(d => new { d.UseTemplates }).FirstOrDefaultAsync(ct);
            if (decision is not { UseTemplates: true })
                return ProjectContextRules.ChooseTemplate(decision?.UseTemplates, targetStack, sourceSchema, unitId, unitName,
                    Array.Empty<TemplateCluster>(), Array.Empty<TemplateProposal>());

            var run = await db.PatternAnalysisRuns.AsNoTracking()
                .Where(r => r.CorpusId == corpusId && r.State == "SUCCEEDED").OrderByDescending(r => r.StartedAt)
                .Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
            var clusters = run is { } runId
                ? (await db.PatternClusters.AsNoTracking().Where(c => c.PatternAnalysisRunId == runId)
                        .Select(c => new { c.Id, c.Label, c.SuggestedArchetypeName, c.MemberSubroutineIdsJson }).ToListAsync(ct))
                    .Select(c => new TemplateCluster(c.Id, c.Label, c.SuggestedArchetypeName ?? "", ParseIds(c.MemberSubroutineIdsJson)))
                    .ToList()
                : new List<TemplateCluster>();
            var proposals = (await db.ArchetypeProposals.AsNoTracking().Where(p => p.CorpusId == corpusId)
                    .Select(p => new { p.Id, p.PatternClusterId, p.ProposedArchetypeId, p.TargetStack, p.SourceSchema, p.State, p.MatchesJson, p.DecidedAt })
                    .ToListAsync(ct))
                .Select(p => new TemplateProposal(p.Id, p.PatternClusterId, p.ProposedArchetypeId, p.TargetStack, p.SourceSchema ?? "", p.State,
                    ParseStrings(p.MatchesJson), p.DecidedAt))
                .ToList();

            var choice = ProjectContextRules.ChooseTemplate(true, targetStack, sourceSchema, unitId, unitName, clusters, proposals);
            if (!choice.Applied || _archetypes is null) return choice;
            if (_archetypes.Get(targetStack, choice.ArchetypeId!) is not null) return choice;
            var row = await db.ArchetypeProposals.AsNoTracking().FirstOrDefaultAsync(p => p.Id == choice.ProposalId, ct);
            if (row is null) return TemplateChoice.None($"The approved template `{choice.ArchetypeId}` could not be loaded, so the default archetype was used.");
            _archetypes.RegisterLive(PatternAnalysis.ArchetypeAuthoringService.BuildLoadedArchetype(row));
            return choice;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not choose a pattern template for {Unit}; generating with the default archetype", unitName);
            return TemplateChoice.None("The pattern templates could not be read, so the default archetype was used.");
        }
    }

    private static string? Str(JsonDocument? doc, string prop) =>
        doc is { RootElement.ValueKind: JsonValueKind.Object } && doc.RootElement.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>A glossary row without a structured definition: its rendered markdown without the "### TERM" heading.</summary>
    private static string DefinitionFromMarkdown(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var lines = markdown.Replace("\r\n", "\n").Split('\n').Where(l => !l.TrimStart().StartsWith('#'));
        return string.Join(" ", lines.Select(l => l.Trim()).Where(l => l.Length > 0));
    }

    /// <summary>A cluster's members: <c>[{subroutineId, subroutineName, specId}]</c> (or plain id strings on old rows).</summary>
    public static IReadOnlyCollection<Guid> ParseIds(string? json)
    {
        var set = new HashSet<Guid>();
        if (string.IsNullOrWhiteSpace(json)) return set;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return set;
            foreach (var m in doc.RootElement.EnumerateArray())
            {
                var s = m.ValueKind == JsonValueKind.String ? m.GetString()
                    : m.ValueKind == JsonValueKind.Object && m.TryGetProperty("subroutineId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString()
                    : null;
                if (Guid.TryParse(s, out var g)) set.Add(g);
            }
        }
        catch (JsonException) { }
        return set;
    }

    private static IReadOnlyCollection<string> ParseStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}
