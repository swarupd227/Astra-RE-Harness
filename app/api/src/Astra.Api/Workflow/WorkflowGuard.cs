using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Workflow;

/// <summary>The mutating steps the workflow orders.</summary>
public enum WorkflowAction
{
    GeneratePlan,
    ApprovePlan,
    ExtractSpec,
    BulkExtract,
    StartWorkRun,
    GenerateScaffold,
    StartAssembly,
}

/// <param name="UnitIds">Code units (subroutine ids) the step works on; null or empty = not unit-scoped.</param>
/// <param name="Stages">For <see cref="WorkflowAction.StartWorkRun"/>: the run's stages (extract, scaffold, compile …).</param>
public sealed record GuardRequest(
    WorkflowAction Action,
    IReadOnlyList<Guid>? UnitIds = null,
    Guid? WaveId = null,
    IReadOnlyList<string>? Stages = null,
    string? PathPrefix = null);

/// <param name="Enforced">Whether a refusal actually stopped the step. Always false in W1 (log-only).</param>
public sealed record GuardDecision(
    bool Allowed,
    string Action,
    string Code,
    string Reason,
    WorkflowNextAction? NextStep,
    int Phase,
    bool Enforced = false)
{
    public static GuardDecision Allow(WorkflowAction action, int phase, string reason = "in order") =>
        new(true, action.ToString(), "workflow.allowed", reason, null, phase);
}

