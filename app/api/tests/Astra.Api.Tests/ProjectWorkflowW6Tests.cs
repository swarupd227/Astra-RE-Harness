using System.IO.Compression;
using System.Text.Json;
using Astra.Api.Auth;
using Astra.Api.Copilot;
using Astra.Api.Persistence.Entities;
using Astra.Api.Workflow;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// The guided workflow W6: the closing report (what it states, what it calls "not measured"), its fingerprint (when a
/// stored report goes out of date), the Close gate, the guard on generating it, the narration of Close and the mock
/// brain's sentences. No database and no model.
/// </summary>
public class ProjectWorkflowW6Tests
{
    private static readonly Guid Corpus = Guid.Parse("c50f0f61-1ff5-40d3-8190-89e365929dc8");
    private static readonly Guid Wave1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Wave2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset Then = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    private static Guid U(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static WorkflowUnit Green(int n) => new(U(n), $"u{n}", "SIGNED", true, "PASSED", "PASSED", "PASSED", EquivalenceApplicable: true);

    private static WorkflowAssembly Assembly(Guid wave, WorkflowAssemblyAcceptance? acceptance = null) =>
        new(new Guid(wave.ToByteArray().Reverse().ToArray()), wave, "PASSED", "PASSED", "PASSED", 10, 0, 2, Then, "java-spring", acceptance);

    private static WorkflowAssemblyAcceptance Passing() => new("PASSED", 2, 1, 1, 0, 0, 0, 0, 1, "Acceptance: …");

    /// <summary>Two waves; wave 1 = units 1–2, wave 2 = unit 3. Verified waves are green, assembled and accepted.</summary>
    private static WorkflowSnapshot Project(int verifiedWaves = 2) => new()
    {
        CorpusId = Corpus,
        CorpusName = "Demo shop",
        HasVersion = true,
        FileCount = 2,
        RoutineCount = 3,
        DefaultTarget = "java-spring",
        TargetStack = "java-spring",
        PatternRunState = "SUCCEEDED",
        ClusterCount = 2,
        DocCounts = new Dictionary<string, int> { ["module"] = 2, ["glossary"] = 1, ["assessment"] = 1, ["functional-requirement"] = 2 },
        Decision = new(Guid.Parse("33333333-3333-3333-3333-333333333333"), 1, "java-spring", "canonical", "all", Array.Empty<string>(), false, "one stack", "Admin A", Then),
        Plan = new WorkflowPlan(Guid.Parse("44444444-4444-4444-4444-444444444444"), "approved", new[]
        {
            new WorkflowWave(Wave1, 1, "Leaves", new[] { U(1), U(2) }),
            new WorkflowWave(Wave2, 2, "Callers", new[] { U(3) }),
        }),
        Units = new[] { Green(1), Green(2), verifiedWaves >= 2 ? Green(3) : new WorkflowUnit(U(3), "u3", null, false) },
        Assemblies = verifiedWaves >= 2 ? new[] { Assembly(Wave1, Passing()), Assembly(Wave2, Passing()) } : new[] { Assembly(Wave1, Passing()) },
        RequirementCount = 2,
        EnforceGlobal = true,
        EnforceProject = true,
        DataRevision = "spec:a;run:b",
    };

    private static WorkflowSnapshot WithReport(WorkflowSnapshot s, int version = 1, bool complete = true) =>
        s with { ClosingReport = new WorkflowClosingReport(Guid.NewGuid(), version, ClosingFingerprint.Of(s), Then, "Admin A", complete) };

    private static ProjectWorkflow Derive(WorkflowSnapshot s) => ProjectWorkflowDeriver.Derive(s);
    private static WorkflowPhase Close(ProjectWorkflow wf) => wf.Phases[ProjectWorkflowDeriver.Close];
    private static GateCheck Check(ProjectWorkflow wf, string label) => Close(wf).Gate.Checks.Single(c => c.Label == label);

    // ── the Close gate ──────────────────────────────────────────────────

    [Fact]
    public void Verified_waves_without_a_report_point_to_generating_one()
    {
        var wf = Derive(Project());

        Assert.False(Close(wf).Gate.Met);
        Assert.Equal(ProjectWorkflowDeriver.Close, wf.CurrentPhase);
        Assert.True(Check(wf, ProjectWorkflowDeriver.AllWavesVerifiedLabel).Met);
        Assert.False(Check(wf, ProjectWorkflowDeriver.ClosingReportLabel).Met);
        Assert.Contains("not measured", Check(wf, ProjectWorkflowDeriver.ClosingCurrentLabel).Detail);
        Assert.Equal(("Generate the closing report", "generate_closing_report"), (wf.NextAction.Sentence, wf.NextAction.Tool));
        Assert.Null(wf.ClosingReport);
    }

    [Fact]
    public void A_report_of_the_current_data_with_every_wave_verified_closes_the_project()
    {
        var wf = Derive(WithReport(Project()));

        Assert.True(Close(wf).Gate.Met);
        Assert.Equal(PhaseState.Done, Close(wf).State);
        Assert.Equal(ProjectWorkflowDeriver.Close, wf.CurrentPhase);
        Assert.Equal(("Show the closing report", "get_closing_report"), (wf.NextAction.Sentence, wf.NextAction.Tool));
        Assert.True(wf.ClosingReport!.Current);
    }

    [Fact]
    public void A_report_goes_out_of_date_when_the_data_changes_after_it()
    {
        var closed = WithReport(Project(), version: 3);
        WorkflowSnapshot[] changed =
        {
            // a new gate run with the same outcome
            closed with { DataRevision = "spec:a;run:b;run:c" },
            // a result changed (the wave stays verified at a lower threshold)
            closed with { ThresholdPercent = 50 },
            closed with { Units = closed.Units.Select(u => u.Id == U(1) ? u with { Equivalence = "SKIPPED" } : u).ToList() },
            closed with { OverrideCount = 1 },
            closed with { Deferred = new Dictionary<Guid, string> { [U(1)] = "dropped" } },
            closed with { DocCounts = new Dictionary<string, int>(closed.DocCounts) { ["glossary"] = 2 } },
            closed with { RequirementCount = 3 },
            closed with { Assemblies = closed.Assemblies.Select(a => a with { TestsTotal = 11 }).ToList() },
        };
        foreach (var s in changed)
        {
            var wf = Derive(s);
            Assert.False(wf.ClosingReport!.Current);
            Assert.False(Close(wf).Gate.Met);
            Assert.Contains("out of date", Check(wf, ProjectWorkflowDeriver.ClosingCurrentLabel).Detail);
            Assert.Contains("version 3", Check(wf, ProjectWorkflowDeriver.ClosingCurrentLabel).Detail);
        }
        Assert.Equal("generate_closing_report", Derive(changed[0]).NextAction.Tool);
    }

    [Fact]
    public void The_fingerprint_ignores_order_the_clock_bound_grants_the_kill_switch_and_the_report_itself()
    {
        var s = Project();
        var print = ClosingFingerprint.Of(s);

        Assert.Equal(print, ClosingFingerprint.Of(s with { Units = s.Units.Reverse().ToList(), Assemblies = s.Assemblies.Reverse().ToList() }));
        Assert.Equal(print, ClosingFingerprint.Of(s with { EnforceGlobal = false }));
        Assert.Equal(print, ClosingFingerprint.Of(s with { Grants = new[] { new WorkflowGrant(Guid.NewGuid(), "all", "x", "Admin", Then, Then.AddHours(1)) } }));
        Assert.Equal(print, ClosingFingerprint.Of(WithReport(s)));
        Assert.NotEqual(print, ClosingFingerprint.Of(s with { EnforceProject = false }));
        Assert.Equal(64, print.Length);
    }

    [Fact]
    public void A_current_report_does_not_close_a_project_with_a_wave_open()
    {
        var wf = Derive(WithReport(Project(verifiedWaves: 1), complete: false));

        Assert.True(wf.ClosingReport!.Current);
        Assert.False(Close(wf).Gate.Met);
        Assert.Contains("1 of 2 waves verified", Check(wf, ProjectWorkflowDeriver.AllWavesVerifiedLabel).Detail);
        Assert.Equal("run_wave", wf.NextAction.Tool);
        Assert.NotEqual(ProjectWorkflowDeriver.Close, wf.CurrentPhase);
    }

    [Fact]
    public void Narration_names_the_Close_gate_when_it_is_met_and_when_it_is_lost()
    {
        var open = Derive(Project());
        var closed = Derive(WithReport(Project()));
        var stale = Derive(WithReport(Project()) with { DataRevision = "changed" });

        var met = WorkflowNarration.Compare(open, closed);
        Assert.Contains("the Close gate is met", met!.Markdown);
        Assert.Equal("Show the closing report", met.Chip.Intent);
        var lost = WorkflowNarration.Compare(closed, stale);
        Assert.Contains("out of date", lost!.Markdown);
        Assert.Equal("Generate the closing report", lost.Chip.Intent);
        Assert.Null(WorkflowNarration.Compare(closed, closed));
    }

    // ── the guard ───────────────────────────────────────────────────────

    private static GuardDecision Decide(WorkflowSnapshot s) =>
        WorkflowGuard.Decide(s, Derive(s), new GuardRequest(WorkflowAction.GenerateClosingReport));

    [Fact]
    public void Generating_before_every_wave_is_verified_is_refused_and_an_Admin_may_override()
    {
        var d = Decide(Project(verifiedWaves: 1));
        Assert.False(d.Allowed);
        Assert.Equal("workflow.waves_not_verified", d.Code);
        Assert.Contains("1 of 2 waves verified", d.Reason);
        Assert.Contains("interim", d.Reason);
        Assert.Equal("run_wave", d.NextStep!.Tool);

        var blocked = WorkflowGuard.Resolve(d, true, true, null, Persona.Admin);
        Assert.True(blocked.Blocks);
        var overridden = WorkflowGuard.Resolve(d, true, true, "the sponsor wants the interim figures", Persona.Admin);
        Assert.True(overridden.Allowed);
        Assert.True(overridden.Overridden);
        Assert.Equal(403, WorkflowGuard.Resolve(d, true, true, "me too", Persona.Engineer).StatusCode);
        Assert.False(WorkflowGuard.Resolve(d, true, false, null, Persona.Admin).Blocks); // log-only projects go ahead

        var undecided = Decide(Project() with { Decision = null });
        Assert.Equal("workflow.assess_gate_unmet", undecided.Code);
        Assert.True(Decide(Project()).Allowed);
    }

    // ── the tools and the mock brain ────────────────────────────────────

    [Fact]
    public void Generating_is_a_guarded_Admin_write_and_reading_is_open_to_all()
    {
        var registry = new CopilotToolRegistry();
        var generate = registry.Find("generate_closing_report")!;
        Assert.True(generate.Mutating);
        Assert.NotNull(generate.Describe);
        Assert.Equal(new[] { Persona.Admin }, generate.AllowedPersonas);
        Assert.Contains("generate_closing_report", CopilotToolRegistry.GuardedTools);
        var read = registry.Find("get_closing_report")!;
        Assert.False(read.Mutating);
        Assert.Empty(read.AllowedPersonas);
    }

    [Theory]
    [InlineData("Generate the closing report", "generate_closing_report")]
    [InlineData("please regenerate the closing report", "generate_closing_report")]
    [InlineData("Close the project", "generate_closing_report")]
    [InlineData("Show the closing report", "get_closing_report")]
    [InlineData("Is the closing report current?", "get_closing_report")]
    [InlineData("Download the evidence pack", "get_closing_report")]
    [InlineData("What's next for this project?", "get_workflow")]
    [InlineData("Show the quality report for `save`", "get_quality_report")]
    public void The_mock_brain_routes_the_closing_sentences(string sentence, string tool) =>
        Assert.Equal(tool, MockCopilotBrain.RouteOrNull(sentence)?.Tool);

    [Fact]
    public void The_requirements_pack_is_generated_by_a_sentence()
    {
        var routed = MockCopilotBrain.RouteOrNull("Generate the requirements pack")!.Value;
        Assert.Equal("generate_docs", routed.Tool);
        Assert.Equal(new[] { "capability-map", "process-flow", "functional-requirement", "nfr" },
            JsonSerializer.SerializeToElement(routed.Input).GetProperty("stages").EnumerateArray().Select(e => e.GetString()));
        var docs = MockCopilotBrain.RouteOrNull("Generate the module docs and glossary")!.Value;
        Assert.Equal(new[] { "module", "glossary" },
            JsonSerializer.SerializeToElement(docs.Input).GetProperty("stages").EnumerateArray().Select(e => e.GetString()));
    }

    [Theory]
    [InlineData("module,glossary", false, "routine-summary,module,glossary")]
    [InlineData("module,glossary", true, "module,glossary")]
    [InlineData("routine-summary,module", false, "routine-summary,module")]
    [InlineData("glossary", false, "glossary")]
    public void Module_pages_asked_for_without_summaries_get_the_summaries_first(string asked, bool hasSummaries, string planned) =>
        Assert.Equal(planned.Split(','), Astra.Api.Docs.DocsGenerationOrchestrator.WithPrerequisites(asked.Split(','), hasSummaries));

    [Fact]
    public void An_override_clause_and_a_version_are_read_from_the_sentence()
    {
        var routed = MockCopilotBrain.RouteOrNull("Generate the closing report override: interim figures for the sponsor.")!.Value;
        Assert.Equal("generate_closing_report", routed.Tool);
        Assert.Equal("interim figures for the sponsor", JsonSerializer.SerializeToElement(routed.Input).GetProperty("overrideReason").GetString());

        var version = MockCopilotBrain.RouteOrNull("Show the closing report version 2")!.Value;
        Assert.Equal(2, JsonSerializer.SerializeToElement(version.Input).GetProperty("version").GetInt32());
    }

    [Fact]
    public void The_Close_actions_route_to_the_tools_they_name()
    {
        foreach (var wf in new[] { Derive(Project()), Derive(WithReport(Project())) })
            Assert.Equal(wf.NextAction.Tool, MockCopilotBrain.RouteOrNull(wf.NextAction.Sentence)?.Tool);
    }

    // ── the report ──────────────────────────────────────────────────────

    private static ClosingInput Input(WorkflowSnapshot s, bool measured = true) => new()
    {
        Snapshot = s,
        Workflow = Derive(s),
        Repository = new ClosingRepository("upload", null, null, null, Then.AddDays(-2), 2, 40, 3,
            new[] { new ClosingLanguage("php", 2, 3) }, 2, 0, 0, 1, new[] { new ClosingExpectation("Tables", null, 4) }),
        Analysis = new ClosingAnalysis("SUCCEEDED", 2, 1, 2,
            new[] { new ClosingDocKind("module", 2, 0), new ClosingDocKind("functional-requirement", 2, 0), new ClosingDocKind("nfr", 1, 0) },
            "recommends canonical on java-spring", "approved", "topological-leaves-first", 2, 3, "Admin A"),
        Cost = measured
            ? new ClosingCostFacts(new[] { new ClosingCostLine("Spec drafting", 3, 3000, 900, 0.0225m) }, 1, 3, 0.02m, 2, 2, 0.01m, Then.AddDays(-2), Then, 40, 1.5m)
            : new ClosingCostFacts(Array.Empty<ClosingCostLine>(), 0, 0, 0, 0, 0, 0, Then.AddDays(-2), Then, 0, 0),
        Units = new[]
        {
            new ClosingUnitFacts(U(1), "u1", "src/a.php", "php", "Sam SME", Then, "hash1", true, "java-spring", Guid.NewGuid(), "PASSED"),
            new ClosingUnitFacts(U(2), "u2", "src/a.php", "php", "Sam SME", Then, "hash2", false, "java-spring", Guid.NewGuid(), null, "javac: cannot find symbol", null, "no matching method"),
            new ClosingUnitFacts(U(3), "u3", "src/b.php", "php"),
        },
        // As the loader reads them: requirement results exist only where an acceptance run was recorded.
        Assemblies = s.Assemblies.Select(a => new ClosingAssemblyFacts(a.Id, $"app-{a.UnitCount}", a.WaveId, a.State, a.UnitCount, 0, a.Compile, a.TestsTotal, a.TestsFailed, a.CreatedAt, "ok",
            a.Acceptance is null ? Array.Empty<ClosingRequirement>() : new[]
            {
                new ClosingRequirement("FR-001", "List | products", "passed", "2 tests pass", new[] { "u1" }),
                new ClosingRequirement("FR-002", "Delete a <product>", "not_covered", "no unit implements it", Array.Empty<string>()),
            })).ToList(),
        Decisions = new[] { new ClosingDecision(1, "java-spring · canonical · the whole project", "one stack", "Admin A", Then, false) },
        Overrides = new[] { new ClosingOverride(Then, "Admin A", "ExtractSpec", "workflow.plan_gate_unmet", "the plan is a draft", "client demo") },
        LoggedRefusals = new[]
        {
            new ClosingOverride(Then, "Eng", "GenerateScaffold", "workflow.wave_not_signed", "not signed", null),
            new ClosingOverride(Then.AddMinutes(1), "Eng", "GenerateScaffold", "workflow.wave_not_signed", "not signed", null),
        },
        Version = 2,
        GeneratedAt = Then,
        GeneratedBy = "Admin A",
        Build = "abc1234",
    };

    /// <summary>Wave 1: unit 2 does not compile, never ran its tests and could not be compared; wave 2: nothing yet.</summary>
    private static WorkflowSnapshot Unfinished() => Project(verifiedWaves: 1) with
    {
        Units = new[]
        {
            Green(1),
            new WorkflowUnit(U(2), "u2", "SIGNED", true, "FAILED", null, "SKIPPED", EquivalenceApplicable: true),
            new WorkflowUnit(U(3), "u3", null, false),
        },
        Assemblies = new[] { Assembly(Wave1) },
    };

    [Fact]
    public void Unmeasured_items_say_not_measured_and_are_never_a_pass()
    {
        var r = ClosingReportBuilder.Build(Input(Unfinished()));

        var two = r.Waves.Single(w => w.Number == 2);
        Assert.StartsWith("not measured", two.Tally.Compile.Text);
        Assert.StartsWith("not measured", two.Tally.TestPack.Text);
        Assert.StartsWith("not measured", two.Tally.Quality.Text);
        Assert.StartsWith("not measured", two.Tally.Build.Text);
        Assert.Null(two.Tally.Build.Percent);
        Assert.False(two.Tally.Build.Met);
        Assert.StartsWith("not measured", two.Tally.Equivalence.Text);
        Assert.StartsWith("not measured", two.Acceptance.Text);
        Assert.Empty(two.Acceptance.Requirements);
        Assert.StartsWith("not measured", two.Assembly);

        var one = r.Waves.Single(w => w.Number == 1);
        Assert.Equal((2, 1, 1, 0), (one.Tally.Compile.Of, one.Tally.Compile.Passed, one.Tally.Compile.Failed, one.Tally.Compile.NotRun));
        Assert.Equal((1, 1), (one.Tally.TestPack.Passed, one.Tally.TestPack.NotRun));
        Assert.Contains("1 not measured", one.Tally.TestPack.Text);
        Assert.Contains("not measured", one.Tally.Quality.Text);
        Assert.Equal((2, 1, 0, 1), (one.Tally.Equivalence.Of, one.Tally.Equivalence.Same, one.Tally.Equivalence.Differ, one.Tally.Equivalence.Skipped));
        // The acceptance tests never ran on this assembly: no requirement is listed as a result.
        Assert.StartsWith("not measured", one.Acceptance.Text);
        Assert.Empty(one.Acceptance.Requirements);

        Assert.Contains(r.Repository.Expected, e => e.Found is null);
        Assert.Contains("| Tables | 4 | not measured |", ClosingReportRender.Markdown(r));
        var unit3 = r.Units.Single(u => u.Name == "u3");
        Assert.Equal(("no spec", "not generated", "not measured", "not measured", "not measured"), (unit3.Spec, unit3.Code, unit3.Compile, unit3.TestPack, unit3.Equivalence));
        Assert.DoesNotContain("100%", two.Tally.Build.Text);
    }

    [Fact]
    public void An_interim_report_lists_what_is_not_done_with_the_code_units()
    {
        var r = ClosingReportBuilder.Build(Input(Unfinished()));

        Assert.False(r.Header.Complete);
        Assert.StartsWith("Interim: 0 of 2 waves verified", r.Header.Verdict);
        Assert.Equal((0, 2), (r.Header.WavesVerified, r.Header.Waves));
        string All(string area) => string.Join(" / ", r.NotDone.Where(x => x.Area == area).Select(x => x.Detail));
        Assert.Contains("Wave 1 is not verified", All("Wave"));
        Assert.Contains("`u3`", All("Specs"));
        Assert.Contains("does not compile: `u2`", All("Compile"));
        Assert.Contains("never ran (not measured): `u2`", All("Test pack"));
        Assert.Contains("could not be compared with the source: `u2`", All("Equivalence"));
        Assert.Contains("acceptance tests have not run", All("Requirements"));
        Assert.Contains("non-functional requirement", All("Requirements"));
        Assert.Contains("bulk", All("Review"));
        Assert.Equal("javac: cannot find symbol", Assert.Single(r.Results.CompileFailures).Result);
        Assert.Equal("no matching method", Assert.Single(r.Results.SkippedReasons).Result);
    }

    [Fact]
    public void A_complete_report_states_the_waves_requirements_overrides_and_cost()
    {
        var r = ClosingReportBuilder.Build(Input(Project()));

        Assert.True(r.Header.Complete);
        Assert.StartsWith("Complete: every wave of the approved plan is verified (2 of 2).", r.Header.Verdict);
        Assert.Contains("overridden 1 time", r.Header.Verdict);
        Assert.Equal(2, r.Waves.Count);
        Assert.All(r.Waves, w => Assert.True(w.Verified));
        Assert.Equal(new[] { "passed", "not_covered" }, r.Waves[0].Acceptance.Requirements.Select(q => q.Status));
        Assert.Contains("1 passed · 0 covered and not passed · 1 not covered", r.Results.Acceptance.Result);
        Assert.Equal("3 of 3 signed (1 in bulk) · 3 drafted · 0 deferred · 0 neither signed nor deferred", r.Results.Tally.Specs.Text);
        Assert.Equal(100d, r.Results.Tally.Build.Percent);
        Assert.Equal("client demo", Assert.Single(r.Deviations.Overrides).Reason);
        Assert.Equal(2, Assert.Single(r.Deviations.LoggedRefusals).Count);
        Assert.Equal(1, r.Deviations.BulkSignatures);

        Assert.False(r.Cost.AttributedPerProject);
        Assert.Contains("no project column", r.Cost.Statement);
        Assert.Contains("lower bound", r.Cost.Statement);
        Assert.Equal((3, 0.0225m), (r.Cost.LinkedCalls, r.Cost.LinkedUsd));
        Assert.Contains(r.Cost.Other, o => o.Result.Contains("every project on the platform, not this one"));

        // Close is the report's own gate: it is not frozen into the report.
        Assert.DoesNotContain(r.Gates, g => g.Phase == ProjectWorkflowDeriver.Close);
    }

    [Fact]
    public void Cost_with_nothing_linked_is_not_measured()
    {
        var r = ClosingReportBuilder.Build(Input(Project(), measured: false));

        Assert.Contains("its cost is not measured", r.Cost.Statement);
        Assert.All(r.Cost.Other.Take(2), o => Assert.False(o.Measured));
        Assert.DoesNotContain("$0.00 ", r.Cost.Statement);
    }

    [Fact]
    public void Units_outside_the_plan_and_the_scope_are_reported_not_dropped()
    {
        var s = Project() with { OutOfScope = new HashSet<Guid> { U(2) } };
        var input = Input(s);
        input = input with { Units = input.Units.Append(new ClosingUnitFacts(U(9), "stray", "x.php", "php")).ToList() };

        var r = ClosingReportBuilder.Build(input);

        Assert.Equal((1, 1), (r.Scope.OutOfScope, r.Scope.InNoWave));
        Assert.Contains(r.Scope.Left, l => l.Contains("`u2`"));
        Assert.Contains(r.NotDone, x => x.Area == "Scope" && x.Detail.Contains("`stray`"));
    }

    [Fact]
    public void Without_an_approved_plan_nothing_is_verified()
    {
        var r = ClosingReportBuilder.Build(Input(Project() with { Plan = null }));

        Assert.False(r.Header.Complete);
        Assert.StartsWith("Interim: there is no approved migration plan", r.Header.Verdict);
        var outside = Assert.Single(r.Waves);
        Assert.Null(outside.Number);
        Assert.False(outside.Verified);
        Assert.Contains("not measured — no approved plan", ClosingReportRender.Markdown(r));
    }

    [Fact]
    public void The_same_records_give_the_same_report_in_every_format()
    {
        var s = Project();
        var input = Input(s);
        var a = ClosingReportBuilder.Build(input);
        var b = ClosingReportBuilder.Build(input);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(a, web);

        Assert.Equal(json, JsonSerializer.Serialize(b, web));
        Assert.Equal(ClosingReportRender.Markdown(a), ClosingReportRender.Markdown(b));

        // What is stored is read back and renders the same documents.
        var read = ClosingReportService.Read(json)!;
        Assert.Equal(ClosingReportRender.Markdown(a), ClosingReportRender.Markdown(read));
        Assert.Equal(ClosingReportRender.Html(a), ClosingReportRender.Html(read));

        var md = ClosingReportRender.Markdown(a);
        foreach (var heading in new[] { "Outcome", "The repository", "Analysis and planning deliverables", "Scope and decision", "Results, stage by stage", "Waves", "Gates", "Overrides and deviations", "Cost", "What is not done", "Appendix: code units", "Where the figures come from" })
            Assert.Contains(heading, md);
        Assert.Contains("List \\| products", md);
        Assert.Contains("client demo", md);
        var html = ClosingReportRender.Html(a);
        Assert.Contains("Delete a &lt;product&gt;", html);
        Assert.Contains("<code>u1</code>", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public void A_pattern_clusters_members_are_counted_from_their_stored_shape()
    {
        Assert.Equal(new[] { "a", "b" }, ClosingReportService.MemberIds("[{\"subroutineId\":\"a\",\"subroutineName\":\"x\"},{\"subroutineName\":\"y\",\"subroutineId\":\"b\"}]"));
        Assert.Equal(new[] { "c" }, ClosingReportService.MemberIds("[\"c\"]"));
        Assert.Empty(ClosingReportService.MemberIds("not json"));
        Assert.Empty(ClosingReportService.MemberIds("{}"));
    }

    [Fact]
    public void The_evidence_pack_holds_the_stored_report_and_its_evidence()
    {
        var report = ClosingReportBuilder.Build(Input(Project()));
        var record = new ClosingReportRecord
        {
            Id = Guid.NewGuid(), CorpusId = Corpus, Version = 2, Complete = true, Fingerprint = "f", GeneratedBy = "Admin A", GeneratedAt = Then,
            Markdown = ClosingReportRender.Markdown(report),
        };

        using var zip = new ZipArchive(new MemoryStream(ClosingReportService.EvidencePack(record, report)), ZipArchiveMode.Read);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        foreach (var expected in new[] { "closing-report.md", "closing-report.html", "closing-report.json", "evidence/code-units.json", "evidence/waves.json", "evidence/overrides-and-deviations.json", "evidence/cost.json", "manifest.json" })
            Assert.Contains(expected, names);
        using var reader = new StreamReader(zip.GetEntry("closing-report.md")!.Open());
        Assert.Equal(record.Markdown, reader.ReadToEnd());
        using var manifest = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
        Assert.Equal("f", manifest.RootElement.GetProperty("dataFingerprint").GetString());
    }

    [Fact]
    public void The_card_carries_the_verdict_whether_it_is_current_and_the_downloads()
    {
        var report = ClosingReportBuilder.Build(Input(Unfinished()));
        var record = new ClosingReportRecord { Id = Guid.NewGuid(), CorpusId = Corpus, Version = 2 };
        var card = JsonSerializer.SerializeToElement(ClosingReportCards.From(new StoredClosingReport(record, report, false)), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.False(card.GetProperty("complete").GetBoolean());
        Assert.False(card.GetProperty("current").GetBoolean());
        Assert.Equal(2, card.GetProperty("waves").GetArrayLength());
        var compile = card.GetProperty("results").EnumerateArray().Single(x => x.GetProperty("item").GetString() == "Acceptance");
        Assert.False(compile.GetProperty("measured").GetBoolean());
        Assert.True(card.GetProperty("notDoneCount").GetInt32() > 0);
        Assert.Equal($"/api/v1/corpora/{Corpus}/closing-report.pdf?version=2", card.GetProperty("downloads").GetProperty("pdf").GetString());
    }
}
