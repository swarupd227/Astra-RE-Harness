using System.Text.Json;
using Astra.Api.Artefacts;
using Astra.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Workflow;

/// <summary>
/// Loads a <see cref="WorkflowSnapshot"/> for one project from data that already exists (corpus, parsed units, pattern
/// runs, doc sections, migration plans, specs, generated code and its gate results, assemblies) and hands it to the pure
/// <see cref="ProjectWorkflowDeriver"/>. Read-only: nothing is written, nothing is cached.
/// </summary>
public sealed class ProjectWorkflowService
{
    private static readonly string[] Stages = { "COMPILE", "TEST_PACK", "EQUIVALENCE" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IConfiguration _config;

    public ProjectWorkflowService(IConfiguration config) => _config = config;

    /// <summary><c>Workflow:Enforce</c> (default false). W1 only reports it; refusals are logged, never enforced.</summary>
    public bool Enforce => _config.GetValue("Workflow:Enforce", false);

    public async Task<ProjectWorkflow?> GetAsync(AppDbContext db, Guid corpusId, CancellationToken ct)
    {
        var snapshot = await LoadSnapshotAsync(db, corpusId, ct);
        return snapshot is null ? null : ProjectWorkflowDeriver.Derive(snapshot);
    }

    public async Task<WorkflowSnapshot?> LoadSnapshotAsync(AppDbContext db, Guid corpusId, CancellationToken ct)
    {
        var corpus = await db.Corpora.AsNoTracking().FirstOrDefaultAsync(c => c.Id == corpusId, ct);
        if (corpus is null) return null;
        var settings = ProjectSettings.Parse(corpus.SettingsJson);

        var subs = corpus.LatestVersionId is { } versionId
            ? await (
                from s in db.Subroutines.AsNoTracking()
                join f in db.SourceFiles.AsNoTracking() on s.SourceFileId equals f.Id
                where f.SourceVersionId == versionId
                select new { s.Id, s.Name, s.SourceLanguage }).ToListAsync(ct)
            : new();
        var subIds = subs.Select(s => s.Id).ToList();
        var language = subs.GroupBy(s => s.SourceLanguage).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();

        // Latest spec per unit → latest generated package per spec → latest result per gate (as the flow board reads them).
        var specs = subIds.Count == 0 ? new() : await db.Specs.AsNoTracking()
            .Where(sp => subIds.Contains(sp.SubroutineId))
            .Select(sp => new { sp.Id, sp.SubroutineId, sp.State, sp.UpdatedAt }).ToListAsync(ct);
        var latestSpec = specs.GroupBy(sp => sp.SubroutineId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).First());
        var specIds = latestSpec.Values.Select(sp => sp.Id).ToList();
        var scaffolds = specIds.Count == 0 ? new() : await db.Scaffolds.AsNoTracking()
            .Where(sc => specIds.Contains(sc.SpecId))
            .Select(sc => new { sc.Id, sc.SpecId, sc.GeneratedAt }).ToListAsync(ct);
        var latestScaffold = scaffolds.GroupBy(sc => sc.SpecId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.GeneratedAt).First().Id);
        var scaffoldIds = latestScaffold.Values.ToList();
        var runs = scaffoldIds.Count == 0 ? new() : await db.ValidationRuns.AsNoTracking()
            .Where(r => scaffoldIds.Contains(r.ScaffoldId) && Stages.Contains(r.Stage))
            .Select(r => new { r.ScaffoldId, r.Stage, r.Status, r.StartedAt }).ToListAsync(ct);
        var latestRun = runs.GroupBy(r => (r.ScaffoldId, r.Stage))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.StartedAt).First().Status);

        var nameById = subs.ToDictionary(s => s.Id, s => s.Name);
        var units = latestSpec.Values.Select(sp =>
        {
            var scaffold = latestScaffold.TryGetValue(sp.Id, out var sid) ? sid : (Guid?)null;
            string? Gate(string stage) => scaffold is { } id && latestRun.TryGetValue((id, stage), out var st) ? st : null;
            return new WorkflowUnit(sp.SubroutineId, nameById.GetValueOrDefault(sp.SubroutineId, ""), sp.State, scaffold is not null,
                Gate("COMPILE"), Gate("TEST_PACK"), Gate("EQUIVALENCE"));
        }).ToList();

        var patternRun = await db.PatternAnalysisRuns.AsNoTracking()
            .Where(r => r.CorpusId == corpusId).OrderByDescending(r => r.StartedAt)
            .Select(r => new { r.Id, r.State }).FirstOrDefaultAsync(ct);
        var lastGoodRun = await db.PatternAnalysisRuns.AsNoTracking()
            .Where(r => r.CorpusId == corpusId && r.State == "SUCCEEDED").OrderByDescending(r => r.StartedAt)
            .Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
        var clusters = lastGoodRun is { } runId
            ? await db.PatternClusters.AsNoTracking().CountAsync(c => c.PatternAnalysisRunId == runId, ct)
            : 0;

        var docCounts = await db.DocSections.AsNoTracking()
            .Where(d => d.CorpusId == corpusId && d.State != "SUPERSEDED")
            .GroupBy(d => d.SectionKind).Select(g => new { Kind = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Kind, x => x.Count, ct);

        var plan = await db.MigrationPlans.AsNoTracking()
            .Where(p => p.CorpusId == corpusId && p.Status != "archived" && p.ArchivedAt == null)
            .OrderByDescending(p => p.Status == "approved").ThenByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(ct);
        WorkflowPlan? planSnap = null;
        if (plan is not null)
        {
            var waves = await db.MigrationWaves.AsNoTracking().Where(w => w.MigrationPlanId == plan.Id)
                .OrderBy(w => w.WaveNumber).ToListAsync(ct);
            planSnap = new WorkflowPlan(plan.Id, plan.Status,
                waves.Select(w => new WorkflowWave(w.Id, w.WaveNumber, w.Name, ParseIds(w.PlannedRoutineIdsJson))).ToList());
        }

        var assemblies = (await db.ModuleAssemblies.AsNoTracking().Where(a => a.CorpusId == corpusId)
                .Select(a => new { a.Id, a.SelectionJson, a.State, a.CompileStatus, a.TestStatus, a.TestsTotal, a.TestsFailed, a.UnitCount, a.CreatedAt })
                .ToListAsync(ct))
            .Select(a => new WorkflowAssembly(a.Id, WaveIdOf(a.SelectionJson), a.State, a.CompileStatus, a.TestStatus,
                a.TestsTotal, a.TestsFailed, a.UnitCount, a.CreatedAt))
            .ToList();

        return new WorkflowSnapshot
        {
            CorpusId = corpus.Id,
            CorpusName = corpus.Name,
            CorpusState = corpus.State,
            HasVersion = corpus.LatestVersionId is not null,
            FileCount = corpus.FileCount,
            RoutineCount = subs.Count,
            ExpectedCountKeys = settings.ExpectedCounts.Count,
            PatternRunState = patternRun?.State,
            ClusterCount = clusters,
            DocCounts = docCounts,
            TargetStack = settings.TargetStack,
            DefaultTarget = Llm.TargetStacks.DefaultFor(language),
            Plan = planSnap,
            Units = units,
            Assemblies = assemblies,
            ThresholdPercent = settings.Workflow?.PassThresholdPercent ?? WorkflowSettings.DefaultPassThresholdPercent,
            Enforce = Enforce,
        };
    }

    private static IReadOnlyList<Guid> ParseIds(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>())
                .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<Guid>();
        }
    }

    /// <summary>The wave an assembly was asked for (<c>selection_json.waveId</c>), null when it was a path or unit list.</summary>
    public static Guid? WaveIdOf(string? selectionJson)
    {
        if (string.IsNullOrWhiteSpace(selectionJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(selectionJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("waveId", out var w) && w.ValueKind == JsonValueKind.String
                   && Guid.TryParse(w.GetString(), out var g) ? g : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