/// <summary>
/// The workflow guard: answers whether a mutating step is in order for the project, and if not why and what the
/// right next step is ("Wave 2 can't start: 3 code units in wave 1 aren't signed"). <see cref="Decide"/> is pure;
/// <see cref="CheckAsync"/> loads the project's workflow in its own scope, decides, and records a refusal as a
/// structured log line plus an audit event.
///
/// W1 is log-only: callers never block on the answer, whatever <c>Workflow:Enforce</c> says. W2 switches it on.
/// The guard itself never throws into its caller: a failure to decide is logged and answered as allowed.
/// </summary>
public sealed class WorkflowGuard
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ProjectWorkflowService _workflows;
    private readonly ILogger<WorkflowGuard> _logger;

    public WorkflowGuard(IServiceScopeFactory scopes, ProjectWorkflowService workflows, ILogger<WorkflowGuard> logger)
    {
        _scopes = scopes;
        _workflows = workflows;
        _logger = logger;
    }

    /// <summary>
    /// Check one step. <paramref name="corpusId"/> may be null when the step names code units: the project is found
    /// from the first unit. Never throws; never blocks in W1.
    /// </summary>
    public async Task<GuardDecision> CheckAsync(Guid? corpusId, GuardRequest request, DevPersonaContext? actor, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var cid = corpusId ?? await CorpusOfUnitAsync(db, request.UnitIds, ct);
            if (cid is not { } id) return GuardDecision.Allow(request.Action, -1, "no project to check against");
            var snapshot = await _workflows.LoadSnapshotAsync(db, id, ct);
            if (snapshot is null) return GuardDecision.Allow(request.Action, -1, "project not found");
            var workflow = ProjectWorkflowDeriver.Derive(snapshot);
            var decision = Decide(snapshot, workflow, request);

            if (decision.Allowed)
            {
                _logger.LogDebug("Workflow guard allowed {Action} on corpus {CorpusId} (phase {Phase})", request.Action, id, workflow.CurrentPhaseKey);
                return decision;
            }

            _logger.LogWarning(
                "Workflow guard refused {Action} on corpus {CorpusId}: {Code} — {Reason} Next step: {NextStep} (phase {Phase}, enforce={Enforce}, logged only)",
                request.Action, id, decision.Code, decision.Reason, decision.NextStep?.Sentence, workflow.CurrentPhaseKey, snapshot.Enforce);
            try
            {
                // Its own scope and context, so saving the audit row never flushes the caller's pending changes.
                var audit = scope.ServiceProvider.GetRequiredService<IAuditLogger>();
                await audit.LogAsync("workflow.guard_refused", "corpus", id, actor, new
                {
                    action = request.Action.ToString(),
                    code = decision.Code,
                    reason = decision.Reason,
                    nextStep = decision.NextStep?.Sentence,
                    nextTool = decision.NextStep?.Tool,
                    phase = workflow.CurrentPhaseKey,
                    units = request.UnitIds?.Count ?? 0,
                    waveId = request.WaveId,
                    enforced = false,
                }, ct: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Workflow guard could not write the audit row for {Action} on corpus {CorpusId}", request.Action, id);
            }
            return decision;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Workflow guard could not decide {Action}; allowing it", request.Action);
            return GuardDecision.Allow(request.Action, -1, "the guard could not decide");
        }
    }

    private static async Task<Guid?> CorpusOfUnitAsync(AppDbContext db, IReadOnlyList<Guid>? units, CancellationToken ct)
    {
        if (units is not { Count: > 0 }) return null;
        var first = units[0];
        return await (
            from s in db.Subroutines.AsNoTracking()
            join f in db.SourceFiles.AsNoTracking() on s.SourceFileId equals f.Id
            join v in db.SourceVersions.AsNoTracking() on f.SourceVersionId equals v.Id
            where s.Id == first
            select (Guid?)v.CorpusId).FirstOrDefaultAsync(ct);
    }

    // ── the decision (pure) ─────────────────────────────────────────────

    private static readonly HashSet<string> SpecifyStages = new(StringComparer.OrdinalIgnoreCase) { "extract", "signoff" };

    public static GuardDecision Decide(WorkflowSnapshot snapshot, ProjectWorkflow workflow, GuardRequest request)
    {
        var action = request.Action;
        switch (action)
        {
            case WorkflowAction.GeneratePlan:
            case WorkflowAction.ApprovePlan:
                return RequireGates(workflow, action, ProjectWorkflowDeriver.Assess,
                    action == WorkflowAction.GeneratePlan ? "A migration plan comes after the decision" : "The plan can't be approved yet")
                    ?? GuardDecision.Allow(action, workflow.CurrentPhase);

            case WorkflowAction.ExtractSpec:
            case WorkflowAction.BulkExtract:
                return RequireGates(workflow, action, ProjectWorkflowDeriver.Plan, "Specs are drafted from the approved plan's waves")
                    ?? CheckUnits(snapshot, workflow, request, specify: true);

            case WorkflowAction.StartWorkRun:
            {
                var specifying = request.Stages is null || request.Stages.Count == 0 || request.Stages.Any(SpecifyStages.Contains);
                return RequireGates(workflow, action, ProjectWorkflowDeriver.Plan, "Work runs follow the approved plan's waves")
                    ?? CheckUnits(snapshot, workflow, request, specify: specifying);
            }

            case WorkflowAction.GenerateScaffold:
                return RequireGates(workflow, action, ProjectWorkflowDeriver.Plan, "Code is generated wave by wave from the approved plan")
                    ?? CheckUnits(snapshot, workflow, request, specify: false);

            case WorkflowAction.StartAssembly:
                return RequireGates(workflow, action, ProjectWorkflowDeriver.Plan, "Assemblies follow the approved plan's waves")
                    ?? CheckAssembly(snapshot, workflow, request);

            default:
                return GuardDecision.Allow(action, workflow.CurrentPhase);
        }
    }

    /// <summary>Refusal when any gate up to and including <paramref name="through"/> is unmet, else null.</summary>
    private static GuardDecision? RequireGates(ProjectWorkflow wf, WorkflowAction action, int through, string lead)
    {
        var unmet = wf.Phases.Take(through + 1).FirstOrDefault(p => !p.Gate.Met);
        if (unmet is null) return null;
        var failing = unmet.Gate.Checks.Where(c => c.Required && !c.Met).Select(c => $"{c.Label.ToLowerInvariant()}: {c.Detail}");
        return new GuardDecision(false, action.ToString(), $"workflow.{unmet.Key}_gate_unmet",
            $"{lead}: the {unmet.Title} gate is not met ({string.Join("; ", failing)}).",
            unmet.NextAction, unmet.Number);
    }

    private static GuardDecision CheckUnits(WorkflowSnapshot s, ProjectWorkflow wf, GuardRequest request, bool specify)
    {
        var action = request.Action;
        var plan = s.Plan!; // RequireGates(Plan) has passed: the plan is approved.
        var waveOf = new Dictionary<Guid, int>();
        foreach (var w in plan.Waves)
            foreach (var id in w.UnitIds)
                waveOf.TryAdd(id, w.Number);

        var units = request.UnitIds ?? Array.Empty<Guid>();
        if (request.WaveId is { } waveId && plan.Waves.FirstOrDefault(w => w.Id == waveId) is { } asked && units.Count == 0)
            units = asked.UnitIds;
        if (units.Count == 0) return GuardDecision.Allow(action, wf.CurrentPhase, "no code units named");

        var outside = units.Count(id => !waveOf.ContainsKey(id));
        if (outside > 0)
            return new GuardDecision(false, action.ToString(), "workflow.unit_outside_plan",
                $"{Plural(outside, "code unit")} {(outside == 1 ? "is" : "are")} in no wave of the approved plan; work outside the waves needs an override.",
                wf.NextAction, wf.CurrentPhase);

        if (wf.Scope.Kind == "complete") return GuardDecision.Allow(action, wf.CurrentPhase, "every wave is verified");
        var current = wf.Scope.WaveNumber ?? 1;
        var maxWave = units.Max(id => waveOf[id]);
        if (maxWave > current)
        {
            var open = wf.Phases.Where(p => p.Number is >= ProjectWorkflowDeriver.Specify and <= ProjectWorkflowDeriver.Verify)
                .FirstOrDefault(p => !p.Gate.Met);
            var why = open is null ? $"wave {current} is not verified" : WaveGap(open, current);
            return new GuardDecision(false, action.ToString(), "workflow.wave_not_open",
                $"Wave {maxWave} can't start: {why}.", wf.NextAction, wf.CurrentPhase);
        }

        // Building the current wave waits for every unit in it to be signed.
        if (!specify && units.Any(id => waveOf[id] == current))
        {
            var specifyPhase = wf.Phases[ProjectWorkflowDeriver.Specify];
            if (!specifyPhase.Gate.Met)
                return new GuardDecision(false, action.ToString(), "workflow.wave_not_signed",
                    $"Code for wave {current} is generated once the wave is signed: {WaveGap(specifyPhase, current)}.",
                    specifyPhase.NextAction ?? wf.NextAction, ProjectWorkflowDeriver.Specify);
        }
        return GuardDecision.Allow(action, wf.CurrentPhase);
    }

    private static GuardDecision CheckAssembly(WorkflowSnapshot s, ProjectWorkflow wf, GuardRequest request)
    {
        var action = request.Action;
        var wave = request.WaveId is { } wid ? s.Plan!.Waves.FirstOrDefault(w => w.Id == wid) : null;
        if (wave is null)
            return new GuardDecision(false, action.ToString(), "workflow.assembly_outside_wave",
                $"Assemblies are made per wave of the approved plan; {(request.PathPrefix is { Length: > 0 } p ? $"a module path (`{p}`)" : request.UnitIds is { Count: > 0 } ? "a list of code units" : "the whole project")} needs an override.",
                wf.NextAction, wf.CurrentPhase);
        if (wf.Scope.Kind == "complete") return GuardDecision.Allow(action, wf.CurrentPhase, "every wave is verified");
        var current = wf.Scope.WaveNumber ?? 1;
        if (wave.Number > current)
            return new GuardDecision(false, action.ToString(), "workflow.wave_not_open",
                $"Wave {wave.Number} can't be assembled: wave {current} is not verified yet.", wf.NextAction, wf.CurrentPhase);
        if (wave.Number == current)
        {
            var build = wf.Phases[ProjectWorkflowDeriver.Build];
            var specify = wf.Phases[ProjectWorkflowDeriver.Specify];
            var gap = !specify.Gate.Met ? specify : !build.Gate.Met ? build : null;
            if (gap is not null)
                return new GuardDecision(false, action.ToString(), "workflow.wave_not_built",
                    $"Wave {current} is assembled once it passes the build gate: {WaveGap(gap, current)}.",
                    gap.NextAction ?? wf.NextAction, gap.Number);
        }
        return GuardDecision.Allow(action, wf.CurrentPhase);
    }

    private static string WaveGap(WorkflowPhase phase, int wave)
    {
        // Specify names its unsigned count ("3 of 4 signed · 1 in review …"), the most telling of its two checks.
        var unmet = phase.Gate.Checks.Where(c => c.Required && !c.Met).ToList();
        var check = unmet.FirstOrDefault(c => c.Label == "Every spec signed") ?? unmet.FirstOrDefault();
        return check is null ? $"wave {wave}'s {phase.Title} gate is not met" : $"wave {wave} — {check.Label.ToLowerInvariant()}: {check.Detail}";
    }

    private static string Plural(int n, string noun) =>
        $"{n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} {noun}{(n == 1 ? "" : "s")}";
}
