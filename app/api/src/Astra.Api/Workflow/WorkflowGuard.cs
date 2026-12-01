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
    GenerateClosingReport,
}

/// <param name="UnitIds">Code units (subroutine ids) the step works on; null or empty = not unit-scoped.</param>
/// <param name="Stages">For <see cref="WorkflowAction.StartWorkRun"/>: the run's stages (extract, scaffold, compile …).</param>
/// <param name="OverrideReason">An Admin's stated reason to run the step out of order (W2); null = no override.</param>
public sealed record GuardRequest(
    WorkflowAction Action,
    IReadOnlyList<Guid>? UnitIds = null,
    Guid? WaveId = null,
    IReadOnlyList<string>? Stages = null,
    string? PathPrefix = null,
    string? OverrideReason = null);

/// <param name="Enforced">Whether enforcement applies to this project (the global switch and the project's setting are
/// both on). A refusal that is not enforced is logged and the step goes ahead.</param>
public sealed record GuardDecision(
    bool Allowed,
    string Action,
    string Code,
    string Reason,
    WorkflowNextAction? NextStep,
    int Phase,
    bool Enforced = false)
{
    /// <summary>An Admin overrode a refusal: the step goes ahead and a <c>workflow.override</c> audit row is written.</summary>
    public bool Overridden { get; init; }
    public string? OverrideReason { get; init; }
    /// <summary>W3: the standing override (grant) that let the step through; null for a per-request Admin override.</summary>
    public Guid? GrantId { get; init; }
    public string? GrantedBy { get; init; }
    /// <summary>The gate a refusal or an override is about (the refusal code before any override handling).</summary>
    public string? GateCode { get; init; }
    /// <summary>409 for an out-of-order step, 403 for an override by someone who is not an Admin.</summary>
    public int StatusCode { get; init; } = StatusCodes.Status409Conflict;

    /// <summary>The step must not run: refused and enforced.</summary>
    public bool Blocks => !Allowed && Enforced;

    public static GuardDecision Allow(WorkflowAction action, int phase, string reason = "in order") =>
        new(true, action.ToString(), "workflow.allowed", reason, null, phase);

    /// <summary>The refusal as one sentence with its next step, the way a tool failure or a 409 states it.</summary>
    public string Message => NextStep is { } n ? $"{Reason} Next step: \"{n.Sentence}\"." : Reason;

    /// <summary>
    /// The HTTP body of a blocked step: <c>{error: "workflow.out_of_order", message, nextStep: {sentence, tool}}</c>
    /// (403 overrides by a non-Admin: <c>error: "workflow.override_admin_only"</c>), plus the gate's code and phase.
    /// </summary>
    public object RefusalBody() => new
    {
        error = StatusCode == StatusCodes.Status403Forbidden ? WorkflowGuard.OverrideAdminOnly : WorkflowGuard.OutOfOrder,
        message = Message,
        nextStep = NextStep is { } n ? new { sentence = n.Sentence, tool = n.Tool, route = n.Route } : null,
        code = GateCode ?? Code,
        phase = Phase,
        action = Action,
    };

    /// <summary>The 409 (or 403) result for a route.</summary>
    public IResult ToHttpResult() => Results.Json(RefusalBody(), statusCode: StatusCode);
}

/// <summary>Thrown by a service whose step the workflow guard blocked; routes answer <see cref="GuardDecision.ToHttpResult"/>.</summary>
public sealed class WorkflowRefusedException(GuardDecision decision) : Exception(decision.Message)
{
    public GuardDecision Decision { get; } = decision;
}

/// <summary>An override on a guarded request body: <c>{"override": {"reason": "…"}}</c>.</summary>
public sealed record WorkflowOverride(string? Reason);

/// <summary>Reading the override from a request: the body's <c>override.reason</c>, else the <c>X-Workflow-Override-Reason</c> header.</summary>
public static class WorkflowOverrides
{
    public const string Header = "X-Workflow-Override-Reason";
    public const int MaxReason = 500;

