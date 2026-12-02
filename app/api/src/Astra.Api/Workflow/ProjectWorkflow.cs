using System.Globalization;

namespace Astra.Api.Workflow;

// ─── What the derivation reads (a snapshot of data that already exists) ──────────────────────────────────────────

/// <summary>One code unit of the latest source version that has a spec or generated code, with its latest results.</summary>
/// <param name="SpecState">DRAFT | IN_REVIEW | SIGNED, or null when the unit has no spec.</param>
/// <param name="Compile">Latest COMPILE result of the unit's latest generated package (PASSED, FAILED …), null = not run.</param>
/// <param name="EquivalenceReview">W3: the review recorded for the unit's latest EQUIVALENCE run — <c>accepted</c> (an
/// accepted deviation) or <c>must_fix</c>; null = not reviewed (or the run reviewed is no longer the latest).</param>
/// <param name="EquivalenceApplicable">W5: an equivalence check compares this unit's generated package with its source
/// (<see cref="EquivalenceApplicability"/>), so the Verify gate expects it to have run.</param>
public sealed record WorkflowUnit(
    Guid Id,
    string Name,
    string? SpecState,
    bool HasCode,
    string? Compile = null,
    string? TestPack = null,
    string? Equivalence = null,
    string? EquivalenceReview = null,
    UnitContextUse? SpecContext = null,
    UnitContextUse? BuildContext = null,
    bool EquivalenceApplicable = false);

/// <summary>
/// W4: what project context the unit's latest spec was drafted with / its latest package was generated with — read from
/// <c>specs.context_json</c> / <c>scaffolds.context_json</c>. Null = recorded before W4 (or nothing recorded).
/// </summary>
public sealed record UnitContextUse(bool ModuleDoc, bool Glossary, bool Template = false)
{
    public static UnitContextUse? From(string? contextJson)
    {
        if (string.IsNullOrWhiteSpace(contextJson)) return null;
        var (m, g, t) = Llm.ProjectContextRules.ReadUse(contextJson);
        return new UnitContextUse(m, g, t);
    }
}

/// <summary>
/// W4: how many units of the current scope (wave) were drafted / generated with the module page, glossary terms and a
/// pattern template. Reported on the Specify and Build gates; never gating.
/// </summary>
public sealed record WorkflowContextCoverage(
    int Specs, int SpecsWithModuleDoc, int SpecsWithGlossary,
    int Built, int BuiltWithModuleDoc, int BuiltWithGlossary, int BuiltWithTemplate);

public sealed record WorkflowWave(Guid Id, int Number, string Name, IReadOnlyList<Guid> UnitIds);

/// <param name="Status">draft | approved (archived plans are not loaded).</param>
public sealed record WorkflowPlan(Guid Id, string Status, IReadOnlyList<WorkflowWave> Waves)
{
    public bool Approved => Status == "approved";
}

public sealed record WorkflowAssembly(
    Guid Id,
    Guid? WaveId,
    string State,
    string? Compile,
    string? Tests,
    int TestsTotal,
    int TestsFailed,
    int UnitCount,
    DateTimeOffset CreatedAt,
    string TargetStack = "java-spring",
    WorkflowAssemblyAcceptance? Acceptance = null);

/// <summary>W5: the acceptance run recorded on an assembly — its status and per-requirement counts.</summary>
public sealed record WorkflowAssemblyAcceptance(
    string Status, int Requirements, int Covered, int Passed, int Failed, int NotCompiled, int NotRun, int NotGenerated, int NotCovered,
    string? Summary = null);

/// <summary>
/// W5: equivalence over the units in scope. <see cref="Applicable"/> units have a check that compares their package with
/// the source; <see cref="Measured"/> of them have a run (same, different or "cannot compare"; an errored run measures
/// nothing). The verdict counts include any other unit with a run.
/// </summary>
public sealed record WorkflowEquivalenceSummary(
    int Applicable, int Measured, int NotMeasured, int Same, int Accepted, int MustFix, int Unreviewed, int Skipped, int NotApplicable,
    IReadOnlyList<string> NotMeasuredUnits);

/// <summary>W5: acceptance tests from requirements on the assembly the Verify gate reads.</summary>
/// <param name="State">no_requirements | unsupported_stack | not_measured | running | not_covered | measured.</param>
/// <param name="Gating">Whether the Verify gate waits for it.</param>
public sealed record WorkflowAcceptanceSummary(
    string State, bool Gating, bool Met, int Requirements, int Covered, int Passed, int Failed, int NotCompiled, int NotRun,
    int NotGenerated, int NotCovered, double Percent, Guid? AssemblyId, string Detail);

/// <summary>W5: what the Verify gate of the current scope (wave) has measured.</summary>
public sealed record WorkflowVerification(string Scope, WorkflowEquivalenceSummary Equivalence, WorkflowAcceptanceSummary Acceptance);

/// <summary>
/// W6: the latest stored closing report, as the Close gate reads it. <see cref="Fingerprint"/> is the
/// <see cref="ClosingFingerprint"/> of the data it was generated from: it is current while the project's data still
/// gives the same one, and out of date as soon as anything it reports on changes.
/// </summary>
public sealed record WorkflowClosingReport(
    Guid Id, int Version, string Fingerprint, DateTimeOffset GeneratedAt, string GeneratedBy, bool Complete = false);

/// <summary>W6: the closing report as the workflow shows it — its version and whether it still matches the data.</summary>
public sealed record WorkflowClosingStatus(Guid Id, int Version, DateTimeOffset GeneratedAt, string GeneratedBy, bool Current, bool Complete);

/// <summary>
/// Everything the workflow is derived from, read in one go by <see cref="ProjectWorkflowService"/>. Nothing here is
/// workflow state of its own: the workflow is recomputed from this on every read.
/// </summary>
public sealed record WorkflowSnapshot
{
    public required Guid CorpusId { get; init; }
    public required string CorpusName { get; init; }
    /// <summary>INGESTING | PARSING | PARSED | FAILED …</summary>
    public string CorpusState { get; init; } = "PARSED";
    public bool HasVersion { get; init; }
    public int FileCount { get; init; }
    public int RoutineCount { get; init; }
    public int ExpectedCountKeys { get; init; }
    /// <summary>State of the latest pattern-analysis run, null when none ran.</summary>
    public string? PatternRunState { get; init; }
    public int ClusterCount { get; init; }
    /// <summary>Documentation sections per kind (module, glossary, assessment, functional-requirement …), superseded ones left out.</summary>
    public IReadOnlyDictionary<string, int> DocCounts { get; init; } = new Dictionary<string, int>();
    /// <summary>The project's recorded target stack; null = each language's default.</summary>
    public string? TargetStack { get; init; }
    /// <summary>The default target for the project's main language, used to phrase the decision.</summary>
    public string? DefaultTarget { get; init; }
    /// <summary>The approved plan, else the latest draft; null when there is none.</summary>
    public WorkflowPlan? Plan { get; init; }
    public IReadOnlyList<WorkflowUnit> Units { get; init; } = Array.Empty<WorkflowUnit>();
    public IReadOnlyList<WorkflowAssembly> Assemblies { get; init; } = Array.Empty<WorkflowAssembly>();
    /// <summary>W5: functional requirements and process flows in the project's requirements pack (rejected and superseded ones left out).</summary>
    public int RequirementCount { get; init; }
    /// <summary>Pass threshold for a wave's build and its assembled tests, from the project settings (default 90).</summary>
    public int ThresholdPercent { get; init; } = WorkflowSettings.DefaultPassThresholdPercent;
    /// <summary><c>Workflow:Enforce</c>, the global kill switch: false = nothing is enforced anywhere.</summary>
    public bool EnforceGlobal { get; init; }
    /// <summary>The project's <c>workflow.enforce</c> setting: false (every project older than W2) = log-only.</summary>
    public bool EnforceProject { get; init; }
    /// <summary>Whether a refusal actually stops a step on this project: both switches on.</summary>
    public bool Enforce => EnforceGlobal && EnforceProject;
    /// <summary>The Admin's active phase-2 decision, null when none is recorded.</summary>
    public WorkflowDecision? Decision { get; init; }
    /// <summary>Code units deferred out of the Specify gate (unit id → reason).</summary>
    public IReadOnlyDictionary<Guid, string> Deferred { get; init; } = new Dictionary<Guid, string>();
    /// <summary>How many times an Admin overrode the workflow on this project (<c>workflow.override</c> audit rows).</summary>
    public int OverrideCount { get; init; }
    /// <summary>Pattern templates (archetype proposals) for the multi-member pattern clusters; null = not read.</summary>
    public WorkflowTemplates? Templates { get; init; }
    /// <summary>
    /// W3: code units of the plan's waves that fall outside the decision's scope (modules / units). The waves the
    /// workflow, the guard and wave runs use leave them out; they are reported, never silently dropped.
    /// </summary>
    public IReadOnlySet<Guid> OutOfScope { get; init; } = new HashSet<Guid>();
    /// <summary>W3: the Admin's standing overrides that are active now (not revoked, not expired) — read with the clock by the loader.</summary>
    public IReadOnlyList<WorkflowGrant> Grants { get; init; } = Array.Empty<WorkflowGrant>();
    /// <summary>W6: the latest closing report stored for the project, null when none was generated.</summary>
    public WorkflowClosingReport? ClosingReport { get; init; }
    /// <summary>
    /// W6: the ids, states and times of the rows behind the snapshot (specs, packages, gate runs, assemblies, reviews,
    /// deferrals, grants, documentation, decisions, plan, expected counts), so a new run with the same outcome still
    /// counts as a change for <see cref="ClosingFingerprint"/>.
    /// </summary>
    public string DataRevision { get; init; } = "";

