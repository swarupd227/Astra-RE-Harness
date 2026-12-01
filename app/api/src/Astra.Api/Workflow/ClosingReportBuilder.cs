using System.Globalization;

namespace Astra.Api.Workflow;

/// <summary>
/// W6: assembles the closing report from stored data. Pure and deterministic — no model, no clock, no I/O: the same
/// input gives the same report. Two rules hold everywhere: every figure comes from the input, and something that was
/// not measured is reported as "not measured" (with how many units that is), never as a pass.
/// </summary>
public static class ClosingReportBuilder
{
    private const int NamesShown = 20;
    private const string NotMeasured = "not measured";

    public static ClosingReport Build(ClosingInput input)
    {
        var s = input.Snapshot;
        var wf = input.Workflow;
        var threshold = Math.Clamp(s.ThresholdPercent, 1, 100);
        var byId = s.Units.GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First());
        var facts = input.Units.GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First());
        var plan = ProjectWorkflowDeriver.EffectivePlan(s) is { Approved: true } p ? p : null;
        var waves = plan?.Waves.OrderBy(w => w.Number).ToList() ?? new List<WorkflowWave>();
        var waveOf = new Dictionary<Guid, int>();
        foreach (var w in waves)
            foreach (var id in w.UnitIds)
                waveOf.TryAdd(id, w.Number);

        // The units the results are about: the approved plan's in-scope waves, else every unit worked outside a plan.
        var scopeUnits = waves.Count > 0
            ? waves.SelectMany(w => w.UnitIds).Distinct().ToList()
            : s.Units.Where(u => u.SpecState is not null || u.HasCode).Select(u => u.Id).ToList();
        // Work on units outside the waves is reported too, never dropped.
        var strays = waves.Count > 0
            ? s.Units.Where(u => (u.SpecState is not null || u.HasCode) && !waveOf.ContainsKey(u.Id)).Select(u => u.Id).ToList()
            : new List<Guid>();

        var verified = wf.Waves.Count(w => w.Verified);
        var complete = plan is not null && wf.Waves.Count > 0 && verified == wf.Waves.Count;

        var waveSections = new List<ClosingWaveSection>();
        foreach (var w in waves)
        {
            var status = wf.Waves.FirstOrDefault(x => x.Number == w.Number);
            var assembly = ProjectWorkflowDeriver.LatestAssemblyOf(s, w.Id);
            waveSections.Add(WaveSection(input, w.Number, w.Name, w.UnitIds, status?.Verified ?? false, assembly, byId, facts, threshold,
                ProjectWorkflowDeriver.WaveGaps(s, w).Select(g => $"{g.Phase} — {g.Check.Label}: {g.Check.Detail}").ToList(),
                $"for wave {w.Number}"));
        }
        if (waves.Count == 0 && scopeUnits.Count > 0)
        {
            var assembly = s.Assemblies.OrderByDescending(a => a.CreatedAt).FirstOrDefault();
            waveSections.Add(WaveSection(input, null, "Code units worked without an approved plan", scopeUnits, false, assembly, byId, facts,
                threshold, new[] { "No approved migration plan: no wave can be verified." }, "for the project"));
        }

        var allWorked = scopeUnits.Concat(strays).Distinct().ToList();
        var totals = Totals(input, plan is null ? "the code units worked without an approved plan"
            : strays.Count > 0 ? $"the plan's waves and {Count(strays.Count, "code unit")} worked outside them" : "the approved plan's waves",
            allWorked, byId, facts, threshold, waves);

        var scope = Scope(input, plan, waveOf);
        var deviations = Deviations(input);
        var notDone = NotDone(input, wf, waveSections, allWorked, byId, facts, scope, waves);
        var verdict = Verdict(wf, plan is not null, complete, verified, deviations);

        return new ClosingReport(
            ClosingReport.SchemaId,
            new ClosingHeader(s.CorpusId, s.CorpusName, input.Version, input.GeneratedAt, input.GeneratedBy, input.Build,
                complete, verdict, verified, wf.Waves.Count, threshold, s.Enforce),
            input.Repository,
            Deliverables(input),
            scope,
            totals,
            waveSections,
            // Close is this report's own gate: it is stated by the workflow, not frozen into the report.
            wf.Phases.Where(x => x.Number < ProjectWorkflowDeriver.Close)
                .Select(x => new ClosingGate(x.Number, x.Title, x.Gate.Met, x.Gate.Text, x.Gate.Checks)).ToList(),
            deviations,
            Cost(input.Cost),
            notDone,
            Units(input, waveOf, byId),
            Sources());
    }

    private static string Verdict(ProjectWorkflow wf, bool planned, bool complete, int verified, ClosingDeviations d)
    {
        var text = complete
            ? $"Complete: every wave of the approved plan is verified ({verified} of {wf.Waves.Count})."
            : !planned
                ? "Interim: there is no approved migration plan, so no wave is verified."
                : $"Interim: {verified} of {Count(wf.Waves.Count, "wave")} verified. What is not done is listed below.";
        var unmet = wf.Phases.Where(p => p.Number < ProjectWorkflowDeriver.Specify && !p.Gate.Met).Select(p => p.Title).ToList();
        if (unmet.Count > 0) text += $" Gate{(unmet.Count == 1 ? "" : "s")} not met before the waves: {string.Join(", ", unmet)}.";
        if (d.Overrides.Count > 0) text += $" The workflow was overridden {d.Overrides.Count} time{(d.Overrides.Count == 1 ? "" : "s")}.";
        if (d.OutsideReasons.Count > 0) text += " The project was run outside the workflow.";
        return text;
    }

    // ── deliverables ────────────────────────────────────────────────────

    private static IReadOnlyList<ClosingRow> Deliverables(ClosingInput input)
    {
        var a = input.Analysis;
        var r = input.Repository;
        var rows = new List<ClosingRow>
        {
            r.CodeUnits > 0
                ? new("Inventory", $"{Count(r.Files, "file")}, {N(r.Lines)} lines, {Count(r.CodeUnits, "code unit")}")
                : new("Inventory", NotMeasured + " — no code units found", false),
            r.CallEdges is { } calls
                ? new("Dependency graph", $"{Count(calls, "call edge")}, {Count(r.SharedStorageEdges ?? 0, "shared-storage edge")}, {Count(r.Cycles ?? 0, "cycle")}, {Count(r.ExternalCallees ?? 0, "external callee")}")
                : new("Dependency graph", NotMeasured, false),
            a.PatternRunState is null
                ? new("Pattern analysis", "not run", false)
                : new("Pattern analysis", $"{a.PatternRunState.ToLowerInvariant()}: {Count(a.Patterns, "pattern")}, {a.MultiMemberPatterns} with more than one member covering {Count(a.UnitsInMultiMemberPatterns, "code unit")}",
                    a.PatternRunState == "SUCCEEDED"),
            a.Assessment is { Length: > 0 } text ? new("Assessment", text) : new("Assessment", "not run", false),
            a.PlanStatus is null
                ? new("Migration plan", "none", false)
                : new("Migration plan", $"{a.PlanStatus}: {Count(a.PlanWaves, "wave")}, {Count(a.PlanUnits, "code unit")}"
                    + (a.PlanStrategy is { } st ? $" ({st})" : "") + (a.PlanApprovedBy is { } by ? $", approved by {by}" : "")),
        };
        foreach (var (kind, label) in DocKinds)
        {
            var d = a.Docs.FirstOrDefault(x => x.Kind == kind);
            rows.Add(d is null || d.Count == 0
                ? new(label, "none generated", false)
                : new(label, $"{N(d.Count)} ({N(d.Signed)} signed, {N(d.Count - d.Signed)} not signed)"));
        }
        return rows;
    }

    private static readonly (string Kind, string Label)[] DocKinds =
    {
        ("overview", "Documentation: overview"),
        ("module", "Documentation: module pages"),
        ("routine-summary", "Documentation: code unit summaries"),
        ("data-dictionary", "Documentation: data dictionary"),
        ("glossary", "Documentation: glossary"),
        ("interface", "Documentation: interfaces"),
        ("business-rule", "Documentation: business rules"),
        ("diagram", "Documentation: diagrams"),
        ("capability-map", "Requirements: capabilities"),
        ("functional-requirement", "Requirements: functional requirements"),
        ("process-flow", "Requirements: process flows"),
        ("nfr", "Requirements: non-functional requirements"),
    };

    // ── scope and decision ──────────────────────────────────────────────

    private static ClosingScopeSection Scope(ClosingInput input, WorkflowPlan? plan, IReadOnlyDictionary<Guid, int> waveOf)
    {
        var s = input.Snapshot;
        var total = input.Repository.CodeUnits;
        var planned = s.Plan?.Waves.SelectMany(w => w.UnitIds).Distinct().ToHashSet() ?? new HashSet<Guid>();
        var outOfScope = planned.Count(s.OutOfScope.Contains);
        var inNoWave = plan is null ? 0 : input.Units.Count(u => !planned.Contains(u.Id));
        var left = new List<string>();
        if (outOfScope > 0)
            left.Add($"{Count(outOfScope, "planned code unit")} outside the decision's scope: {Names(input.Units.Where(u => s.OutOfScope.Contains(u.Id)).Select(u => u.Name))}");
        if (inNoWave > 0)
            left.Add($"{Count(inNoWave, "code unit")} in no wave of the approved plan: {Names(input.Units.Where(u => !planned.Contains(u.Id)).Select(u => u.Name))}");
        return new ClosingScopeSection(
            s.Decision?.Label, s.Decision is { Rationale.Length: > 0 } d ? d.Rationale : null,
            input.Decisions.OrderByDescending(x => x.Version).ToList(),
            total, plan is null ? 0 : waveOf.Count, outOfScope, inNoWave, s.Deferred.Count, left);
    }

    // ── tallies ─────────────────────────────────────────────────────────

    public static ClosingTally Tally(WorkflowSnapshot s, IReadOnlyList<Guid> units, IReadOnlyDictionary<Guid, WorkflowUnit> byId,
        IReadOnlyDictionary<Guid, ClosingUnitFacts> facts, int threshold)
    {
        var ids = units.Distinct().ToList();
        var worked = ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var built = worked.Where(u => u.HasCode).ToList();

        var signed = worked.Count(u => u.SpecState == "SIGNED");
        var drafted = worked.Count(u => u.SpecState is not null);
        var bulk = worked.Count(u => u.SpecState == "SIGNED" && facts.GetValueOrDefault(u.Id)?.SignedInBulk == true);
        var deferred = ids.Count(id => s.IsDeferred(id) && !(byId.TryGetValue(id, out var u) && u.SpecState == "SIGNED"));
        var unsigned = ids.Count - signed - deferred;
        var specs = new ClosingSpecTally(ids.Count, drafted, signed, bulk, deferred, unsigned,
            ids.Count == 0 ? NotMeasured + " — no code units"
            : $"{N(signed)} of {N(ids.Count)} signed{(bulk > 0 ? $" ({N(bulk)} in bulk)" : "")} · {N(drafted)} drafted · {N(deferred)} deferred · {N(unsigned)} neither signed nor deferred");

        // A unit deferred out of Specify and never built is not part of the build (the workflow's rule).
        var buildable = ids.Where(id => !(s.IsDeferred(id) && !(byId.TryGetValue(id, out var u) && u.HasCode))).ToList();
        var passing = buildable.Count(id => byId.TryGetValue(id, out var u) && u.HasCode && u.Compile == "PASSED" && u.TestPack == "PASSED");
        var noneBuilt = built.Count == 0;
        double? percent = noneBuilt || buildable.Count == 0 ? null : ProjectWorkflowDeriver.Percent(passing, buildable.Count);
        var build = new ClosingBuildTally(buildable.Count, passing, percent, percent is { } pc && pc >= threshold,
            percent is { } rate
                ? $"{N(passing)} of {N(buildable.Count)} pass compile and the test pack ({Pct(rate)}; threshold {threshold}%) · {N(buildable.Count - built.Count)} without code"
                : NotMeasured + " — no code generated");

        return new ClosingTally(specs,
            GateTally(built, u => u.Compile),
            GateTally(built, u => u.TestPack),
            GateTally(built, u => facts.GetValueOrDefault(u.Id)?.Quality),
            build,
            Equivalence(built));
    }

    public static ClosingGateTally GateTally(IReadOnlyList<WorkflowUnit> built, Func<WorkflowUnit, string?> status)
    {
        var passed = built.Count(u => status(u) == "PASSED");
        var failed = built.Count(u => status(u) == "FAILED");
        var errored = built.Count(u => status(u) == "ERRORED");
        var notRun = built.Count - passed - failed - errored;
        var text = built.Count == 0 ? NotMeasured + " — no generated code"
            : passed + failed + errored == 0 ? $"{NotMeasured} — no result on any of {Count(built.Count, "package")}"
            : $"{N(passed)} of {N(built.Count)} passed · {N(failed)} failed"
              + (errored > 0 ? $" · {N(errored)} could not run" : "")
              + (notRun > 0 ? $" · {N(notRun)} {NotMeasured}" : "");
        return new ClosingGateTally(built.Count, passed, failed, errored, notRun, text);
    }

    public static ClosingEquivalenceTally Equivalence(IReadOnlyList<WorkflowUnit> built)
    {
        var applicable = built.Where(u => u.EquivalenceApplicable).ToList();
        var same = applicable.Count(u => u.Equivalence == "PASSED");
        // Every failed run is a difference that needs a review, whatever the language (the Verify gate's rule).
        var accepted = built.Count(ProjectWorkflowDeriver.EqAccepted);
        var mustFix = built.Count(ProjectWorkflowDeriver.EqMustFix);
        var unreviewed = built.Count(ProjectWorkflowDeriver.EqUnreviewed);
        var differ = accepted + mustFix + unreviewed;
        var skipped = built.Count(u => u.Equivalence == "SKIPPED");
        var notMeasured = applicable.Count(u => !ProjectWorkflowDeriver.EqMeasured(u));
        var noCheck = built.Count - applicable.Count;
        var tail = noCheck > 0 ? $" · {Count(noCheck, "code unit")} with no check for the language and target ({NotMeasured})" : "";
        var text = built.Count == 0 ? NotMeasured + " — no generated code"
            : applicable.Count == 0 && differ == 0 && skipped == 0 ? $"{NotMeasured} — no code unit here has an equivalence check for its language and target"
            : same + differ + skipped == 0 ? $"{NotMeasured} — no run on any of {Count(applicable.Count, "code unit")} with a check{tail}"
            : $"{N(same)} same · {N(differ)} differ ({N(accepted)} accepted, {N(mustFix)} must fix, {N(unreviewed)} not reviewed) · {N(skipped)} could not be compared · {N(notMeasured)} {NotMeasured} (of {N(applicable.Count)} with a check){tail}";
        return new ClosingEquivalenceTally(applicable.Count, same, differ, accepted, mustFix, unreviewed, skipped, notMeasured, noCheck, text);
    }

    // ── per wave ────────────────────────────────────────────────────────

    private static ClosingWaveSection WaveSection(
        ClosingInput input, int? number, string name, IReadOnlyList<Guid> units, bool verified, WorkflowAssembly? assembly,
        IReadOnlyDictionary<Guid, WorkflowUnit> byId, IReadOnlyDictionary<Guid, ClosingUnitFacts> facts, int threshold,
        IReadOnlyList<string> unmet, string scopeWord)
    {
        var s = input.Snapshot;
        var summary = ProjectWorkflowDeriver.AcceptanceOf(s, assembly, threshold, scopeWord);
        var assemblyFacts = assembly is null ? null : input.Assemblies.FirstOrDefault(a => a.Id == assembly.Id);
        var ran = summary.State is "measured" or "not_covered";
        var acceptance = new ClosingAcceptance(
            summary.State == "measured" || summary.Detail.StartsWith(NotMeasured, StringComparison.Ordinal)
                ? summary.Detail
                : $"{NotMeasured} — {summary.Detail}",
            summary.State == "measured",
            // Results only from a run that measured something; a running or errored one lists nothing as a result.
            ran ? (assemblyFacts?.Requirements ?? Array.Empty<ClosingRequirement>()) : Array.Empty<ClosingRequirement>());
        return new ClosingWaveSection(number, name, units.Distinct().Count(), verified,
            Tally(s, units, byId, facts, threshold), acceptance,
            assemblyFacts is null ? $"{NotMeasured} — no assembly {scopeWord}" : AssemblyResult(assemblyFacts),
            assembly?.Id, unmet);
    }

    public static string AssemblyResult(ClosingAssemblyFacts a)
    {
        var build = a.Compile is null ? $"build {NotMeasured}" : $"build {a.Compile.ToLowerInvariant()}";
        var tests = a.TestsTotal == 0 ? $"tests {NotMeasured} (none ran together)"
            : $"{N(a.TestsTotal - a.TestsFailed)} of {N(a.TestsTotal)} tests pass ({Pct(ProjectWorkflowDeriver.Percent(a.TestsTotal - a.TestsFailed, a.TestsTotal))})";
        return $"{a.State.ToLowerInvariant()}: {Count(a.Units, "code unit")}{(a.Excluded > 0 ? $" ({N(a.Excluded)} left out)" : "")}, {build}, {tests}"
            + (a.Conflicts > 0 ? $", {Count(a.Conflicts, "disagreement")} between units" : "");
    }

    // ── totals ──────────────────────────────────────────────────────────

    private static ClosingTotals Totals(
        ClosingInput input, string scopeLabel, IReadOnlyList<Guid> units, IReadOnlyDictionary<Guid, WorkflowUnit> byId,
        IReadOnlyDictionary<Guid, ClosingUnitFacts> facts, int threshold, IReadOnlyList<WorkflowWave> waves)
    {
        var s = input.Snapshot;
        var worked = units.Where(byId.ContainsKey).Select(id => byId[id]).OrderBy(u => u.Name, StringComparer.Ordinal).ToList();
        ClosingRow Row(WorkflowUnit u, string? detail) => new(u.Name, string.IsNullOrWhiteSpace(detail) ? "no detail recorded" : Clip(detail, 300));

        var compileFailures = worked.Where(u => u.HasCode && u.Compile is "FAILED" or "ERRORED")
            .Select(u => Row(u, facts.GetValueOrDefault(u.Id)?.CompileSummary)).ToList();
        var testFailures = worked.Where(u => u.HasCode && u.TestPack is "FAILED" or "ERRORED")
            .Select(u => Row(u, facts.GetValueOrDefault(u.Id)?.TestPackSummary)).ToList();
        var differences = worked.Where(u => u.Equivalence == "FAILED").Select(u =>
        {
            var review = input.Reviews.Where(r => r.Current && r.Unit == u.Name).OrderByDescending(r => r.At).FirstOrDefault();
            var verdict = u.EquivalenceReview switch
            {
                EquivalenceReviewRules.Accepted => "accepted deviation",
                EquivalenceReviewRules.MustFix => "must fix",
                _ => "not reviewed",
            };
            var who = review is null || u.EquivalenceReview is null ? "" : $" ({review.By}: {review.Reason})";
            return new ClosingRow(u.Name, $"{verdict}{who} — {Clip(facts.GetValueOrDefault(u.Id)?.EquivalenceSummary ?? "no detail recorded", 300)}");
        }).ToList();
        var skipped = worked.Where(u => u.Equivalence == "SKIPPED")
            .GroupBy(u => Clip(facts.GetValueOrDefault(u.Id)?.EquivalenceSummary is { Length: > 0 } r ? r : "no reason recorded", 200), StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ClosingRow($"{Count(g.Count(), "code unit")}: {Names(g.Select(u => u.Name))}", g.Key))
            .ToList();

        // Acceptance over the latest assembly of each wave (or the latest one without a plan).
        var latest = waves.Count > 0
            ? waves.Select(w => ProjectWorkflowDeriver.LatestAssemblyOf(s, w.Id)).Where(a => a is not null).Select(a => a!.Id).ToHashSet()
            : s.Assemblies.OrderByDescending(a => a.CreatedAt).Take(1).Select(a => a.Id).ToHashSet();
        var waveNo = waves.ToDictionary(w => w.Id, w => w.Number);
        var assemblies = input.Assemblies.OrderByDescending(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new ClosingAssemblyRow(a.Id, a.Name, a.WaveId is { } id && waveNo.TryGetValue(id, out var n) ? n : null, a.State,
                a.Units, a.Excluded, AssemblyResult(a), a.CreatedAt, latest.Contains(a.Id)))
            .ToList();

        return new ClosingTotals(scopeLabel, Tally(s, units, byId, facts, threshold), AcceptanceTotal(input, latest), assemblies,
            compileFailures, testFailures, differences, skipped);
    }

    /// <summary>
    /// Each requirement's outcome over the latest assemblies: passed in at least one, else tested and not passed, else
    /// not covered by any of them; requirements no run reached are not measured.
    /// </summary>
    private static ClosingRow AcceptanceTotal(ClosingInput input, IReadOnlySet<Guid> latest)
    {
        const string item = "Acceptance tests from requirements";
        var required = input.Snapshot.RequirementCount;
        if (required == 0) return new(item, $"{NotMeasured} — the project has no requirements pack", false);
        var results = input.Assemblies.Where(a => latest.Contains(a.Id)).SelectMany(a => a.Requirements).ToList();
        if (results.Count == 0) return new(item, $"{NotMeasured} — no acceptance run on the latest assembl{(latest.Count == 1 ? "y" : "ies")} ({Count(required, "requirement")} in the pack)", false);
        var byRef = RequirementOutcomes(results);
        var passed = byRef.Count(x => x.Value == Acceptance.RequirementStatus.Passed);
        var notCovered = byRef.Count(x => x.Value == Acceptance.RequirementStatus.NotCovered);
        var notPassed = byRef.Count - passed - notCovered;
        var unreached = Math.Max(0, required - byRef.Count);
        return new(item,
            $"{N(passed)} passed · {N(notPassed)} covered and not passed · {N(notCovered)} not covered by any code unit"
            + (unreached > 0 ? $" · {N(unreached)} {NotMeasured}" : "") + $" (of {Count(required, "requirement")})",
            passed + notPassed > 0);
    }

    private static Dictionary<string, string> RequirementOutcomes(IEnumerable<ClosingRequirement> results) =>
        results.GroupBy(r => r.Ref, StringComparer.Ordinal).ToDictionary(g => g.Key, g =>
            g.Any(r => r.Status == Acceptance.RequirementStatus.Passed) ? Acceptance.RequirementStatus.Passed
            : g.Select(r => r.Status).FirstOrDefault(x => x != Acceptance.RequirementStatus.NotCovered) ?? Acceptance.RequirementStatus.NotCovered,
            StringComparer.Ordinal);

    // ── overrides and deviations ────────────────────────────────────────

    private static ClosingDeviations Deviations(ClosingInput input) => new(
        input.Workflow.OutsideReasons,
        input.Overrides.OrderBy(o => o.At).ToList(),
        input.Grants.OrderBy(g => g.GrantedAt).ToList(),
        input.LoggedRefusals.GroupBy(r => (r.Action, r.Gate))
            .Select(g => new ClosingRefusalGroup(g.Key.Action, g.Key.Gate, g.Count(), g.Max(x => x.At)))
            .OrderByDescending(g => g.Count).ThenBy(g => g.Action, StringComparer.Ordinal).ThenBy(g => g.Gate, StringComparer.Ordinal).ToList(),
        input.Reviews.OrderBy(r => r.At).ThenBy(r => r.Unit, StringComparer.Ordinal).ToList(),
        input.Deferrals.OrderBy(d => d.At).ThenBy(d => d.Unit, StringComparer.Ordinal).ToList(),
        input.AcceptedRisks.OrderBy(r => r.At).ThenBy(r => r.Unit, StringComparer.Ordinal).ToList(),
        input.Units.Count(u => u.SignedInBulk && input.Snapshot.Units.Any(w => w.Id == u.Id && w.SpecState == "SIGNED")));

    // ── cost ────────────────────────────────────────────────────────────

    public const string NotAttributable =
        "The project's total cost cannot be stated: the model ledger has no project column. ";

    private static ClosingCost Cost(ClosingCostFacts c)
    {
        var lines = c.Linked.OrderByDescending(l => l.CostUsd).ThenBy(l => l.Category, StringComparer.Ordinal).ToList();
        var calls = lines.Sum(l => l.Calls);
        var usd = lines.Sum(l => l.CostUsd);
        var statement = NotAttributable
            + (calls == 0
                ? "No stored record of this project points at a model call, so its cost is not measured."
                : $"{Count(calls, "call")} that this project's records point at cost {Usd(usd)}; that is a lower bound.")
            + " Not included: calls no record points at (conversation turns, failed or retried calls, quality reviews, equivalence seed data and other calls made without storing a reference)."
            + (c.MockCalls > 0 ? $" {Count(c.MockCalls, "linked call")} came from the offline mock provider, which costs nothing." : "");
        var other = new List<ClosingRow>
        {
            c.WorkRuns == 0
                ? new("Work runs' own meter", $"{NotMeasured} — no work run", false)
                : new("Work runs' own meter", $"{Count(c.WorkRuns, "run")}, {Count(c.WorkRunCalls, "call")}, {Usd(c.WorkRunCostUsd)} (overlaps the lines above; do not add)"),
            c.AcceptanceRuns == 0
                ? new("Acceptance tests", $"{NotMeasured} — no acceptance run", false)
                : new("Acceptance tests", $"latest run of {Count(c.AcceptanceRuns, "assembly", "assemblies")}: {Count(c.AcceptanceCalls, "call")}, {Usd(c.AcceptanceCostUsd)} (not in the lines above; earlier runs are not kept)"),
            new("Whole model ledger in the project's lifetime",
                $"{Count(c.LedgerCalls, "call")}, {Usd(c.LedgerCostUsd)} between {Day(c.WindowFrom)} and {Day(c.WindowTo)} — every project on the platform, not this one"),
        };
        return new ClosingCost(false, statement, lines, calls, usd, other);
    }

    // ── what is not done ────────────────────────────────────────────────

    private static IReadOnlyList<ClosingOpenItem> NotDone(
        ClosingInput input, ProjectWorkflow wf, IReadOnlyList<ClosingWaveSection> waveSections, IReadOnlyList<Guid> units,
        IReadOnlyDictionary<Guid, WorkflowUnit> byId, IReadOnlyDictionary<Guid, ClosingUnitFacts> facts, ClosingScopeSection scope,
        IReadOnlyList<WorkflowWave> waves)
    {
        var s = input.Snapshot;
        var items = new List<ClosingOpenItem>();
        foreach (var p in wf.Phases.Where(p => p.Number < ProjectWorkflowDeriver.Specify && !p.Gate.Met))
            items.Add(new("Gate", $"{p.Title} is not met: {string.Join("; ", p.Gate.Checks.Where(c => c.Required && !c.Met).Select(c => $"{c.Label}: {c.Detail}"))}"));
        foreach (var w in waveSections.Where(w => !w.Verified))
            items.Add(new("Wave", w.Number is { } n
                ? $"Wave {n} is not verified: {string.Join("; ", w.Unmet)}"
                : string.Join("; ", w.Unmet)));

        var list = units.Distinct().Select(id => (Id: id, Unit: byId.GetValueOrDefault(id), Name: byId.GetValueOrDefault(id)?.Name ?? facts.GetValueOrDefault(id)?.Name ?? id.ToString()))
            .OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
        void Units(string area, string what, Func<(Guid Id, WorkflowUnit? Unit, string Name), bool> where)
        {
            var hit = list.Where(where).Select(x => x.Name).ToList();
            if (hit.Count > 0) items.Add(new(area, $"{Count(hit.Count, "code unit")} {what}: {Names(hit)}"));
        }
        bool Deferred(Guid id, WorkflowUnit? u) => s.IsDeferred(id) && u?.SpecState != "SIGNED";
        Units("Specs", "without a spec", x => x.Unit?.SpecState is null && !s.IsDeferred(x.Id));
        Units("Specs", "with a spec that is not signed", x => x.Unit?.SpecState is not null and not "SIGNED" && !Deferred(x.Id, x.Unit));
        Units("Code", "with a spec and no generated code", x => x.Unit?.HasCode != true && !s.IsDeferred(x.Id) && x.Unit?.SpecState is not null);
        Units("Compile", "whose code does not compile", x => x.Unit is { HasCode: true, Compile: "FAILED" or "ERRORED" });
        Units("Compile", "whose code was never compiled (not measured)", x => x.Unit is { HasCode: true } u && u.Compile is not ("PASSED" or "FAILED" or "ERRORED"));
        Units("Test pack", "whose test pack fails", x => x.Unit is { HasCode: true, TestPack: "FAILED" or "ERRORED" });
        Units("Test pack", "whose test pack never ran (not measured)", x => x.Unit is { HasCode: true } u && u.TestPack is not ("PASSED" or "FAILED" or "ERRORED"));
        Units("Equivalence", "with a check that has not run (not measured)", x => x.Unit is { } u && ProjectWorkflowDeriver.EqNotMeasured(u));
        Units("Equivalence", "that could not be compared with the source", x => x.Unit is { Equivalence: "SKIPPED" });
        Units("Equivalence", "with no equivalence check for the language and target (not measured)", x => x.Unit is { HasCode: true, EquivalenceApplicable: false });
        Units("Equivalence", "with differences nobody has reviewed", x => x.Unit is { } u && ProjectWorkflowDeriver.EqUnreviewed(u));
        Units("Equivalence", "with differences reviewed as must fix", x => x.Unit is { } u && ProjectWorkflowDeriver.EqMustFix(u));
        Units("Deferred", "deferred out of the waves, with a reason", x => Deferred(x.Id, x.Unit));
        foreach (var left in scope.Left) items.Add(new("Scope", left));

        if (s.RequirementCount == 0)
            items.Add(new("Requirements", "No requirements pack: no acceptance test could be written (not measured)."));
        else
        {
            var latest = waves.Count > 0
                ? waves.Select(w => ProjectWorkflowDeriver.LatestAssemblyOf(s, w.Id)?.Id).Where(x => x is not null).Select(x => x!.Value).ToHashSet()
                : s.Assemblies.OrderByDescending(a => a.CreatedAt).Take(1).Select(a => a.Id).ToHashSet();
            var results = input.Assemblies.Where(a => latest.Contains(a.Id)).SelectMany(a => a.Requirements).ToList();
            if (results.Count == 0)
                items.Add(new("Requirements", $"The acceptance tests have not run: {Count(s.RequirementCount, "requirement")} not measured."));
            else
            {
                var outcomes = RequirementOutcomes(results);
                var failing = outcomes.Where(x => x.Value is not (Acceptance.RequirementStatus.Passed or Acceptance.RequirementStatus.NotCovered))
                    .Select(x => $"{x.Key} ({x.Value.Replace('_', ' ')})").OrderBy(x => x, StringComparer.Ordinal).ToList();
                var uncovered = outcomes.Where(x => x.Value == Acceptance.RequirementStatus.NotCovered).Select(x => x.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();
                if (failing.Count > 0) items.Add(new("Requirements", $"{Count(failing.Count, "requirement")} covered and not passed: {Names(failing)}"));
                if (uncovered.Count > 0) items.Add(new("Requirements", $"{Count(uncovered.Count, "requirement")} no code unit covers (not tested): {Names(uncovered)}"));
            }
        }
        var nfr = input.Analysis.Docs.FirstOrDefault(d => d.Kind == "nfr")?.Count ?? 0;
        if (nfr > 0) items.Add(new("Requirements", $"{Count(nfr, "non-functional requirement section")} not tested: acceptance tests cover functional requirements and process flows only."));
        var bulk = input.Units.Count(u => u.SignedInBulk && byId.GetValueOrDefault(u.Id)?.SpecState == "SIGNED");
        if (bulk > 0) items.Add(new("Review", $"{Count(bulk, "spec")} signed in a bulk sign-off: claims accepted as drafted, not reviewed one by one."));
        return items;
    }

    // ── the unit table and the sources ──────────────────────────────────

    private static IReadOnlyList<ClosingUnitRow> Units(ClosingInput input, IReadOnlyDictionary<Guid, int> waveOf, IReadOnlyDictionary<Guid, WorkflowUnit> byId) =>
        input.Units.OrderBy(u => waveOf.TryGetValue(u.Id, out var w) ? w : int.MaxValue).ThenBy(u => u.Name, StringComparer.Ordinal).ThenBy(u => u.Path, StringComparer.Ordinal)
            .Select(u =>
            {
                var w = byId.GetValueOrDefault(u.Id);
                var spec = w?.SpecState switch
                {
                    "SIGNED" => u.SignedBy is null ? "signed" : $"signed by {u.SignedBy}{(u.SignedInBulk ? " (bulk)" : "")}",
                    null => "no spec",
                    var state => state.ToLowerInvariant().Replace('_', ' '),
                };
                if (w?.SpecState != "SIGNED" && input.Snapshot.Deferred.TryGetValue(u.Id, out var reason)) spec += $"; deferred: {Clip(reason, 120)}";
                string Gate(string? status) => w is not { HasCode: true } ? NotMeasured : status?.ToLowerInvariant() ?? NotMeasured;
                var eq = w is not { HasCode: true } ? NotMeasured
                    : w.Equivalence switch
                    {
                        "FAILED" => w.EquivalenceReview == "accepted" ? "differs (accepted)" : w.EquivalenceReview == "must_fix" ? "differs (must fix)" : "differs (not reviewed)",
                        "PASSED" => w.EquivalenceApplicable ? "same" : $"{NotMeasured} (no check compares it)",
                        "SKIPPED" => "could not be compared",
                        _ => w.EquivalenceApplicable ? NotMeasured : $"{NotMeasured} (no check)",
                    };
                return new ClosingUnitRow(u.Name, u.Path, u.Language, waveOf.TryGetValue(u.Id, out var n) ? n : null, spec,
                    w is { HasCode: true } ? u.TargetStack ?? "generated" : "not generated",
                    Gate(w?.Compile), Gate(w?.TestPack), eq);
            }).ToList();

    private static IReadOnlyList<ClosingRow> Sources() => new ClosingRow[]
    {
        new("The repository", "corpora, source_versions, source_files, subroutines; the dependency graph and inventory built from them"),
        new("Analysis and planning", "pattern_analysis_runs, pattern_clusters, doc_sections, migration_plans, migration_waves"),
        new("Scope and decision", "project_decisions, workflow_deferrals"),
        new("Results", "specs, signatures, scaffolds, validation_runs (latest per package and gate), assemblies and their acceptance runs"),
        new("Overrides and deviations", "audit events workflow.override and workflow.guard_refused, workflow_override_grants, equivalence_reviews, quality_decisions"),
        new("Cost", "llm_calls referenced by the project's records, work_runs, assemblies' acceptance runs"),
    };

    // ── words ───────────────────────────────────────────────────────────

    private static string Names(IEnumerable<string> names)
    {
        var all = names.ToList();
        return string.Join(", ", all.Take(NamesShown).Select(n => $"`{n}`")) + (all.Count > NamesShown ? $" and {N(all.Count - NamesShown)} more" : "");
    }

    private static string Clip(string text, int max)
    {
        var t = text.ReplaceLineEndings(" ").Trim();
        return t.Length <= max ? t : t[..max].TrimEnd() + "…";
    }

    private static string Count(int n, string noun, string? plural = null) => $"{N(n)} {(n == 1 ? noun : plural ?? noun + "s")}";
    private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
    private static string Pct(double p) => p.ToString(p % 1 == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + "%";
    public static string Usd(decimal v) => "$" + v.ToString(v != 0 && v < 1 ? "0.0000" : "0.00", CultureInfo.InvariantCulture);
    private static string Day(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