    public static string? Reason(HttpContext? http, WorkflowOverride? body = null)
    {
        var raw = body?.Reason;
        if (string.IsNullOrWhiteSpace(raw) && http is not null && http.Request.Headers.TryGetValue(Header, out var h))
            raw = h.ToString();
        return Normalise(raw);
    }

    public static string? Normalise(string? raw)
    {
        var r = raw?.Trim();
        if (string.IsNullOrEmpty(r)) return null;
        return r.Length > MaxReason ? r[..MaxReason] : r;
    }
}

/// <summary>
/// The workflow guard: answers whether a mutating step is in order for the project, and if not why and what the
/// right next step is ("Wave 2 can't start: 3 code units in wave 1 aren't signed"). <see cref="Decide"/> is pure;
/// <see cref="CheckAsync"/> loads the project's workflow in its own scope, decides, and records a refusal as a
/// structured log line plus an audit event.
///
/// W2: a refusal blocks the step when <c>Workflow:Enforce</c> (the global kill switch) and the project's
/// <c>workflow.enforce</c> setting are both on — callers answer 409 (<see cref="GuardDecision.ToHttpResult"/>) or a tool
/// failure with the same reason. Otherwise it is logged and audited as in W1 and the step goes ahead. An Admin may
/// override an enforced refusal with a stated reason; the override is audited.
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

    public const string OutOfOrder = "workflow.out_of_order";
    public const string OverrideAdminOnly = "workflow.override_admin_only";
    public const string RefusedEvent = "workflow.guard_refused";
    public const string OverrideEvent = "workflow.override";

    /// <summary>
    /// Check one step. <paramref name="corpusId"/> may be null when the step names code units: the project is found
    /// from the first unit. Never throws. The caller stops the step when the answer <see cref="GuardDecision.Blocks"/>;
    /// a refusal on a project that is not enforced is logged and audited, and the step goes ahead (W1 behaviour).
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
            // Its own scope and context, so saving an audit row never flushes the caller's pending changes.
            return await ApplyAsync(id, snapshot, request, actor, scope.ServiceProvider.GetRequiredService<IAuditLogger>(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Workflow guard could not decide {Action}; allowing it", request.Action);
            return GuardDecision.Allow(request.Action, -1, "the guard could not decide");
        }
    }

    /// <summary>
    /// Decide, apply enforcement and the override (<see cref="Resolve"/>), and record what happened: a refusal as a
    /// warning log line plus a <c>workflow.guard_refused</c> audit row, an Admin override as a <c>workflow.override</c>
    /// audit row with the action, the reason, the actor and the gate it bypassed.
    /// </summary>
    public async Task<GuardDecision> ApplyAsync(Guid corpusId, WorkflowSnapshot snapshot, GuardRequest request, DevPersonaContext? actor,
        IAuditLogger audit, CancellationToken ct)
    {
        var workflow = ProjectWorkflowDeriver.Derive(snapshot);
        var decision = Resolve(Decide(snapshot, workflow, request), snapshot.EnforceGlobal, snapshot.EnforceProject,
            request.OverrideReason, actor?.Persona, snapshot.Grants);

        if (decision.Allowed && !decision.Overridden)
        {
            _logger.LogDebug("Workflow guard allowed {Action} on corpus {CorpusId} (phase {Phase})", request.Action, corpusId, workflow.CurrentPhaseKey);
            return decision;
        }

        if (decision.Overridden)
            _logger.LogWarning(
                "Workflow guard: {Actor} overrode {Gate} for {Action} on corpus {CorpusId} — reason: {Reason} (grant {Grant})",
                actor?.DisplayName, decision.GateCode, request.Action, corpusId, decision.OverrideReason, decision.GrantId);
        else
            _logger.LogWarning(
                "Workflow guard refused {Action} on corpus {CorpusId}: {Code} — {Reason} Next step: {NextStep} (phase {Phase}, {Mode})",
                request.Action, corpusId, decision.Code, decision.Reason, decision.NextStep?.Sentence, workflow.CurrentPhaseKey,
                decision.Enforced ? "enforced" : snapshot.EnforceGlobal ? "logged only: the project is not enforced" : "logged only: Workflow:Enforce is off");
        try
        {
            if (decision.Overridden)
                await audit.LogAsync(OverrideEvent, "corpus", corpusId, actor, new
                {
                    action = request.Action.ToString(),
                    reason = decision.OverrideReason,
                    gate = decision.GateCode,
                    gateReason = decision.Reason,
                    phase = workflow.CurrentPhaseKey,
                    units = request.UnitIds?.Count ?? 0,
                    waveId = request.WaveId,
                    pathPrefix = request.PathPrefix,
                    grantId = decision.GrantId,
                    grantedBy = decision.GrantedBy,
                    viaGrant = decision.GrantId is not null,
                }, ct: ct);
            else
                await audit.LogAsync(RefusedEvent, "corpus", corpusId, actor, new
                {
                    action = request.Action.ToString(),
                    code = decision.Code,
                    gate = decision.GateCode ?? decision.Code,
                    reason = decision.Reason,
                    nextStep = decision.NextStep?.Sentence,
                    nextTool = decision.NextStep?.Tool,
                    phase = workflow.CurrentPhaseKey,
                    units = request.UnitIds?.Count ?? 0,
                    waveId = request.WaveId,
                    enforced = decision.Enforced,
                    overrideReason = request.OverrideReason,
                }, ct: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Workflow guard could not write the audit row for {Action} on corpus {CorpusId}", request.Action, corpusId);
            // An override that cannot be audited does not go ahead.
            if (decision.Overridden)
                return decision with
                {
                    Allowed = false, Overridden = false, Code = "workflow.override_not_audited",
                    Reason = $"The override could not be recorded in the audit trail, so it was not applied. {decision.Reason}",
                };
        }
        return decision;
    }

    /// <summary>
    /// Enforcement and the override, applied to a <see cref="Decide"/> answer (pure). A refusal is enforced only when
    /// the global switch and the project's setting are both on. An enforced refusal with an override reason goes ahead
    /// when the actor is an Admin (<see cref="GuardDecision.Overridden"/>), and is refused with 403 otherwise.
    /// </summary>
    /// <remarks>
    /// W3: an active standing override (<paramref name="grants"/>) that covers the action lets an enforced refusal
    /// through for whoever runs the step (persona rules still apply first, so the Engineer-only build steps stay the
    /// Engineer's), citing the grant; it wins over a per-request override reason.
    /// </remarks>
    public static GuardDecision Resolve(GuardDecision d, bool enforceGlobal, bool enforceProject, string? overrideReason, Persona? persona,
        IReadOnlyList<WorkflowGrant>? grants = null)
    {
        if (d.Allowed) return d;
        var refused = d with { GateCode = d.Code, Enforced = enforceGlobal && enforceProject };
        if (!refused.Enforced) return refused;
        if (grants is { Count: > 0 } && Enum.TryParse<WorkflowAction>(d.Action, out var action)
            && WorkflowGrants.Covering(grants, action) is { } grant)
            return refused with
            {
                Allowed = true, Overridden = true, OverrideReason = grant.Reason, Code = "workflow.overridden",
                GrantId = grant.Id, GrantedBy = grant.GrantedBy,
            };
        var reason = WorkflowOverrides.Normalise(overrideReason);
        if (reason is null) return refused;
        if (persona != Persona.Admin)
            return refused with
            {
                Code = OverrideAdminOnly,
                Reason = $"Only an Admin can override the workflow. {d.Reason}",
                StatusCode = StatusCodes.Status403Forbidden,
            };
        return refused with { Allowed = true, Overridden = true, OverrideReason = reason, Code = "workflow.overridden" };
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
                // Gates on code that already exists (compile, test pack) are not ordered by the workflow.
                if (request.Stages is { Count: > 0 } st && !st.Any(x => SpecifyStages.Contains(x) || string.Equals(x, "scaffold", StringComparison.OrdinalIgnoreCase)))
                    return GuardDecision.Allow(action, workflow.CurrentPhase, "gates on existing code are not ordered by the workflow");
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

            case WorkflowAction.GenerateClosingReport:
                return RequireGates(workflow, action, ProjectWorkflowDeriver.Plan, "The closing report comes at the end of the workflow")
                    ?? CheckClose(workflow, action);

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
        var full = s.Plan!; // RequireGates(Plan) has passed: the plan is approved.
        var plan = ProjectWorkflowDeriver.EffectivePlan(s)!; // the waves without the units outside the decision's scope
        var waveOf = new Dictionary<Guid, int>();
        foreach (var w in plan.Waves)
            foreach (var id in w.UnitIds)
                waveOf.TryAdd(id, w.Number);
        var planned = full.Waves.SelectMany(w => w.UnitIds).ToHashSet();

        var units = request.UnitIds ?? Array.Empty<Guid>();
        if (request.WaveId is { } waveId && plan.Waves.FirstOrDefault(w => w.Id == waveId) is { } asked && units.Count == 0)
            units = asked.UnitIds;
        if (units.Count == 0) return GuardDecision.Allow(action, wf.CurrentPhase, "no code units named");

        var outside = units.Count(id => !planned.Contains(id));
        if (outside > 0)
            return new GuardDecision(false, action.ToString(), "workflow.unit_outside_plan",
                $"{Plural(outside, "code unit")} {(outside == 1 ? "is" : "are")} in no wave of the approved plan; work outside the waves needs an override.",
                wf.NextAction, wf.CurrentPhase);

        // W3: the decision's scope (modules / units) limits what the waves take in.
        var outOfScope = units.Count(id => s.OutOfScope.Contains(id));
        if (outOfScope > 0)
            return new GuardDecision(false, action.ToString(), "workflow.unit_out_of_scope",
                $"{Plural(outOfScope, "code unit")} {(outOfScope == 1 ? "is" : "are")} outside the decision's scope ({s.Decision?.Label ?? "the recorded scope"}); "
                + "record a wider decision, or run it with an override.",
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
        // W3: runs go in wave order — an ad-hoc list reaching back into a wave that has already passed Verify reopens it.
        var minWave = units.Min(id => waveOf[id]);
        if (minWave < current)
        {
            var earlier = units.Count(id => waveOf[id] < current);
            return new GuardDecision(false, action.ToString(), "workflow.outside_current_wave",
                $"{Plural(earlier, "code unit")} {(earlier == 1 ? "is" : "are")} in wave {minWave}, which has passed Verify; the current wave is {current}. "
                + "Work on a verified wave reopens it and needs an override.",
                wf.NextAction, wf.CurrentPhase);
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

    /// <summary>W6: the closing report closes a project whose every wave is verified; earlier it is an interim report.</summary>
    private static GuardDecision CheckClose(ProjectWorkflow wf, WorkflowAction action)
    {
        if (wf.Scope.Kind == "complete") return GuardDecision.Allow(action, wf.CurrentPhase, "every wave is verified");
        var verified = wf.Waves.Count(w => w.Verified);
        var current = wf.Scope.WaveNumber ?? 1;
        var open = wf.Phases.FirstOrDefault(p => p.Number is >= ProjectWorkflowDeriver.Specify and <= ProjectWorkflowDeriver.Verify && !p.Gate.Met);
        var why = open is null ? $"wave {current} is not verified" : WaveGap(open, current);
        return new GuardDecision(false, action.ToString(), "workflow.waves_not_verified",
            $"The closing report comes after every wave is verified: {verified} of {Plural(wf.Waves.Count, "wave")} verified ({why}). "
            + "An override generates an interim report, which does not close the project.",
            wf.NextAction, ProjectWorkflowDeriver.Verify);
    }

    private static string WaveGap(WorkflowPhase phase, int wave)
    {
        // Specify names its unsigned count ("3 of 4 signed · 1 in review …"), the most telling of its two checks.
        var unmet = phase.Gate.Checks.Where(c => c.Required && !c.Met).ToList();
        var check = unmet.FirstOrDefault(c => c.Label == ProjectWorkflowDeriver.SignedCheckLabel) ?? unmet.FirstOrDefault();
        return check is null ? $"wave {wave}'s {phase.Title} gate is not met" : $"wave {wave} — {check.Label.ToLowerInvariant()}: {check.Detail}";
    }

    private static string Plural(int n, string noun) =>
        $"{n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} {noun}{(n == 1 ? "" : "s")}";
}