    public int Docs(string kind) => DocCounts.TryGetValue(kind, out var n) ? n : 0;
    public bool IsDeferred(Guid unit) => Deferred.ContainsKey(unit);
}

/// <summary>The recorded phase-2 decision, as the workflow shows it.</summary>
/// <param name="Mode">canonical | faithful.</param>
/// <param name="ScopeKind">all | modules | units.</param>
/// <param name="Scope">Path prefixes (modules) or unit ids (units); empty for all.</param>
public sealed record WorkflowDecision(
    Guid Id,
    int Version,
    string TargetStack,
    string Mode,
    string ScopeKind,
    IReadOnlyList<string> Scope,
    bool UseTemplates,
    string Rationale,
    string DecidedBy,
    DateTimeOffset DecidedAt)
{
    /// <summary>"java-spring · canonical · modules application/, model/ · pattern templates".</summary>
    public string Label =>
        $"{TargetStack} · {(Mode == "faithful" ? "faithful 1:1" : "canonical")} · "
        + (ScopeKind switch
        {
            "modules" => $"module{(Scope.Count == 1 ? "" : "s")} {string.Join(", ", Scope.Take(5))}{(Scope.Count > 5 ? $" (+{Scope.Count - 5})" : "")}",
            "units" => $"{Scope.Count} code unit{(Scope.Count == 1 ? "" : "s")}",
            _ => "the whole project",
        })
        + (UseTemplates ? " · pattern templates" : " · no pattern templates");
}

/// <summary>
/// An active standing override (W3): while it lasts, the guard lets an out-of-order step of <see cref="Action"/> (or of
/// every action, <c>all</c>) through and audits each use citing the grant.
/// </summary>
public sealed record WorkflowGrant(Guid Id, string Action, string Reason, string GrantedBy, DateTimeOffset GrantedAt, DateTimeOffset ExpiresAt);

/// <summary>
/// The pattern templates the Plan gate reads when the decision uses them: the latest successful pattern run's clusters
/// with more than one member, and the archetype proposals made for them (Phase 14 authoring).
/// </summary>
/// <param name="Proposed">Multi-member clusters with at least one proposal, whatever its state.</param>
/// <param name="Approved">Multi-member clusters with a PRODUCTION (approved) proposal.</param>
public sealed record WorkflowTemplates(int MultiMemberPatterns, int Proposed, int Approved);

// ─── What the derivation produces ────────────────────────────────────────────────────────────────────────────────

public static class PhaseState
{
    public const string NotStarted = "not_started";
    public const string InProgress = "in_progress";
    public const string Done = "done";
    public const string Blocked = "blocked";
}

/// <summary>One condition of a gate, with the numbers behind it. <see cref="Required"/> false = shown, not gating.</summary>
public sealed record GateCheck(string Label, bool Met, string Detail, bool Required = true);

public sealed record WorkflowGate(string Text, bool Met, IReadOnlyList<GateCheck> Checks);

/// <summary>
/// The single next thing to do: a sentence a person could type into the thread, and the copilot tool (with its
/// input) or the REST route it maps to.
/// </summary>
public sealed record WorkflowNextAction(
    int Phase,
    string Sentence,
    string? Tool,
    object? ToolInput,
    string? Route,
    string Why);

public sealed record WorkflowPhase(
    int Number,
    string Key,
    string Title,
    string Owner,
    string State,
    WorkflowGate Gate,
    bool HasData,
    WorkflowNextAction? NextAction);

/// <summary>A plan wave and how far it has got (approved plans only).</summary>
/// <param name="Units">In-scope code units of the wave (W3: units outside the decision's scope are counted in <paramref name="OutOfScope"/>).</param>
/// <param name="Unlocked">W3: wave 1, and every wave whose previous waves have all passed Verify.</param>
/// <param name="EquivalenceUnreviewed">Units whose latest equivalence run failed and that nobody has reviewed.</param>
public sealed record WorkflowWaveStatus(
    int Number, string Name, int Units, int Specced, int Signed, int Passing, bool Verified,
    bool Unlocked = false, int OutOfScope = 0, int EquivalenceUnreviewed = 0, int EquivalenceMustFix = 0, int EquivalenceAccepted = 0,
    int EquivalenceNotMeasured = 0);

/// <summary>
/// W3: the current wave at a glance — its number of the plan's waves, its equivalence review counts (with the first
/// unreviewed / must-fix names) and what unlocks the next wave.
/// </summary>
/// <param name="Status">open (being worked) | complete (every wave verified).</param>
/// <param name="Unlock">"Wave 3 unlocks when wave 2 passes Verify: …", or null on the last wave.</param>
public sealed record WorkflowWaveProgress(
    int Number,
    int Of,
    string Status,
    int EquivalenceUnreviewed,
    int EquivalenceMustFix,
    int EquivalenceAccepted,
    IReadOnlyList<string> UnreviewedUnits,
    IReadOnlyList<string> MustFixUnits,
    string? Unlock);

/// <param name="Scope">"wave" (the current wave of the approved plan), "outside-plan" (no approved plan: every unit
/// with a spec or code), "complete" (every wave verified) or "none".</param>
public sealed record WorkflowScope(string Kind, string Label, int? WaveNumber, Guid? WaveId, int Units);

public sealed record ProjectWorkflow(
    Guid CorpusId,
    string CorpusName,
    int CurrentPhase,
    string CurrentPhaseKey,
    string CurrentPhaseTitle,
    string CurrentState,
    string CurrentGate,
    WorkflowScope Scope,
    bool RunOutsideWorkflow,
    IReadOnlyList<string> OutsideReasons,
    int ThresholdPercent,
    bool Enforce,
    IReadOnlyList<WorkflowPhase> Phases,
    IReadOnlyList<WorkflowWaveStatus> Waves,
    WorkflowNextAction NextAction,
    string Summary,
    WorkflowDecision? Decision = null,
    int OverrideCount = 0,
    int DeferredCount = 0,
    bool EnforceGlobal = false,
    bool EnforceProject = false,
    IReadOnlyList<WorkflowGrant>? ActiveGrants = null,
    int OutOfScopeCount = 0,
    WorkflowWaveProgress? Wave = null,
    WorkflowContextCoverage? ContextCoverage = null,
    WorkflowVerification? Verification = null,
    WorkflowClosingStatus? ClosingReport = null);

/// <summary>Project setting: <c>{"workflow": {"passThresholdPercent": 90, "enforce": true}}</c>.</summary>
public sealed record WorkflowSettings
{
    public const int DefaultPassThresholdPercent = 90;
    public int PassThresholdPercent { get; init; } = DefaultPassThresholdPercent;

    /// <summary>
    /// Whether the workflow guard refuses out-of-order steps on this project (W2). False when absent, so every project
    /// that existed before W2 stays log-only (refusals are recorded, nothing is blocked); a project created from W2 on
    /// is written with <c>true</c> (<see cref="Artefacts.ProjectSettings.ForNewProject"/>). The app setting
    /// <c>Workflow:Enforce</c> is the global kill switch above it: when false, nothing is enforced anywhere.
    /// </summary>
    public bool Enforce { get; init; }
}

