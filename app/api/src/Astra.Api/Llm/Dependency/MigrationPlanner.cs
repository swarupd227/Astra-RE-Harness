using System.Text.Json;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Llm.Dependency;

/// <summary>
/// Phase 8.0.b — Generates and manages dependency-aware migration
/// plans for a corpus.
///
/// Algorithm (the v1 strategy, "topological-leaves-first"):
///   1. Build the DependencyGraph via DependencyGraphBuilder.
///   2. Treat each SCC (cycle) as a single super-node — the whole
///      cycle migrates together.
///   3. Compute in-degree of each super-node in the condensation
///      DAG (call edges only; external callees + shared-storage
///      edges don't drive wave order in v1).
///   4. Kahn's BFS:
///        - Wave 1 = super-nodes with in-degree 0 (leaves, in the
///          "no in-corpus callees" sense)
///        - For each subsequent wave: remove the previous wave's
///          super-nodes; the next wave = super-nodes whose in-degree
///          dropped to 0.
///   5. Expand each super-node back to its constituent subroutine
///      IDs; sort alphabetically within an SCC for predictability.
///
/// The shared-storage edges from Phase 8.0.a are NOT used as wave-
/// order constraints in this strategy — they're surfaced as
/// readiness flags in 8.0.c instead. The wave assignment is
/// deterministic given the call graph; the same corpus produces
/// the same plan every time.
/// </summary>
public sealed class MigrationPlanner
{
    public const string DefaultStrategy = "topological-leaves-first";

    private readonly AppDbContext _db;
    private readonly DependencyGraphBuilder _graphBuilder;
    private readonly IAuditLogger _audit;
    private readonly ILogger<MigrationPlanner> _log;
    private readonly IReadOnlyDictionary<string, IPlanStrategy> _strategiesByName;
    private readonly Workflow.WorkflowGuard? _guard;
    private readonly Workflow.WorkflowNarrator? _narrator;

