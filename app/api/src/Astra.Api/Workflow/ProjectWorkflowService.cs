using System.Globalization;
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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IConfiguration _config;

    public ProjectWorkflowService(IConfiguration config) => _config = config;

    /// <summary>
    /// <c>Workflow:Enforce</c>, the global kill switch (W2 default true in appsettings.json; absent = false). When false
    /// nothing is enforced anywhere; when true a project is enforced if its own <c>workflow.enforce</c> setting is.
    /// </summary>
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
                select new { s.Id, s.Name, s.SourceLanguage, f.RelativePath }).ToListAsync(ct)
            : new();
        var subIds = subs.Select(s => s.Id).ToList();
        var language = subs.GroupBy(s => s.SourceLanguage).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();

        // Latest spec per unit → latest generated package per spec → latest result per gate (as the flow board reads them).
        var specs = subIds.Count == 0 ? new() : await db.Specs.AsNoTracking()
            .Where(sp => subIds.Contains(sp.SubroutineId))
            .Select(sp => new { sp.Id, sp.SubroutineId, sp.State, sp.UpdatedAt, sp.ContextJson }).ToListAsync(ct);
        var latestSpec = specs.GroupBy(sp => sp.SubroutineId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).First());
        var specIds = latestSpec.Values.Select(sp => sp.Id).ToList();
        var scaffolds = specIds.Count == 0 ? new() : await db.Scaffolds.AsNoTracking()
            .Where(sc => specIds.Contains(sc.SpecId))
            .Select(sc => new { sc.Id, sc.SpecId, sc.GeneratedAt, sc.ContextJson, sc.TargetPlatform }).ToListAsync(ct);
        var latestScaffold = scaffolds.GroupBy(sc => sc.SpecId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.GeneratedAt).First().Id);
        var scaffoldContext = scaffolds.ToDictionary(sc => sc.Id, sc => sc.ContextJson);
        var scaffoldTarget = scaffolds.ToDictionary(sc => sc.Id, sc => sc.TargetPlatform);
        var subById = subs.ToDictionary(s => s.Id);
        var scaffoldIds = latestScaffold.Values.ToList();
        var runs = scaffoldIds.Count == 0 ? new() : await db.ValidationRuns.AsNoTracking()
            .Where(r => scaffoldIds.Contains(r.ScaffoldId))
            .Select(r => new { r.Id, r.ScaffoldId, r.Stage, r.Status, r.StartedAt }).ToListAsync(ct);
        var latestRunRow = runs.GroupBy(r => (r.ScaffoldId, r.Stage))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.StartedAt).First());
        var latestRun = latestRunRow.ToDictionary(kv => kv.Key, kv => kv.Value.Status);

        // W3: the latest review per (unit, EQUIVALENCE run); it counts only for the run it names.
        var reviewRows = await db.EquivalenceReviews.AsNoTracking()
            .Where(r => r.CorpusId == corpusId && r.ValidationRunId != null)
            .Select(r => new { r.SubroutineId, r.ValidationRunId, r.Verdict, r.ReviewedAt }).ToListAsync(ct);
        var reviewOf = reviewRows.GroupBy(r => (r.SubroutineId, r.ValidationRunId!.Value))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.ReviewedAt).First().Verdict);

        var nameById = subs.ToDictionary(s => s.Id, s => s.Name);
        var units = latestSpec.Values.Select(sp =>
        {
            var scaffold = latestScaffold.TryGetValue(sp.Id, out var sid) ? sid : (Guid?)null;
            string? Gate(string stage) => scaffold is { } id && latestRun.TryGetValue((id, stage), out var st) ? st : null;
            string? review = null;
            if (scaffold is { } scId && latestRunRow.TryGetValue((scId, "EQUIVALENCE"), out var eq) && eq.Status == "FAILED"
                && reviewOf.TryGetValue((sp.SubroutineId, eq.Id), out var verdict))
                review = verdict;
            return new WorkflowUnit(sp.SubroutineId, nameById.GetValueOrDefault(sp.SubroutineId, ""), sp.State, scaffold is not null,
                Gate("COMPILE"), Gate("TEST_PACK"), Gate("EQUIVALENCE"), review,
                // W4: what project context the spec / the package was made with (reported, not gating).
                UnitContextUse.From(sp.ContextJson),
                scaffold is { } scx ? UnitContextUse.From(scaffoldContext.GetValueOrDefault(scx)) : null,
                // W5: whether an equivalence check compares this unit's latest package with its source.
                scaffold is { } sce && subById.TryGetValue(sp.SubroutineId, out var unit)
                    && EquivalenceApplicability.Applies(unit.SourceLanguage, scaffoldTarget.GetValueOrDefault(sce), unit.RelativePath));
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

        var docRows = await db.DocSections.AsNoTracking()
            .Where(d => d.CorpusId == corpusId && d.State != "SUPERSEDED")
            .GroupBy(d => d.SectionKind).Select(g => new { Kind = g.Key, Count = g.Count(), Changed = g.Max(x => x.UpdatedAt) })
            .ToListAsync(ct);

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

        var decisionRow = await db.ProjectDecisions.AsNoTracking()
            .Where(d => d.CorpusId == corpusId && d.SupersededAt == null)
            .OrderByDescending(d => d.DecidedAt).FirstOrDefaultAsync(ct);

        var subIdSet = subIds.ToHashSet();
        var deferred = (await db.WorkflowDeferrals.AsNoTracking()
                .Where(d => d.CorpusId == corpusId && d.LiftedAt == null)
                .OrderBy(d => d.DeferredAt)
                .Select(d => new { d.SubroutineId, d.Reason }).ToListAsync(ct))
            .Where(d => subIdSet.Contains(d.SubroutineId))
            .GroupBy(d => d.SubroutineId).ToDictionary(g => g.Key, g => g.Last().Reason);

        // W3: the decision's scope against the plan's waves, and the standing overrides active now.
        var decision = decisionRow is null ? null : ToDecision(decisionRow);
        var outOfScope = new HashSet<Guid>();
        if (decision is { ScopeKind: not "all" } && planSnap is not null)
        {
            var pathById = subs.ToDictionary(x => x.Id, x => x.RelativePath);
            foreach (var id in planSnap.Waves.SelectMany(w => w.UnitIds).Distinct())
                if (!WorkflowScopeRules.InScope(decision, id, pathById.GetValueOrDefault(id)))
                    outOfScope.Add(id);
        }
        var now = DateTimeOffset.UtcNow;
        var grants = (await db.WorkflowOverrideGrants.AsNoTracking()
                .Where(g => g.CorpusId == corpusId && g.RevokedAt == null && g.ExpiresAt > now)
                .OrderByDescending(g => g.GrantedAt).ToListAsync(ct))
            .Select(WorkflowGrants.ToGrant).ToList();

        var overrides = await db.AuditEvents.AsNoTracking()
            .CountAsync(e => e.TargetType == "corpus" && e.TargetId == corpusId && e.EventType == WorkflowGuard.OverrideEvent, ct);

        WorkflowTemplates? templates = null;
        if (lastGoodRun is { } goodRun)
        {
            var multi = await db.PatternClusters.AsNoTracking()
                .Where(c => c.PatternAnalysisRunId == goodRun && c.MemberCount > 1)
                .Select(c => new { c.Id, c.SuggestedArchetypeName }).ToListAsync(ct);
            var proposals = await db.ArchetypeProposals.AsNoTracking()
                .Where(p => p.CorpusId == corpusId)
                .Select(p => new { p.PatternClusterId, p.ProposedArchetypeId, p.State }).ToListAsync(ct);
            // A proposal counts for a cluster by id, or by the archetype id the cluster suggested (a re-run of the
            // pattern analysis gives the same pattern a new cluster id).
            bool For(Guid id, string suggested, string? p, Guid pc) => pc == id || (suggested.Length > 0 && p == suggested);
            templates = new WorkflowTemplates(
                multi.Count,
                multi.Count(c => proposals.Any(p => For(c.Id, c.SuggestedArchetypeName, p.ProposedArchetypeId, p.PatternClusterId))),
                multi.Count(c => proposals.Any(p => p.State == "PRODUCTION" && For(c.Id, c.SuggestedArchetypeName, p.ProposedArchetypeId, p.PatternClusterId))));
        }

        var assemblyRows = await db.ModuleAssemblies.AsNoTracking().Where(a => a.CorpusId == corpusId)
            .Select(a => new { a.Id, a.SelectionJson, a.State, a.CompileStatus, a.TestStatus, a.TestsTotal, a.TestsFailed, a.UnitCount, a.CreatedAt, a.CompletedAt, a.TargetStack, a.AcceptanceJson })
            .ToListAsync(ct);
        var assemblies = assemblyRows
            .Select(a => new WorkflowAssembly(a.Id, WaveIdOf(a.SelectionJson), a.State, a.CompileStatus, a.TestStatus,
                a.TestsTotal, a.TestsFailed, a.UnitCount, a.CreatedAt, a.TargetStack, AcceptanceOf(a.AcceptanceJson)))
            .ToList();

        // W5: how many requirements the acceptance tests have to answer to.
        var requirementKinds = Acceptance.AcceptanceRules.RequirementKinds;
        var requirementCount = await db.DocSections.AsNoTracking()
            .CountAsync(d => d.CorpusId == corpusId && requirementKinds.Contains(d.SectionKind) && d.State != "REJECTED" && d.State != "SUPERSEDED", ct);

        // W6: the latest closing report, and the revision of the rows it reports on (see ClosingFingerprint).
        var closing = await db.ClosingReports.AsNoTracking()
            .Where(r => r.CorpusId == corpusId).OrderByDescending(r => r.Version)
            .Select(r => new WorkflowClosingReport(r.Id, r.Version, r.Fingerprint, r.GeneratedAt, r.GeneratedBy, r.Complete))
            .FirstOrDefaultAsync(ct);
        var revision = new List<string> { $"version:{corpus.LatestVersionId}" };
        static string At(DateTimeOffset? t) => t is { } v ? v.UtcTicks.ToString(CultureInfo.InvariantCulture) : "";
        revision.AddRange(latestSpec.Values.Select(sp => $"spec:{sp.Id}:{sp.State}:{At(sp.UpdatedAt)}"));
        revision.AddRange(scaffoldIds.Select(id => $"package:{id}"));
        revision.AddRange(runs.Select(r => $"run:{r.Id}:{r.Status}"));
        revision.AddRange(assemblyRows.Select(a => $"assembly:{a.Id}:{a.State}:{At(a.CompletedAt)}:{Acceptance.AcceptanceRules.ReadReport(a.AcceptanceJson)?.RunId}"));
        revision.AddRange((await db.EquivalenceReviews.AsNoTracking().Where(r => r.CorpusId == corpusId).Select(r => r.Id).ToListAsync(ct))
            .Select(id => $"review:{id}"));
        revision.AddRange((await db.WorkflowDeferrals.AsNoTracking().Where(d => d.CorpusId == corpusId).Select(d => new { d.Id, d.LiftedAt }).ToListAsync(ct))
            .Select(d => $"deferral:{d.Id}:{At(d.LiftedAt)}"));
        revision.AddRange((await db.WorkflowOverrideGrants.AsNoTracking().Where(g => g.CorpusId == corpusId).Select(g => new { g.Id, g.RevokedAt }).ToListAsync(ct))
            .Select(g => $"grant:{g.Id}:{At(g.RevokedAt)}"));
        if (scaffoldIds.Count > 0)
            revision.AddRange((await db.QualityDecisions.AsNoTracking().Where(q => scaffoldIds.Contains(q.ScaffoldId)).Select(q => new { q.Id, q.RevokedAt }).ToListAsync(ct))
                .Select(q => $"quality:{q.Id}:{At(q.RevokedAt)}"));
        revision.AddRange(docRows.Select(d => $"docs:{d.Kind}:{d.Count}:{At(d.Changed)}"));
        if (plan is not null) revision.Add($"plan:{plan.Id}:{plan.Status}:{At(plan.ApprovedAt)}");
        revision.AddRange(settings.ExpectedCounts.Select(x => $"expected:{x.Key}:{x.Value}"));
        revision.Sort(StringComparer.Ordinal);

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
            DocCounts = docRows.ToDictionary(x => x.Kind, x => x.Count),
            TargetStack = settings.TargetStack,
            DefaultTarget = Llm.TargetStacks.DefaultFor(language),
            Plan = planSnap,
            Units = units,
            Assemblies = assemblies,
            RequirementCount = requirementCount,
            ThresholdPercent = settings.Workflow?.PassThresholdPercent ?? WorkflowSettings.DefaultPassThresholdPercent,
            EnforceGlobal = Enforce,
            EnforceProject = settings.Workflow?.Enforce ?? false,
            Decision = decision,
            Deferred = deferred,
            OverrideCount = overrides,
            Templates = templates,
            OutOfScope = outOfScope,
            Grants = grants,
            ClosingReport = closing,
            DataRevision = string.Join(';', revision),
        };
    }

    /// <summary>The counts of an assembly's stored acceptance run (<c>assemblies.acceptance_json</c>), null when it never ran.</summary>
    public static WorkflowAssemblyAcceptance? AcceptanceOf(string? json) =>
        Acceptance.AcceptanceRules.ReadReport(json) is { } r
            ? new(r.Status, r.Counts.Requirements, r.Counts.Covered, r.Counts.Passed, r.Counts.Failed, r.Counts.NotCompiled, r.Counts.NotRun,
                r.Counts.NotGenerated, r.Counts.NotCovered, r.Summary)
            : null;

    /// <summary>The latest EQUIVALENCE run (id and status) of each unit's latest generated code, as the flow board reads it.</summary>
    public static async Task<Dictionary<Guid, (Guid RunId, string Status)>> LatestEquivalenceRunsAsync(
        AppDbContext db, IReadOnlyCollection<Guid> unitIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, (Guid, string)>();
        if (unitIds.Count == 0) return result;
        var specs = await db.Specs.AsNoTracking().Where(sp => unitIds.Contains(sp.SubroutineId))
            .Select(sp => new { sp.Id, sp.SubroutineId, sp.UpdatedAt }).ToListAsync(ct);
        var latestSpec = specs.GroupBy(sp => sp.SubroutineId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).First().Id);
        var specIds = latestSpec.Values.ToList();
        var scaffolds = await db.Scaffolds.AsNoTracking().Where(sc => specIds.Contains(sc.SpecId))
            .Select(sc => new { sc.Id, sc.SpecId, sc.GeneratedAt }).ToListAsync(ct);
        var latestScaffold = scaffolds.GroupBy(sc => sc.SpecId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.GeneratedAt).First().Id);
        var scaffoldIds = latestScaffold.Values.ToList();
        var runs = await db.ValidationRuns.AsNoTracking().Where(r => scaffoldIds.Contains(r.ScaffoldId) && r.Stage == "EQUIVALENCE")
            .Select(r => new { r.Id, r.ScaffoldId, r.Status, r.StartedAt }).ToListAsync(ct);
        var latestRun = runs.GroupBy(r => r.ScaffoldId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.StartedAt).First());
        foreach (var (unit, spec) in latestSpec)
            if (latestScaffold.TryGetValue(spec, out var sc) && latestRun.TryGetValue(sc, out var run))
                result[unit] = (run.Id, run.Status);
        return result;
    }

    public static WorkflowDecision ToDecision(Persistence.Entities.ProjectDecision d) =>
        new(d.Id, d.Version, d.TargetStack, d.Mode, d.ScopeKind, ParseStrings(d.ScopeJson), d.UseTemplates, d.Rationale,
            d.DecidedBy, d.DecidedAt);

    private static IReadOnlyList<string> ParseStrings(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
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