/// <summary>
/// The guided project workflow (plan: phases 0–7, waves loop through 4–6), derived purely from a
/// <see cref="WorkflowSnapshot"/>. No I/O, no clock: the same snapshot always gives the same workflow.
///
/// Placement: the current phase is the first phase whose gate is not met — unless work already exists further on
/// (specs, code, an assembly), in which case the project sits in the furthest phase its data supports and is flagged
/// <see cref="ProjectWorkflow.RunOutsideWorkflow"/> with the reasons. The next action is always the one that closes
/// the earliest unmet gate, so a project run out of order is pointed back at what it skipped.
/// </summary>
public static class ProjectWorkflowDeriver
{
    public static readonly (string Key, string Title, string Owner)[] PhaseDefs =
    {
        ("intake", "Intake", "automatic"),
        ("understand", "Understand", "Admin"),
        ("assess", "Assess & decide", "Admin"),
        ("plan", "Plan", "Admin / Engineer"),
        ("specify", "Specify", "Engineer → SME"),
        ("build", "Build", "Engineer"),
        ("verify", "Verify", "Engineer → SME"),
        ("close", "Close", "Admin"),
    };

    public const int Intake = 0, Understand = 1, Assess = 2, Plan = 3, Specify = 4, Build = 5, Verify = 6, Close = 7;

    /// <summary>The Specify gate's deciding check (the guard quotes it in its refusals).</summary>
    public const string SignedCheckLabel = "Every spec signed or deferred";

    public static ProjectWorkflow Derive(WorkflowSnapshot s)
    {
        var threshold = Math.Clamp(s.ThresholdPercent, 1, 100);
        var unitsById = s.Units.GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First());
        // W3: the waves without the code units outside the decision's scope.
        var effective = EffectivePlan(s);
        var approved = effective is { Approved: true } ? effective : null;

        // ── which units phases 4–6 look at ──────────────────────────────
        var waveStatuses = new List<WorkflowWaveStatus>();
        WorkflowScope scope;
        IReadOnlyList<Guid> scopeUnits;
        WorkflowWave? currentWave = null;
        if (approved is not null && approved.Waves.Count > 0)
        {
            foreach (var w in approved.Waves.OrderBy(x => x.Number))
            {
                var verified = WaveVerified(s, w, unitsById, threshold);
                // A wave is unlocked when every wave before it has passed Verify (the first unverified wave is the last unlocked one).
                var unlocked = currentWave is null;
                waveStatuses.Add(WaveStatus(s, w, unitsById, verified, unlocked));
                if (!verified && currentWave is null) currentWave = w;
            }
            if (currentWave is not null)
            {
                scope = new WorkflowScope("wave", $"wave {currentWave.Number}", currentWave.Number, currentWave.Id, currentWave.UnitIds.Count);
                scopeUnits = currentWave.UnitIds;
            }
            else
            {
                var last = approved.Waves.OrderBy(w => w.Number).Last();
                scope = new WorkflowScope("complete", "every wave", last.Number, last.Id, approved.Waves.Sum(w => w.UnitIds.Count));
                scopeUnits = last.UnitIds;
            }
        }
        else
        {
            var worked = s.Units.Where(u => u.SpecState is not null || u.HasCode).Select(u => u.Id).ToList();
            scope = worked.Count > 0
                ? new WorkflowScope("outside-plan", "the code units worked outside a plan", null, null, worked.Count)
                : new WorkflowScope("none", "no wave yet", null, null, 0);
            scopeUnits = worked;
        }

        var coverage = ContextCoverage(scopeUnits, unitsById);
        var phases = new List<(WorkflowGate Gate, bool HasData, WorkflowNextAction? Action)>
        {
            IntakePhase(s),
            UnderstandPhase(s),
            AssessPhase(s),
            PlanPhase(s),
            WithCheck(SpecifyPhase(s, scope, scopeUnits, unitsById), SpecContextCheck(coverage)),
            WithCheck(BuildPhase(s, scope, scopeUnits, unitsById, threshold), BuildContextCheck(coverage, s.Decision)),
            VerifyPhase(s, scope, scopeUnits, unitsById, threshold),
            ClosePhase(s, scope, approved, waveStatuses),
        };

        var firstUnmet = phases.FindIndex(p => !p.Gate.Met);
        if (firstUnmet < 0) firstUnmet = Close;
        var furthestData = phases.FindLastIndex(p => p.HasData);
        var current = Math.Max(firstUnmet, furthestData);

        // ── run outside the workflow? ───────────────────────────────────
        var reasons = new List<string>();
        var worked2 = s.Units.Where(u => u.SpecState is not null || u.HasCode).ToList();
        if (worked2.Count > 0 && approved is null)
            reasons.Add(s.Plan is null
                ? $"{Count(worked2.Count, "code unit")} {Has(worked2.Count)} a spec or code, but the project has no migration plan."
                : $"{Count(worked2.Count, "code unit")} {Has(worked2.Count)} a spec or code, but the migration plan is still a draft — the work did not follow approved waves.");
        if (approved is not null)
        {
            var inWave = approved.Waves.SelectMany(w => w.UnitIds).ToHashSet();
            var stray = worked2.Count(u => !inWave.Contains(u.Id) && !s.OutOfScope.Contains(u.Id));
            if (stray > 0)
                reasons.Add($"{Count(stray, "code unit")} {Has(stray)} a spec or code but {(stray == 1 ? "is" : "are")} in no wave of the approved plan.");
            var outScope = worked2.Count(u => s.OutOfScope.Contains(u.Id));
            if (outScope > 0)
                reasons.Add($"{Count(outScope, "code unit")} outside the decision's scope {Has(outScope)} a spec or code.");
            if (scope.Kind == "wave" && scope.WaveNumber is { } cw)
            {
                var later = approved.Waves.Where(w => w.Number > cw).SelectMany(w => w.UnitIds)
                    .Count(id => unitsById.TryGetValue(id, out var u) && (u.SpecState is not null || u.HasCode));
                if (later > 0)
                    reasons.Add($"{Count(later, "code unit")} in waves after wave {cw} already {Has(later)} a spec or code, before wave {cw} was verified.");
            }
        }
        if (furthestData > firstUnmet)
            reasons.Add($"Work reached {PhaseDefs[furthestData].Title} before the {PhaseDefs[firstUnmet].Title} gate was met: {LowerFirst(phases[firstUnmet].Gate.Text)}");

        // ── phase states ────────────────────────────────────────────────
        var result = new List<WorkflowPhase>();
        for (var i = 0; i < phases.Count; i++)
        {
            var (gate, hasData, action) = phases[i];
            string state;
            if (gate.Met) state = PhaseState.Done;
            else if (i == current) state = firstUnmet < current ? PhaseState.Blocked : PhaseState.InProgress;
            else if (i < current) state = hasData ? PhaseState.InProgress : PhaseState.NotStarted;
            else state = PhaseState.NotStarted;
            var (key, title, owner) = PhaseDefs[i];
            result.Add(new WorkflowPhase(i, key, title, owner, state, gate, hasData, action));
        }

        var next = phases[firstUnmet].Action
            ?? new WorkflowNextAction(firstUnmet, "What's the status of this programme?", "get_programme_status", new { }, null,
                "Nothing more for the platform to do in this phase yet.");
        var cur = result[current];
        var summary = $"{s.CorpusName} is in {cur.Title} ({cur.State.Replace('_', ' ')})"
            + (scope.Kind == "wave" && current >= Specify && current <= Verify ? $", {scope.Label}" : "")
            + (reasons.Count > 0 ? "; it was run outside the workflow" : "")
            + $". Next: {next.Sentence}";