    public MigrationPlanner(
        AppDbContext db,
        DependencyGraphBuilder graphBuilder,
        IAuditLogger audit,
        IEnumerable<IPlanStrategy> strategies,
        ILogger<MigrationPlanner> log,
        Workflow.WorkflowGuard? guard = null,
        Workflow.WorkflowNarrator? narrator = null)
    {
        _guard = guard;
        _narrator = narrator;
        _db = db;
        _graphBuilder = graphBuilder;
        _audit = audit;
        _log = log;
        _strategiesByName = strategies.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Registered <see cref="IPlanStrategy"/> implementations.
    /// Surfaced by the strategy-listing endpoint.</summary>
    public IEnumerable<IPlanStrategy> AvailableStrategies => _strategiesByName.Values;

    /// <summary>
    /// Generate a NEW draft plan from the current state of the call
    /// graph. Persists the plan + its waves but does NOT auto-approve.
    /// Any prior approved plan for the same (corpusId, sourceVersionId)
    /// stays approved until <see cref="ApproveAsync"/> is called on the
    /// new draft.
    /// </summary>
    public async Task<MigrationPlan> GenerateDraftAsync(
        Guid corpusId,
        string strategyName,
        DevPersonaContext? actor,
        CancellationToken ct = default,
        string strategyOptionsJson = "{}",
        string? overrideReason = null)
    {
        if (!_strategiesByName.TryGetValue(strategyName, out var strategy))
            throw new ArgumentException(
                $"Strategy '{strategyName}' is not registered. " +
                $"Available: {string.Join(", ", _strategiesByName.Keys.OrderBy(s => s))}.");

        // The guided workflow: refused (WorkflowRefusedException → 409) when out of order on an enforced project.
        if (_guard is not null)
        {
            var verdict = await _guard.CheckAsync(corpusId, new Workflow.GuardRequest(Workflow.WorkflowAction.GeneratePlan, OverrideReason: overrideReason), actor, ct);
            if (verdict.Blocks) throw new Workflow.WorkflowRefusedException(verdict);
        }

        var graph = await _graphBuilder.BuildAsync(corpusId, ct)
            ?? throw new InvalidOperationException(
                $"Corpus {corpusId} has no source versions; cannot generate plan.");

        var waveAssignments = strategy.AssignWaves(graph, strategyOptionsJson);

        // W3: the Admin's decision scope (modules / units) limits what the plan takes in. The code units left out are
        // counted in the summary and the audit row, not dropped without a word; empty waves are removed.
        var decisionRow = await _db.ProjectDecisions.AsNoTracking()
            .Where(d => d.CorpusId == corpusId && d.SupersededAt == null)
            .OrderByDescending(d => d.DecidedAt).FirstOrDefaultAsync(ct);
        var decision = decisionRow is null ? null : Workflow.ProjectWorkflowService.ToDecision(decisionRow);
        var outOfScope = 0;
        if (decision is { ScopeKind: not "all" })
        {
            var pathOf = graph.Nodes.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First().SourcePath);
            var filtered = waveAssignments
                .Select(w => (IReadOnlyList<Guid>)w.Where(id => Workflow.WorkflowScopeRules.InScope(decision, id, pathOf.GetValueOrDefault(id))).ToList())
                .ToList();
            outOfScope = waveAssignments.Sum(w => w.Count) - filtered.Sum(w => w.Count);
            waveAssignments = filtered.Where(w => w.Count > 0).ToList();
        }
        var inScope = waveAssignments.Sum(w => w.Count);

        var plan = new MigrationPlan
        {
            Id = Guid.NewGuid(),
            CorpusId = corpusId,
            SourceVersionId = graph.SourceVersionId,
            Status = "draft",
            StrategyName = strategy.Name,
            StrategyOptionsJson = string.IsNullOrWhiteSpace(strategyOptionsJson) ? "{}" : strategyOptionsJson,
            TotalRoutines = decision is { ScopeKind: not "all" } ? inScope : graph.Nodes.Count,
            TotalWaves = waveAssignments.Count,
            Summary = BuildSummary(waveAssignments.Count, decision is { ScopeKind: not "all" } ? inScope : graph.Nodes.Count, graph.Stats.CyclicSccCount, strategy.Name)
                + (outOfScope > 0 ? $" {outOfScope} code unit{(outOfScope == 1 ? " is" : "s are")} outside the decision's scope ({decision!.Label}) and left out." : ""),
            GeneratedBy = actor?.DisplayName,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _db.MigrationPlans.Add(plan);

        var waves = waveAssignments.Select((routineIds, idx) =>
        {
            var n = routineIds.Count;
            return new MigrationWave
            {
                Id = Guid.NewGuid(),
                MigrationPlanId = plan.Id,
                WaveNumber = idx + 1,
                Name = BuildWaveName(idx + 1, n, idx == 0, idx == waveAssignments.Count - 1),
                PlannedRoutineIdsJson = JsonSerializer.Serialize(routineIds.Select(g => g.ToString())),
                Status = "planned",
                RoutineCount = n,
            };
        }).ToList();
        _db.MigrationWaves.AddRange(waves);

        await _db.SaveChangesAsync(ct);
        await _audit.LogAsync(
            "migration_plan.generated", "corpus", corpusId, actor,
            payload: new
            {
                planId = plan.Id,
                strategyName,
                totalRoutines = plan.TotalRoutines,
                totalWaves = plan.TotalWaves,
                outOfScope,
                scope = decision?.Label,
            },
            ct: ct);
        _log.LogInformation(
            "Generated migration plan {Plan} for corpus {Corpus}: {Routines} routines, {Waves} waves",
            plan.Id, corpusId, plan.TotalRoutines, plan.TotalWaves);
        return plan;
    }

    /// <summary>
    /// Approve a draft plan. Atomically archives any existing approved
    /// plan for the same (corpusId, sourceVersionId) tuple.
    /// </summary>
    public async Task<MigrationPlan> ApproveAsync(
        Guid planId, DevPersonaContext? actor, CancellationToken ct = default, string? overrideReason = null)
    {
        var plan = await _db.MigrationPlans.FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new InvalidOperationException($"Migration plan {planId} not found.");
        if (plan.Status != "draft")
            throw new InvalidOperationException($"Plan {planId} is in status '{plan.Status}'; only drafts can be approved.");
        if (_guard is not null)
        {
            var verdict = await _guard.CheckAsync(plan.CorpusId, new Workflow.GuardRequest(Workflow.WorkflowAction.ApprovePlan, OverrideReason: overrideReason), actor, ct);
            if (verdict.Blocks) throw new Workflow.WorkflowRefusedException(verdict);
        }

        // W3: the workflow before the approval, to narrate the Plan gate being met.
        var before = _narrator is null ? null : await _narrator.CaptureAsync(plan.CorpusId, ct);
        var now = DateTimeOffset.UtcNow;
        // Archive any existing approved plan for the same (corpus, version).
        var prior = await _db.MigrationPlans
            .Where(p => p.CorpusId == plan.CorpusId
                     && p.SourceVersionId == plan.SourceVersionId
                     && p.Status == "approved"
                     && p.Id != planId)
            .ToListAsync(ct);
        foreach (var p in prior)
        {
            p.Status = "archived";
            p.ArchivedAt = now;
        }

        plan.Status = "approved";
        plan.ApprovedAt = now;
        plan.ApprovedBy = actor?.DisplayName;
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(
            "migration_plan.approved", "migration_plan", plan.Id, actor,
            payload: new
            {
                corpusId = plan.CorpusId,
                supersededPlanIds = prior.Select(p => p.Id).ToArray(),
            },
            ct: ct);
        _narrator?.NarrateAfter(plan.CorpusId, before);
        return plan;
    }

    public async Task<MigrationPlan> ArchiveAsync(
        Guid planId, DevPersonaContext? actor, CancellationToken ct = default)
    {
        var plan = await _db.MigrationPlans.FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new InvalidOperationException($"Migration plan {planId} not found.");
        if (plan.Status == "archived")
            return plan;
        plan.Status = "archived";
        plan.ArchivedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        await _audit.LogAsync(
            "migration_plan.archived", "migration_plan", plan.Id, actor,
            payload: new { corpusId = plan.CorpusId },
            ct: ct);
        return plan;
    }

    private static string BuildWaveName(int waveNumber, int routineCount, bool isFirst, bool isLast)
    {
        // Generic naming — strategies that need a fancier label (e.g.
        // "Wave 1 · pilot" for pilot-then-scale) can override later.
        var qualifier = isFirst
            ? "leaf code units (no in-project callees)"
            : isLast
                ? "top-level orchestration"
                : "code units";
        return $"Wave {waveNumber} · {routineCount} {qualifier}";
    }

    private static string BuildSummary(int waveCount, int routineCount, int cycleCount, string strategyName)
    {
        var cycles = cycleCount > 0
            ? $", {cycleCount} cycle{(cycleCount == 1 ? "" : "s")} treated as super-node"
            : "";
        return $"{waveCount} wave{(waveCount == 1 ? "" : "s")}, {routineCount} code unit{(routineCount == 1 ? "" : "s")}{cycles}. Strategy: {strategyName}.";
    }
}