        return new ProjectWorkflow(
            s.CorpusId, s.CorpusName, current, cur.Key, cur.Title, cur.State, cur.Gate.Text, scope,
            reasons.Count > 0, reasons, threshold, s.Enforce, result, waveStatuses, next, summary,
            s.Decision, s.OverrideCount, s.Deferred.Count, s.EnforceGlobal, s.EnforceProject,
            s.Grants, OutOfScopeCount(s), WaveProgress(currentWave, approved, waveStatuses, unitsById, result), coverage,
            scope.Kind == "none" ? null : new WorkflowVerification(scope.Label, EquivalenceOf(scopeUnits, unitsById),
                AcceptanceOf(s, RelevantAssembly(s, scope), threshold, ScopeWord(scope))),
            s.ClosingReport is { } cr
                ? new WorkflowClosingStatus(cr.Id, cr.Version, cr.GeneratedAt, cr.GeneratedBy, ClosingIsCurrent(s), cr.Complete)
                : null);
    }

    /// <summary>
    /// W6: the checks of a wave's three gates (Specify, Build, Verify) that are still unmet — what stands between the
    /// wave and "verified". Empty for a verified wave.
    /// </summary>
    public static IReadOnlyList<(string Phase, GateCheck Check)> WaveGaps(WorkflowSnapshot s, WorkflowWave w)
    {
        var threshold = Math.Clamp(s.ThresholdPercent, 1, 100);
        var byId = s.Units.GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First());
        var scope = new WorkflowScope("wave", $"wave {w.Number}", w.Number, w.Id, w.UnitIds.Count);
        if (w.UnitIds.Count == 0) return Array.Empty<(string, GateCheck)>();
        return SpecifyPhase(s, scope, w.UnitIds, byId).Item1.Checks.Select(c => ("Specify", c))
            .Concat(BuildPhase(s, scope, w.UnitIds, byId, threshold).Item1.Checks.Select(c => ("Build", c)))
            .Concat(VerifyChecks(s, LatestAssemblyOf(s, w.Id), w.UnitIds, byId, threshold, $"for wave {w.Number}").Select(c => ("Verify", c)))
            .Where(x => x.Item2.Required && !x.Item2.Met)
            .ToList();
    }

    /// <summary>The assembly the Verify gate reads for a wave: the latest one asked for it.</summary>
    public static WorkflowAssembly? LatestAssemblyOf(WorkflowSnapshot s, Guid waveId) =>
        s.Assemblies.Where(a => a.WaveId == waveId).OrderByDescending(a => a.CreatedAt).FirstOrDefault();

    /// <summary>W6: the stored closing report was generated from the data the project has now.</summary>
    public static bool ClosingIsCurrent(WorkflowSnapshot s) =>
        s.ClosingReport is { } r && string.Equals(r.Fingerprint, ClosingFingerprint.Of(s), StringComparison.Ordinal);

    // ── W4: context coverage (reported, never gating) ───────────────────

    /// <summary>The Specify / Build gates' "context used" checks' label prefixes.</summary>
    public const string SpecContextLabel = "Specs drafted with the module docs and glossary";
    public const string BuildContextLabel = "Code generated with the module docs, glossary and pattern templates";

    /// <summary>How many units in scope were drafted / generated with each kind of project context.</summary>
    public static WorkflowContextCoverage ContextCoverage(IReadOnlyList<Guid> units, IReadOnlyDictionary<Guid, WorkflowUnit> byId)
    {
        var list = units.Distinct().Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var specs = list.Where(u => u.SpecState is not null).ToList();
        var built = list.Where(u => u.HasCode).ToList();
        return new WorkflowContextCoverage(
            specs.Count, specs.Count(u => u.SpecContext?.ModuleDoc == true), specs.Count(u => u.SpecContext?.Glossary == true),
            built.Count, built.Count(u => u.BuildContext?.ModuleDoc == true), built.Count(u => u.BuildContext?.Glossary == true),
            built.Count(u => u.BuildContext?.Template == true));
    }

    private static GateCheck SpecContextCheck(WorkflowContextCoverage c) =>
        new(SpecContextLabel, c.Specs > 0 && c.SpecsWithModuleDoc == c.Specs && c.SpecsWithGlossary == c.Specs,
            c.Specs == 0 ? "no specs in scope yet"
            : $"{c.SpecsWithModuleDoc} of {Count(c.Specs, "spec")} drafted with the module page · {c.SpecsWithGlossary} with glossary terms (background only; claims cite the source)",
            Required: false);

    private static GateCheck BuildContextCheck(WorkflowContextCoverage c, WorkflowDecision? decision) =>
        new(BuildContextLabel, c.Built > 0 && c.BuiltWithModuleDoc == c.Built && c.BuiltWithGlossary == c.Built,
            c.Built == 0 ? "no code generated in scope yet"
            : $"{c.BuiltWithModuleDoc} of {Count(c.Built, "package")} generated with the module page · {c.BuiltWithGlossary} with glossary terms · "
              + (decision is { UseTemplates: true }
                  ? $"{c.BuiltWithTemplate} from an approved pattern template"
                  : "pattern templates not used by the decision"),
            Required: false);

    private static (WorkflowGate, bool, WorkflowNextAction?) WithCheck((WorkflowGate Gate, bool HasData, WorkflowNextAction? Action) phase, GateCheck check) =>
        (phase.Gate with { Checks = phase.Gate.Checks.Append(check).ToList() }, phase.HasData, phase.Action);

    /// <summary>
    /// The plan as the workflow uses it (W3): each wave without the code units outside the decision's scope
    /// (<see cref="WorkflowSnapshot.OutOfScope"/>). The guard and wave runs read the same waves.
    /// </summary>
    public static WorkflowPlan? EffectivePlan(WorkflowSnapshot s) =>
        s.Plan is null || s.OutOfScope.Count == 0
            ? s.Plan
            : s.Plan with { Waves = s.Plan.Waves.Select(w => w with { UnitIds = w.UnitIds.Where(id => !s.OutOfScope.Contains(id)).ToList() }).ToList() };

    private static int OutOfScopeCount(WorkflowSnapshot s) =>
        s.Plan is null ? 0 : s.Plan.Waves.SelectMany(w => w.UnitIds).Distinct().Count(s.OutOfScope.Contains);

    private static WorkflowWaveProgress? WaveProgress(WorkflowWave? current, WorkflowPlan? approved,
        IReadOnlyList<WorkflowWaveStatus> waves, IReadOnlyDictionary<Guid, WorkflowUnit> byId, IReadOnlyList<WorkflowPhase> phases)
    {
        if (approved is null || waves.Count == 0) return null;
        if (current is null)
        {
            var last = waves[^1];
            return new(last.Number, waves.Count, "complete", 0, 0, waves.Sum(w => w.EquivalenceAccepted),
                Array.Empty<string>(), Array.Empty<string>(), null);
        }
        var units = current.UnitIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var unreviewed = units.Where(EqUnreviewed).Select(u => u.Name).ToList();
        var mustFix = units.Where(EqMustFix).Select(u => u.Name).ToList();
        var accepted = units.Count(EqAccepted);
        string? unlock = null;
        var nextWave = waves.FirstOrDefault(w => w.Number > current.Number);
        if (nextWave is not null)
        {
            var open = phases.Where(p => p.Number is >= Specify and <= Verify).FirstOrDefault(p => !p.Gate.Met);
            var gap = open?.Gate.Checks.FirstOrDefault(c => c.Required && !c.Met);
            unlock = $"Wave {nextWave.Number} unlocks when wave {current.Number} passes Verify"
                + (open is null ? "." : $": {open.Title} — {LowerFirst(gap?.Label ?? open.Gate.Text)}{(gap is null ? "" : $" ({gap.Detail})")}.");
        }
        return new(current.Number, waves.Count, "open", unreviewed.Count, mustFix.Count, accepted,
            unreviewed.Take(10).ToList(), mustFix.Take(10).ToList(), unlock);
    }

    // ── phases ──────────────────────────────────────────────────────────

    private static (WorkflowGate, bool, WorkflowNextAction?) IntakePhase(WorkflowSnapshot s)
    {
        var parsing = s.CorpusState is "INGESTING" or "PARSING";
        var failed = s.CorpusState == "FAILED";
        var parsed = s.HasVersion && !parsing && !failed && s.RoutineCount > 0;
        var checks = new List<GateCheck>
        {
            new("Source ingested", s.HasVersion,
                s.HasVersion ? $"{Count(s.FileCount, "file")}, {Count(s.RoutineCount, "code unit")}" : "no source version yet"),
            new("Parsing finished", parsed,
                parsing ? $"still {s.CorpusState.ToLowerInvariant()}" : failed ? "the ingest failed" : s.RoutineCount == 0 ? "no code units found" : "parsed; the dependency graph is built from the parsed calls"),
            new("Counts compared with expectations", parsed,
                s.ExpectedCountKeys > 0 ? $"{Count(s.ExpectedCountKeys, "expected count")} set; the inventory shows found beside expected" : "no expected counts set; the inventory shows what was found",
                Required: false),
        };
        WorkflowNextAction? action = parsed ? null
            : !s.HasVersion || failed
                ? new(Intake, "Re-sync this project's source", null, null, $"POST /api/v1/corpora/{s.CorpusId}/reingest/upload",
                    failed ? "The last ingest failed." : "There is no source to work from yet.")
                : new(Intake, "What's the status of this programme?", "get_programme_status", new { }, null, "Parsing is still running.");
        return (new WorkflowGate("Parsing has finished and the counts are shown beside the expectations.", parsed, checks), s.HasVersion, action);
    }

    private static (WorkflowGate, bool, WorkflowNextAction?) UnderstandPhase(WorkflowSnapshot s)
    {
        var patterns = s.PatternRunState == "SUCCEEDED" && s.ClusterCount > 0;
        var modules = s.Docs("module");
        var glossary = s.Docs("glossary");
        var requirements = s.Docs("functional-requirement") + s.Docs("nfr");
        var checks = new List<GateCheck>
        {
            new("Patterns found", patterns,
                s.PatternRunState is null ? "no pattern analysis yet" : patterns ? $"{Count(s.ClusterCount, "pattern cluster")}" : $"pattern analysis {s.PatternRunState.ToLowerInvariant()}, {Count(s.ClusterCount, "cluster")}"),
            new("Module docs", modules > 0, modules > 0 ? $"{Count(modules, "module page")} (draft is fine)" : "none yet"),
            new("Glossary", glossary > 0, glossary > 0 ? $"{Count(glossary, "glossary section")} (draft is fine)" : "none yet"),
            new("Requirements pack", requirements > 0, requirements > 0 ? $"{Count(requirements, "requirement section")}" : "none yet", Required: false),
        };
        var met = patterns && modules > 0 && glossary > 0;
        WorkflowNextAction? action = met ? null
            : !patterns
                ? new(Understand, "Run the pattern analysis", "survey_corpus", new { }, null, "Patterns have not been found yet.")
                : new(Understand, "Generate the module docs and glossary", "generate_docs",
                    new { stages = new[] { "module", "glossary" } }, null,
                    modules == 0 && glossary == 0 ? "There are no module docs or glossary yet." : modules == 0 ? "There are no module docs yet." : "There is no glossary yet.");
        var hasData = s.ClusterCount > 0 || modules > 0 || glossary > 0 || s.Docs("routine-summary") > 0 || s.Docs("overview") > 0;
        return (new WorkflowGate("Patterns are found, and module docs and a glossary exist (draft is fine).", met, checks), hasData, action);
    }

    private static (WorkflowGate, bool, WorkflowNextAction?) AssessPhase(WorkflowSnapshot s)
    {
        var assessed = s.Docs("assessment") > 0;
        var decision = s.Decision;
        var decided = decision is not null;
        var suggested = !string.IsNullOrWhiteSpace(s.TargetStack) ? s.TargetStack : s.DefaultTarget;
        var checks = new List<GateCheck>
        {
            new("Assessment run", assessed, assessed ? "an assessment exists" : "no assessment yet"),
            new("Decision recorded by an Admin", decided,
                decided
                    ? $"{decision!.Label} — {decision.DecidedBy}, {decision.DecidedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}{(decision.Version > 1 ? $" (decision {decision.Version}; earlier ones are kept)" : "")}"
                    : !string.IsNullOrWhiteSpace(s.TargetStack)
                        ? $"not recorded — the project's target is set to {s.TargetStack}, but no Admin has recorded the decision (mode, scope, templates)"
                        : s.DefaultTarget is { } d ? $"not recorded — each code unit falls back to its language's default ({d})" : "not recorded"),
        };
        var met = assessed && decided;
        WorkflowNextAction? action = met ? null
            : !assessed
                ? new(Assess, "Run the assessment", "run_assessment", new { }, null, "There is no assessment yet.")
                : new(Assess, DecisionSentence(suggested), "record_project_decision",
                    new { targetStack = suggested ?? "default" }, null,
                    "No Admin has recorded the decision: target stack, mode, scope and whether pattern templates are used.");
        return (new WorkflowGate("An assessment exists and an Admin has recorded the decision (target stack, mode, scope, pattern templates).", met, checks), assessed || decided, action);
    }

    /// <summary>The decision as a sentence the mock router and a person would type: "Decide: migrate this project to Java Spring".</summary>
    public static string DecisionSentence(string? stack) => $"Decide: migrate this project to {StackPhrase(stack)}";

    private static (WorkflowGate, bool, WorkflowNextAction?) PlanPhase(WorkflowSnapshot s)
    {
        var plan = s.Plan;
        var units = plan?.Waves.Sum(w => w.UnitIds.Count) ?? 0;
        var checks = new List<GateCheck>
        {
            new("Migration plan drafted", plan is not null,
                plan is null ? "no plan yet" : $"{Count(plan.Waves.Count, "wave")}, {Count(units, "code unit")}"),
            new("Plan approved", plan is { Approved: true }, plan is null ? "no plan yet" : plan.Approved ? "approved" : "still a draft"),
        };
        var templates = TemplatesCheck(s);
        checks.Add(templates);
        checks.Add(ScopeCheck(s));
        var approved = plan is { Approved: true };
        var templatesOk = templates.Met || !templates.Required;
        var met = approved && templatesOk;
        WorkflowNextAction? action = met ? null
            : plan is null
                ? new(Plan, "Draft a migration plan", "generate_migration_plan", new { }, null, "There is no migration plan yet.")
            : !approved
                ? new(Plan, "Approve the migration plan", "approve_migration_plan", new { planId = plan.Id },
                    $"POST /api/v1/migration-plans/{plan.Id}/approve",
                    "The plan is drafted but not approved; waves run only from an approved plan.")
                : new(Plan, "Show the pattern clusters", "get_pattern_clusters", new { }, null,
                    $"The decision uses pattern templates: {templates.Detail}.");
        var text = s.Decision is { UseTemplates: true }
            ? "A migration plan (waves, leaves first) is approved, and each pattern with more than one member has an approved template."
            : "A migration plan (waves, leaves first) is approved.";
        return (new WorkflowGate(text, met, checks), plan is not null, action);
    }

    /// <summary>
    /// W3: the decision's scope against the plan, shown not gating — the waves only take in-scope code units, and the
    /// ones left out are counted here rather than dropped without a word.
    /// </summary>
    private static GateCheck ScopeCheck(WorkflowSnapshot s)
    {
        const string label = "Waves limited to the decision's scope";
        if (s.Decision is not { } d || d.ScopeKind == "all")
            return new(label, true, s.Decision is null ? "no decision yet: the whole project" : "the decision covers the whole project", Required: false);
        var planned = s.Plan?.Waves.SelectMany(w => w.UnitIds).Distinct().ToList() ?? new List<Guid>();
        var outside = planned.Count(s.OutOfScope.Contains);
        var scopeText = d.ScopeKind == "modules"
            ? $"module{(d.Scope.Count == 1 ? "" : "s")} {string.Join(", ", d.Scope.Take(5))}"
            : Count(d.Scope.Count, "named code unit");
        return new(label, true,
            planned.Count == 0 ? $"scope: {scopeText}"
            : $"{planned.Count - outside} of {Count(planned.Count, "planned code unit")} in scope ({scopeText}); {Count(outside, "code unit")} outside it {(outside == 1 ? "is" : "are")} left out of the waves",
            Required: false);
    }

    /// <summary>
    /// The template part of the Plan gate. Only gating when the decision uses templates AND template authoring has
    /// started (a proposal exists for some multi-member pattern): templates are authored from the members' specs
    /// (<c>ArchetypeAuthoringService</c>), which Specify drafts after this gate, so before any proposal exists the
    /// check is shown as "not measured" rather than blocking.
    /// </summary>
    private static GateCheck TemplatesCheck(WorkflowSnapshot s)
    {
        const string label = "Pattern templates approved";
        if (s.Decision is not { UseTemplates: true })
            return new(label, true, s.Decision is null ? "decided with the decision" : "not used — the decision says no pattern templates", Required: false);
        var t = s.Templates;
        if (t is null) return new(label, false, "not measured — pattern templates were not read", Required: false);
        if (t.MultiMemberPatterns == 0) return new(label, true, "no pattern has more than one member");
        if (t.Proposed == 0)
            return new(label, false,
                $"not measured — none of the {Count(t.MultiMemberPatterns, "pattern")} with more than one member has a template proposed yet (templates are authored from the members' specs)",
                Required: false);
        return new(label, t.Approved >= t.MultiMemberPatterns,
            $"{t.Approved} of {Count(t.MultiMemberPatterns, "multi-member pattern")} have an approved template · {t.Proposed - t.Approved} proposed, not approved · {t.MultiMemberPatterns - t.Proposed} without a proposal");
    }

    private static (WorkflowGate, bool, WorkflowNextAction?) SpecifyPhase(
        WorkflowSnapshot s, WorkflowScope scope, IReadOnlyList<Guid> units, IReadOnlyDictionary<Guid, WorkflowUnit> byId)
    {
        // A deferred unit (with a reason) counts as resolved: it needs neither a spec nor a signature in this wave.
        var total = units.Count;
        bool Deferred(Guid id) => s.IsDeferred(id) && !(byId.TryGetValue(id, out var u) && u.SpecState == "SIGNED");
        var deferred = units.Count(Deferred);
        var withSpec = units.Count(id => byId.TryGetValue(id, out var u) && u.SpecState is not null);
        var signed = units.Count(id => byId.TryGetValue(id, out var u) && u.SpecState == "SIGNED");
        var inReview = units.Count(id => !Deferred(id) && byId.TryGetValue(id, out var u) && u.SpecState == "IN_REVIEW");
        var draft = units.Count(id => !Deferred(id) && byId.TryGetValue(id, out var u) && u.SpecState == "DRAFT");
        var noSpec = units.Count(id => !Deferred(id) && !(byId.TryGetValue(id, out var u) && u.SpecState is not null));
        var met = total > 0 && signed + deferred == total;
        var checks = new List<GateCheck>
        {
            new($"Every code unit in {scope.Label} has a spec", total > 0 && noSpec == 0,
                total == 0 ? "no code units in scope yet" : $"{withSpec} of {total}" + (deferred > 0 ? $" · {deferred} deferred" : "")),
            new(SignedCheckLabel, met,
                total == 0 ? "no code units in scope yet"
                : $"{signed} of {total} signed · {deferred} deferred · {inReview} in review · {draft} draft · {noSpec} without a spec"),
        };
        WorkflowNextAction? action = met ? null
            : scope.Kind == "wave" && noSpec > 0
                ? new(Specify, $"Run wave {scope.WaveNumber}", "run_wave", new { wave = scope.WaveNumber }, null,
                    $"{noSpec} of {total} code units in wave {scope.WaveNumber} have no spec yet.")
            : inReview + draft > 0
                ? new(Specify, "What's waiting for sign-off?", "get_review_queue", new { }, null,
                    $"{inReview + draft} spec{(inReview + draft == 1 ? "" : "s")} in {scope.Label} {(inReview + draft == 1 ? "is" : "are")} not signed yet.")
            : scope.Kind == "wave"
                ? new(Specify, $"Run wave {scope.WaveNumber}", "run_wave", new { wave = scope.WaveNumber }, null, "Wave specs are not drafted yet.")
                : null;
        var hasData = units.Any(id => byId.TryGetValue(id, out var u) && u.SpecState is not null);
        return (new WorkflowGate($"Every code unit in {scope.Label} is signed, or deferred with a reason.", met, checks), hasData, action);
    }

    private static (WorkflowGate, bool, WorkflowNextAction?) BuildPhase(
        WorkflowSnapshot s, WorkflowScope scope, IReadOnlyList<Guid> allUnits, IReadOnlyDictionary<Guid, WorkflowUnit> byId, int threshold)
    {
        // Units deferred out of Specify (and not built since) are not part of the wave's build.
        var units = allUnits.Where(id => !(s.IsDeferred(id) && !(byId.TryGetValue(id, out var d) && d.HasCode))).ToList();
        var total = units.Count;
        var built = units.Count(id => byId.TryGetValue(id, out var u) && u.HasCode);
        var passing = units.Count(id => byId.TryGetValue(id, out var u) && Passing(u));
        var compileFailed = units.Count(id => byId.TryGetValue(id, out var u) && u.HasCode && u.Compile is "FAILED" or "ERRORED");
        var rate = Percent(passing, total);
        var met = total > 0 && rate >= threshold;
        var checks = new List<GateCheck>
        {
            new("Code generated", total > 0 && built == total, total == 0 ? "no code units in scope yet" : $"{built} of {total}", Required: false),
            new($"Pass rate at least {threshold}%", met,
                total == 0 ? "no code units in scope yet"
                : $"{passing} of {total} pass compile and the test pack ({FormatPercent(rate)}); {compileFailed} do not compile"),
        };
        WorkflowNextAction? action = met ? null
            : scope.Kind == "wave"
                ? new(Build, $"Run wave {scope.WaveNumber}", "run_wave", new { wave = scope.WaveNumber }, null,
                    $"Wave {scope.WaveNumber} passes at {FormatPercent(rate)}; it needs {threshold}%.")
                : new(Build, "Show the flow board", "get_flow_board", new { }, null,
                    $"{passing} of {total} code units pass compile and the test pack ({FormatPercent(rate)}); the threshold is {threshold}%.");
        return (new WorkflowGate($"At least {threshold}% of {scope.Label} passes compile and the test pack.", met, checks), built > 0, action);
    }

    // ── W5: what Verify measures (one rule for the phase gate and for a wave's verification) ──

    public const string AcceptanceLabelPrefix = "Acceptance tests pass for at least";
    public const string EquivalenceMeasuredLabel = "Equivalence measured for every code unit that has a check";
    public const string EquivalenceReviewedLabel = "Equivalence differences reviewed";

    /// <summary>The latest equivalence run compared the unit, or established that it cannot be compared.</summary>
    public static bool EqMeasured(WorkflowUnit u) => u.Equivalence is "PASSED" or "FAILED" or "SKIPPED";

    /// <summary>An applicable unit with code whose latest package has no equivalence run that measured anything.</summary>
    public static bool EqNotMeasured(WorkflowUnit u) => u.HasCode && u.EquivalenceApplicable && !EqMeasured(u);

    public static WorkflowEquivalenceSummary EquivalenceOf(IReadOnlyList<Guid> units, IReadOnlyDictionary<Guid, WorkflowUnit> byId)
    {
        var list = units.Distinct().Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var applicable = list.Where(u => u.HasCode && u.EquivalenceApplicable).ToList();
        var missing = applicable.Where(u => !EqMeasured(u)).Select(u => u.Name).ToList();
        return new WorkflowEquivalenceSummary(
            applicable.Count, applicable.Count - missing.Count, missing.Count,
            list.Count(u => u.Equivalence == "PASSED"), list.Count(EqAccepted), list.Count(EqMustFix), list.Count(EqUnreviewed),
            list.Count(u => u.Equivalence == "SKIPPED"), list.Count(u => u.HasCode && !u.EquivalenceApplicable),
            missing.Take(10).ToList());
    }

    /// <summary>
    /// The acceptance tests as the Verify gate reads them: the share of the requirements the assembly covers whose tests
    /// pass. A requirement no code unit covers is reported and does not block; a project without requirements, or a stack
    /// the tests do not cover yet, is "not measured" and does not block; otherwise a missing run blocks.
    /// </summary>
    public static WorkflowAcceptanceSummary AcceptanceOf(WorkflowSnapshot s, WorkflowAssembly? assembly, int threshold, string scopeWord)
    {
        var a = assembly?.Acceptance;
        WorkflowAcceptanceSummary Of(string state, bool gating, bool met, string detail) =>
            new(state, gating, met, a?.Requirements ?? s.RequirementCount, a?.Covered ?? 0, a?.Passed ?? 0, a?.Failed ?? 0, a?.NotCompiled ?? 0,
                a?.NotRun ?? 0, a?.NotGenerated ?? 0, a?.NotCovered ?? 0, a is { Covered: > 0 } ? Percent(a.Passed, a.Covered) : 0, assembly?.Id, detail);

        if (s.RequirementCount == 0)
            return Of("no_requirements", false, false, "not measured — the project has no requirements pack (functional requirements or process flows)");
        var stack = assembly?.TargetStack ?? s.Decision?.TargetStack ?? s.TargetStack ?? s.DefaultTarget ?? Acceptance.AcceptanceService.Stack;
        if (!Acceptance.AcceptanceService.Supports(stack))
            return Of("unsupported_stack", false, false,
                $"not measured — acceptance tests cover {string.Join(" and ", Acceptance.AcceptanceService.Stacks)} applications so far (this one is {stack})");
        if (assembly is null) return Of("not_measured", true, false, $"no assembly {scopeWord} yet");
        if (a is null) return Of("not_measured", true, false, "not measured — the acceptance tests have not run on this assembly");
        if (a.Status == Acceptance.AcceptanceStatus.Running) return Of("running", true, false, "the acceptance tests are running");
        if (a.Status == Acceptance.AcceptanceStatus.Errored)
            return Of("not_measured", true, false, $"not measured — {LowerFirst(a.Summary ?? "the acceptance tests could not run")}");
        if (a.Status == Acceptance.AcceptanceStatus.NoRequirements)
            return Of("not_measured", true, false, "not measured — they ran before the project had requirements; run them again");
        var notCovered = a.NotCovered > 0 ? $" · {N(a.NotCovered)} not covered (reported, not blocking)" : "";
        if (a.Covered == 0)
            return Of("not_covered", true, true, $"no requirement is covered by these code units{notCovered}");
        var rate = Percent(a.Passed, a.Covered);
        var detail = $"{N(a.Passed)} of {Count(a.Covered, "covered requirement")} pass ({FormatPercent(rate)})"
            + (a.Failed > 0 ? $" · {N(a.Failed)} failed" : "")
            + (a.NotCompiled > 0 ? $" · {N(a.NotCompiled)} did not compile" : "")
            + (a.NotRun > 0 ? $" · {N(a.NotRun)} did not run" : "")
            + (a.NotGenerated > 0 ? $" · {N(a.NotGenerated)} without a test" : "")
            + notCovered;
        return Of("measured", true, rate >= threshold, detail);
    }

    private static string ScopeWord(WorkflowScope scope) => scope.Kind == "wave" ? $"for {scope.Label}" : "for the project";

    /// <summary>
    /// The Verify checks over a set of units and their assembly: it builds, its tests pass together, the acceptance tests
    /// pass, equivalence ran for every unit that has a check, and no difference is unreviewed or "must fix".
    /// </summary>
    private static List<GateCheck> VerifyChecks(WorkflowSnapshot s, WorkflowAssembly? assembly, IReadOnlyList<Guid> units,
        IReadOnlyDictionary<Guid, WorkflowUnit> byId, int threshold, string scopeWord)
    {
        var compiles = assembly?.Compile == "PASSED";
        var testRate = assembly is { TestsTotal: > 0 } a ? Percent(a.TestsTotal - a.TestsFailed, a.TestsTotal) : 0;
        var testsOk = compiles && assembly!.TestsTotal > 0 && testRate >= threshold;
        var acceptance = AcceptanceOf(s, assembly, threshold, scopeWord);
        var eq = EquivalenceOf(units, byId);
        var eqRan = eq.Same + eq.Accepted + eq.MustFix + eq.Unreviewed + eq.Skipped;
        var notRun = units.Count(id => byId.TryGetValue(id, out var u) && u.HasCode && u.Equivalence is null);
        var without = eq.NotApplicable > 0 ? $" · {Count(eq.NotApplicable, "code unit")} {Has(eq.NotApplicable)} no equivalence check for the language and target (not blocking)" : "";
        var measured = eq.Applicable == 0
            ? new GateCheck(EquivalenceMeasuredLabel, false,
                "not measured — no code unit here has an equivalence check for its language and target", Required: false)
            : new GateCheck(EquivalenceMeasuredLabel, eq.NotMeasured == 0,
                eq.NotMeasured == 0
                    ? $"{N(eq.Measured)} of {Count(eq.Applicable, "code unit")} with a check {(eq.Measured == 1 ? "has" : "have")} a run{(eq.Skipped > 0 ? $" ({N(eq.Skipped)} could not be compared; each run says why)" : "")}{without}"
                    : $"not measured — {N(eq.NotMeasured)} of {Count(eq.Applicable, "code unit")} with a check {(eq.NotMeasured == 1 ? "has" : "have")} no equivalence run on {(eq.NotMeasured == 1 ? "its" : "their")} latest code ({string.Join(", ", eq.NotMeasuredUnits.Take(5).Select(n => $"`{n}`"))}{(eq.NotMeasured > 5 ? $" +{eq.NotMeasured - 5}" : "")}){without}");
        return new List<GateCheck>
        {
            new("Assembled application builds", compiles,
                assembly is null ? $"no assembly {scopeWord} yet" : $"{assembly.State.ToLowerInvariant()} — {Count(assembly.UnitCount, "code unit")}, build {(assembly.Compile ?? "not run").ToLowerInvariant()}"),
            new($"Tests pass together at least {threshold}%", testsOk,
                assembly is null ? $"no assembly {scopeWord} yet"
                : assembly.TestsTotal == 0 ? "no tests ran together"
                : $"{N(assembly.TestsTotal - assembly.TestsFailed)} of {N(assembly.TestsTotal)} pass ({FormatPercent(testRate)})"),
            new($"{AcceptanceLabelPrefix} {threshold}% of covered requirements", acceptance.Met, acceptance.Detail, Required: acceptance.Gating),
            measured,
            new(EquivalenceReviewedLabel, eq.Unreviewed == 0 && eq.MustFix == 0,
                eqRan == 0 ? "equivalence has not run (not measured)"
                : $"{eq.Same} same · {eq.Accepted} accepted deviation{(eq.Accepted == 1 ? "" : "s")} · {eq.MustFix} must fix · {eq.Unreviewed} differ (not reviewed) · {eq.Skipped} skipped · {notRun} not run"),
        };
    }

    private static (WorkflowGate, bool, WorkflowNextAction?) VerifyPhase(
        WorkflowSnapshot s, WorkflowScope scope, IReadOnlyList<Guid> units, IReadOnlyDictionary<Guid, WorkflowUnit> byId, int threshold)
    {
        var assembly = RelevantAssembly(s, scope);
        var compiles = assembly?.Compile == "PASSED";
        var testRate = assembly is { TestsTotal: > 0 } a ? Percent(a.TestsTotal - a.TestsFailed, a.TestsTotal) : 0;
        var testsOk = compiles && assembly!.TestsTotal > 0 && testRate >= threshold;
        var scopeWord = ScopeWord(scope);
        var acceptance = AcceptanceOf(s, assembly, threshold, scopeWord);
        var eq = EquivalenceOf(units, byId);
        var inScope = units.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var eqUnreviewed = inScope.Where(EqUnreviewed).ToList();
        var eqMustFix = inScope.Where(EqMustFix).ToList();
        var checks = VerifyChecks(s, assembly, units, byId, threshold, scopeWord);
        var met = checks.All(c => c.Met || !c.Required);
        var waveNo = scope.WaveNumber;
        var forWave = scope.Kind == "wave" ? $" for wave {waveNo}" : "";
        WorkflowNextAction? action = met ? null
            : assembly is null
                ? scope.Kind == "wave"
                    ? new(Verify, $"Assemble wave {waveNo}", "assemble_module", new { wave = waveNo }, null, $"Wave {waveNo} has not been assembled into one application.")
                    : new(Verify, "Assemble every code unit into one application", "assemble_module", new { }, null, "Nothing has been assembled into one application yet.")
            : !testsOk
                ? new(Verify, "How did the assembly go?", "get_assembly", new { }, null,
                    compiles ? $"The assembled tests pass at {FormatPercent(testRate)}; the threshold is {threshold}%." : "The assembled application does not build.")
            : acceptance is { Gating: true, Met: false } && acceptance.State != "running" && (acceptance.State == "not_measured" || acceptance.NotGenerated + acceptance.NotRun > 0)
                ? new(Verify, $"Run the acceptance tests{forWave}", "run_acceptance_tests",
                    scope.Kind == "wave" ? new { wave = waveNo } : new { }, $"POST /api/v1/assemblies/{assembly.Id}/validate/acceptance",
                    $"The acceptance tests from the requirements: {acceptance.Detail}.")
            : acceptance is { Gating: true, Met: false }
                ? new(Verify, "How did the assembly go?", "get_assembly", new { }, null,
                    acceptance.State == "running" ? "The acceptance tests are still running."
                    : $"The acceptance tests pass for {FormatPercent(acceptance.Percent)} of the covered requirements; the threshold is {threshold}%.")
            : eq.NotMeasured > 0
                ? new(Verify, scope.Kind == "wave" ? $"Verify wave {waveNo}" : "Verify the code units", "verify_wave",
                    scope.Kind == "wave" ? new { wave = waveNo } : new { }, null,
                    $"{eq.NotMeasured} code unit{(eq.NotMeasured == 1 ? " has" : "s have")} an equivalence check that has not run on the latest code.")
            : eqUnreviewed.Count > 0
                ? new(Verify, "Show the flow board", "get_flow_board", new { }, null,
                    $"{eqUnreviewed.Count} code unit{(eqUnreviewed.Count == 1 ? "" : "s")} behave differently from the source and the differences are not reviewed "
                    + $"({string.Join(", ", eqUnreviewed.Take(5).Select(u => $"`{u.Name}`"))}{(eqUnreviewed.Count > 5 ? $" +{eqUnreviewed.Count - 5}" : "")}). "
                    + $"An SME or Admin reviews each: \"Accept the equivalence differences for `{eqUnreviewed[0].Name}` because …\", or marks them must fix.")
            : new(Verify, $"Regenerate the code for {eqMustFix[0].Name} with the equivalence errors fixed, then re-run the equivalence gate", "generate_scaffold",
                    new { subroutineId = eqMustFix[0].Name, repairFromLatestFailure = true }, null,
                    $"{eqMustFix.Count} code unit{(eqMustFix.Count == 1 ? " was" : "s were")} reviewed as must fix ({string.Join(", ", eqMustFix.Take(5).Select(u => $"`{u.Name}`"))}).");
        // Equivalence runs per unit beside the build gates, so only an assembly puts a project in Verify.
        var hasData = assembly is not null;
        return (new WorkflowGate(VerifyGateText(scopeWord, threshold), met, checks), hasData, action);
    }

    private static string VerifyGateText(string scopeWord, int threshold) =>
        $"The assembled application {scopeWord} builds and passes at least {threshold}% of its tests; acceptance tests pass for at least {threshold}% of the requirements it covers "
        + "(requirements no code unit covers are reported, not blocking); every code unit that has an equivalence check has been compared with the source, and equivalence differences are reviewed.";

    public const string AllWavesVerifiedLabel = "Every wave verified";
    public const string ClosingReportLabel = "Closing report generated";
    public const string ClosingCurrentLabel = "Closing report matches the project's current data";

    /// <summary>The sentence that generates the closing report (the stepper's button, the chip, the mock router).</summary>
    public const string GenerateClosingSentence = "Generate the closing report";
    public const string ShowClosingSentence = "Show the closing report";

    /// <summary>
    /// W6: Close is met when every wave of the approved plan is verified AND a closing report exists for the data the
    /// project has now. A report generated earlier (or before the waves were verified) goes out of date with the first
    /// change.
    /// </summary>
    private static (WorkflowGate, bool, WorkflowNextAction?) ClosePhase(
        WorkflowSnapshot s, WorkflowScope scope, WorkflowPlan? approved, IReadOnlyList<WorkflowWaveStatus> waves)
    {
        var allVerified = approved is not null && waves.Count > 0 && waves.All(w => w.Verified);
        var report = s.ClosingReport;
        var current = ClosingIsCurrent(s);
        var checks = new List<GateCheck>
        {
            new(AllWavesVerifiedLabel, allVerified,
                approved is null ? "no approved plan" : $"{waves.Count(w => w.Verified)} of {waves.Count} waves verified"),
            new(ClosingReportLabel, report is not null,
                report is null ? "no closing report yet"
                : $"version {report.Version}, {report.GeneratedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC by {report.GeneratedBy}"),
            new(ClosingCurrentLabel, current,
                report is null ? "not measured — there is no report to compare"
                : current ? "nothing it reports on has changed since it was generated"
                : $"out of date: the project's data changed after version {report.Version} was generated"),
        };
        var met = allVerified && current;
        WorkflowNextAction? action = !allVerified ? null
            : met
                ? new(Close, ShowClosingSentence, "get_closing_report", new { }, $"GET /api/v1/corpora/{s.CorpusId}/closing-report",
                    $"The project is closed: every wave is verified and closing report version {report!.Version} is current.")
                : new(Close, GenerateClosingSentence, "generate_closing_report", new { }, $"POST /api/v1/corpora/{s.CorpusId}/closing-report",
                    report is null ? "Every wave is verified; the closing report has not been generated."
                    : $"Closing report version {report.Version} is out of date: the project's data changed after it was generated.");
        return (new WorkflowGate("Every wave is verified and the closing report is generated for the project's current data.", met, checks), met, action);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static bool Passing(WorkflowUnit u) => u.HasCode && u.Compile == "PASSED" && u.TestPack == "PASSED";

    private static WorkflowAssembly? RelevantAssembly(WorkflowSnapshot s, WorkflowScope scope) =>
        scope.Kind is "wave" or "complete"
            ? s.Assemblies.Where(a => a.WaveId == scope.WaveId).OrderByDescending(a => a.CreatedAt).FirstOrDefault()
            : s.Assemblies.OrderByDescending(a => a.CreatedAt).FirstOrDefault();

    private static bool WaveVerified(WorkflowSnapshot s, WorkflowWave w, IReadOnlyDictionary<Guid, WorkflowUnit> byId, int threshold)
    {
        if (w.UnitIds.Count == 0) return true;
        var signed = w.UnitIds.All(id => s.IsDeferred(id) || byId.TryGetValue(id, out var u) && u.SpecState == "SIGNED");
        var building = w.UnitIds.Where(id => !(s.IsDeferred(id) && !(byId.TryGetValue(id, out var d) && d.HasCode))).ToList();
        var passing = building.Count(id => byId.TryGetValue(id, out var u) && Passing(u));
        if (!signed || (building.Count > 0 && Percent(passing, building.Count) < threshold)) return false;
        var a = s.Assemblies.Where(x => x.WaveId == w.Id).OrderByDescending(x => x.CreatedAt).FirstOrDefault();
        // W5: the same checks as the Verify gate (build, tests, acceptance, equivalence measured and reviewed).
        return VerifyChecks(s, a, w.UnitIds, byId, threshold, $"for wave {w.Number}").All(c => c.Met || !c.Required);
    }

    private static WorkflowWaveStatus WaveStatus(WorkflowSnapshot s, WorkflowWave w, IReadOnlyDictionary<Guid, WorkflowUnit> byId, bool verified, bool unlocked)
    {
        int C(Func<WorkflowUnit, bool> f) => w.UnitIds.Count(id => byId.TryGetValue(id, out var u) && f(u));
        var outOfScope = s.Plan?.Waves.FirstOrDefault(x => x.Id == w.Id)?.UnitIds.Count(s.OutOfScope.Contains) ?? 0;
        return new(w.Number, w.Name, w.UnitIds.Count,
            C(u => u.SpecState is not null), C(u => u.SpecState == "SIGNED"), C(Passing), verified,
            unlocked || verified, outOfScope, C(EqUnreviewed), C(EqMustFix), C(EqAccepted), C(EqNotMeasured));
    }

    /// <summary>The latest equivalence run differs and nobody reviewed it.</summary>
    public static bool EqUnreviewed(WorkflowUnit u) => u.Equivalence == "FAILED" && u.EquivalenceReview is null;
    /// <summary>The latest equivalence run differs and an SME or Admin said it must be fixed.</summary>
    public static bool EqMustFix(WorkflowUnit u) => u.Equivalence == "FAILED" && u.EquivalenceReview == "must_fix";
    /// <summary>The latest equivalence run differs and an SME or Admin accepted the deviation.</summary>
    public static bool EqAccepted(WorkflowUnit u) => u.Equivalence == "FAILED" && u.EquivalenceReview == "accepted";

    /// <summary>Whole-number-safe percentage; 0 of 0 is 0.</summary>
    public static double Percent(int part, int whole) => whole <= 0 ? 0 : 100.0 * part / whole;

    private static string FormatPercent(double p) => p.ToString(p % 1 == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + "%";

    private static string Count(int n, string noun) => $"{N(n)} {noun}{(n == 1 ? "" : "s")}";

    private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    private static string Has(int n) => n == 1 ? "has" : "have";

    private static string LowerFirst(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];

    /// <summary>How the mock router and a person would say the stack ("Migrate this project to Java Spring").</summary>
    public static string StackPhrase(string? stack) => stack switch
    {
        "java-spring" => "Java Spring",
        "dotnet10" => ".NET 10",
        "dotnet8" => ".NET 8",
        "react-python" => "React and Python",
        "angular-java" => "Angular and Java",
        "angular-dotnet8" => "Angular and .NET 8",
        null or "" => "the default target stack",
        _ => stack,
    };
}
