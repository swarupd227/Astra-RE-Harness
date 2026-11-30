using System.Text.Json;
using Astra.Api.Artefacts;
using Astra.Api.Copilot;
using Astra.Api.Workflow;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// The guided project workflow (W1): the pure derivation of phases 0–7 from a snapshot, the guard's decisions, and the
/// mock brain's routing of "what's next" sentences. No database: a snapshot goes in, a workflow comes out.
/// </summary>
public class ProjectWorkflowTests
{
    private static readonly Guid Corpus = Guid.Parse("a30f0f61-1ff5-40d3-8190-89e365929dc8");

    private static Guid U(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static WorkflowSnapshot Empty() => new()
    {
        CorpusId = Corpus,
        CorpusName = "Demo",
        CorpusState = "PARSED",
        HasVersion = true,
        FileCount = 10,
        RoutineCount = 20,
        DefaultTarget = "java-spring",
    };

    private static WorkflowSnapshot Understood(WorkflowSnapshot s) => s with
    {
        PatternRunState = "SUCCEEDED",
        ClusterCount = 5,
        DocCounts = new Dictionary<string, int> { ["module"] = 4, ["glossary"] = 2 },
    };

    private static WorkflowSnapshot Decided(WorkflowSnapshot s) => Understood(s) with
    {
        DocCounts = new Dictionary<string, int> { ["module"] = 4, ["glossary"] = 2, ["assessment"] = 1 },
        TargetStack = "java-spring",
        Decision = Decision(),
    };

    private static WorkflowDecision Decision(bool templates = false) =>
        new(Guid.NewGuid(), 1, "java-spring", "canonical", "all", Array.Empty<string>(), templates, "", "Admin A", DateTimeOffset.UnixEpoch);

    private static readonly Guid Wave1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Wave2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

    /// <summary>Decided, with an approved two-wave plan: wave 1 = units 1–4, wave 2 = units 5–6.</summary>
    private static WorkflowSnapshot Planned(string status = "approved") => Decided(Empty()) with
    {
        Plan = new WorkflowPlan(Guid.NewGuid(), status, new[]
        {
            new WorkflowWave(Wave1, 1, "Wave 1", new[] { U(1), U(2), U(3), U(4) }),
            new WorkflowWave(Wave2, 2, "Wave 2", new[] { U(5), U(6) }),
        }),
    };

    private static WorkflowUnit Signed(int n) => new(U(n), $"u{n}", "SIGNED", false);
    private static WorkflowUnit Green(int n, string? eq = "PASSED") => new(U(n), $"u{n}", "SIGNED", true, "PASSED", "PASSED", eq);

    private static WorkflowAssembly Assembly(Guid? wave, int total, int failed, string compile = "PASSED") =>
        new(Guid.NewGuid(), wave, failed == 0 ? "PASSED" : "FAILED", compile, failed == 0 ? "PASSED" : "FAILED", total, failed, 4, DateTimeOffset.UnixEpoch);

    private static ProjectWorkflow Derive(WorkflowSnapshot s) => ProjectWorkflowDeriver.Derive(s);

    // ── placement and gates ─────────────────────────────────────────────

    [Fact]
    public void A_freshly_parsed_project_is_in_Understand_and_is_told_to_run_the_pattern_analysis()
    {
        var wf = Derive(Empty());
        Assert.Equal("done", wf.Phases[0].State);
        Assert.Equal(ProjectWorkflowDeriver.Understand, wf.CurrentPhase);
        Assert.Equal("in_progress", wf.CurrentState);
        Assert.Equal("survey_corpus", wf.NextAction.Tool);
        Assert.Equal("Run the pattern analysis", wf.NextAction.Sentence);
        Assert.False(wf.RunOutsideWorkflow);
        Assert.All(wf.Phases.Skip(2), p => Assert.Equal("not_started", p.State));
        Assert.Equal(8, wf.Phases.Count);
    }

    [Fact]
    public void Intake_is_unmet_while_parsing()
    {
        var wf = Derive(Empty() with { CorpusState = "PARSING" });
        Assert.Equal(ProjectWorkflowDeriver.Intake, wf.CurrentPhase);
        Assert.False(wf.Phases[0].Gate.Met);
        Assert.Contains(wf.Phases[0].Gate.Checks, c => c.Label == "Parsing finished" && !c.Met && c.Detail.Contains("parsing"));
    }

    [Fact]
    public void Understand_needs_module_docs_and_a_glossary_and_says_which_is_missing()
    {
        var s = Empty() with
        {
            PatternRunState = "SUCCEEDED",
            ClusterCount = 3,
            DocCounts = new Dictionary<string, int> { ["module"] = 4 },
        };
        var wf = Derive(s);
        Assert.Equal(ProjectWorkflowDeriver.Understand, wf.CurrentPhase);
        Assert.Equal("generate_docs", wf.NextAction.Tool);
        Assert.Contains("glossary", wf.NextAction.Why);
        var glossary = wf.Phases[1].Gate.Checks.Single(c => c.Label == "Glossary");
        Assert.False(glossary.Met);
        // the requirements pack is shown but does not gate
        Assert.Contains(wf.Phases[1].Gate.Checks, c => c.Label == "Requirements pack" && !c.Required);
    }

    [Fact]
    public void Assess_needs_an_assessment_then_an_Admin_decision_phrased_as_a_sentence_the_mock_routes()
    {
        var noAssessment = Derive(Understood(Empty()));
        Assert.Equal(ProjectWorkflowDeriver.Assess, noAssessment.CurrentPhase);
        Assert.Equal("run_assessment", noAssessment.NextAction.Tool);

        var assessed = Understood(Empty()) with { DocCounts = new Dictionary<string, int> { ["module"] = 1, ["glossary"] = 1, ["assessment"] = 1 } };
        var wf = Derive(assessed);
        Assert.Equal("record_project_decision", wf.NextAction.Tool);
        Assert.Equal("Decide: migrate this project to Java Spring", wf.NextAction.Sentence);
        Assert.Contains("java-spring", wf.Phases[2].Gate.Checks.Single(c => c.Label == "Decision recorded by an Admin").Detail);

        // W1's stand-in no longer passes the gate: a target set in the settings is not a recorded decision.
        var targetOnly = Derive(assessed with { TargetStack = "java-spring" });
        Assert.False(targetOnly.Phases[2].Gate.Met);
        Assert.Contains("no Admin has recorded", targetOnly.Phases[2].Gate.Checks.Single(c => c.Label == "Decision recorded by an Admin").Detail);
    }

    [Fact]
    public void Plan_needs_an_approved_plan()
    {
        var none = Derive(Decided(Empty()));
        Assert.Equal(ProjectWorkflowDeriver.Plan, none.CurrentPhase);
        Assert.Equal("generate_migration_plan", none.NextAction.Tool);

        var draft = Derive(Planned("draft"));
        Assert.Equal(ProjectWorkflowDeriver.Plan, draft.CurrentPhase);
        Assert.Equal("approve_migration_plan", draft.NextAction.Tool);
        Assert.StartsWith("POST /api/v1/migration-plans/", draft.NextAction.Route);
        Assert.Equal("Approve the migration plan", draft.NextAction.Sentence);
        Assert.False(draft.RunOutsideWorkflow);
    }

    [Fact]
    public void Specify_is_per_wave_and_counts_signed_units_of_the_current_wave_only()
    {
        var s = Planned() with { Units = new[] { Signed(1), Signed(2), new WorkflowUnit(U(3), "u3", "IN_REVIEW", false) } };
        var wf = Derive(s);
        Assert.Equal(ProjectWorkflowDeriver.Specify, wf.CurrentPhase);
        Assert.Equal("wave", wf.Scope.Kind);
        Assert.Equal(1, wf.Scope.WaveNumber);
        var signed = wf.Phases[4].Gate.Checks.Single(c => c.Label == ProjectWorkflowDeriver.SignedCheckLabel);
        Assert.False(signed.Met);
        Assert.Contains("2 of 4 signed", signed.Detail);
        Assert.Contains("1 without a spec", signed.Detail);
        Assert.Equal("run_wave", wf.NextAction.Tool);
        Assert.Equal("Run wave 1", wf.NextAction.Sentence);
        Assert.False(wf.RunOutsideWorkflow);
    }

    [Fact]
    public void Once_every_spec_exists_but_some_are_unsigned_the_next_action_is_the_review_queue()
    {
        var s = Planned() with
        {
            Units = new[] { Signed(1), Signed(2), Signed(3), new WorkflowUnit(U(4), "u4", "IN_REVIEW", false) },
        };
        var wf = Derive(s);
        Assert.Equal("get_review_queue", wf.NextAction.Tool);
    }

    [Fact]
    public void Build_passes_at_the_project_threshold_which_defaults_to_90_and_reads_the_setting()
    {
        // 3 of 4 green = 75%: below 90, but above a 70% project threshold.
        var units = new[] { Green(1), Green(2), Green(3), new WorkflowUnit(U(4), "u4", "SIGNED", true, "PASSED", "FAILED") };
        var wf = Derive(Planned() with { Units = units });
        Assert.Equal(90, wf.ThresholdPercent);
        Assert.Equal(ProjectWorkflowDeriver.Build, wf.CurrentPhase);
        var rate = wf.Phases[5].Gate.Checks.Single(c => c.Label.StartsWith("Pass rate"));
        Assert.False(rate.Met);
        Assert.Contains("3 of 4", rate.Detail);
        Assert.Contains("75%", rate.Detail);

        var lenient = Derive(Planned() with { Units = units, ThresholdPercent = 70 });
        Assert.True(lenient.Phases[5].Gate.Met);
        Assert.Equal(ProjectWorkflowDeriver.Verify, lenient.CurrentPhase);
        Assert.Equal("assemble_module", lenient.NextAction.Tool);
        Assert.Equal("Assemble wave 1", lenient.NextAction.Sentence);
    }

    [Fact]
    public void Verify_needs_an_assembly_of_the_wave_that_builds_and_passes_and_no_unreviewed_differences()
    {
        var units = new[] { Green(1), Green(2), Green(3), Green(4, eq: "FAILED") };
        var s = Planned() with { Units = units, Assemblies = new[] { Assembly(Wave1, 100, 2) } };
        var wf = Derive(s);
        Assert.Equal(ProjectWorkflowDeriver.Verify, wf.CurrentPhase);
        var checks = wf.Phases[6].Gate.Checks;
        Assert.True(checks.Single(c => c.Label == "Assembled application builds").Met);
        Assert.True(checks.Single(c => c.Label.StartsWith("Tests pass together")).Met);
        var eq = checks.Single(c => c.Label == "Equivalence differences reviewed");
        Assert.False(eq.Met);
        Assert.Contains("1 differ", eq.Detail);

        // an assembly of some other selection does not count for the wave
        var other = Derive(Planned() with { Units = units.Take(3).Append(Green(4)).ToArray(), Assemblies = new[] { Assembly(null, 100, 0) } });
        Assert.False(other.Phases[6].Gate.Met);
        Assert.Equal("assemble_module", other.NextAction.Tool);
    }

    [Fact]
    public void A_verified_wave_moves_the_loop_to_the_next_wave()
    {
        var s = Planned() with
        {
            Units = new[] { Green(1), Green(2), Green(3), Green(4) },
            Assemblies = new[] { Assembly(Wave1, 50, 0) },
        };
        var wf = Derive(s);
        Assert.Equal(2, wf.Scope.WaveNumber);
        Assert.Equal(ProjectWorkflowDeriver.Specify, wf.CurrentPhase);
        Assert.Equal("Run wave 2", wf.NextAction.Sentence);
        Assert.True(wf.Waves.Single(w => w.Number == 1).Verified);
        Assert.False(wf.Waves.Single(w => w.Number == 2).Verified);
    }

    [Fact]
    public void Every_wave_verified_leaves_only_Close_which_the_platform_cannot_finish_yet()
    {
        var s = Planned() with
        {
            Units = new[] { Green(1), Green(2), Green(3), Green(4), Green(5), Green(6) },
            Assemblies = new[] { Assembly(Wave1, 50, 0), Assembly(Wave2, 20, 0) },
        };
        var wf = Derive(s);
        Assert.Equal("complete", wf.Scope.Kind);
        Assert.Equal(ProjectWorkflowDeriver.Close, wf.CurrentPhase);
        Assert.All(wf.Phases.Take(7), p => Assert.Equal("done", p.State));
        Assert.False(wf.Phases[7].Gate.Met);
        Assert.False(wf.RunOutsideWorkflow);
    }

    // ── run outside the workflow ────────────────────────────────────────

    /// <summary>HUGE on Azure (28 Nov): docs, patterns, assessment, no recorded target, a DRAFT 7-wave plan, 159 specs
    /// (157 signed, 2 in review), 157 with code (149 compile, 119 pass the test pack), equivalence 25 same / 11 differ,
    /// and one assembly of the whole project that builds with 25 of 1,856 tests failing.</summary>
    private static WorkflowSnapshot HugeLike()
    {
        var units = new List<WorkflowUnit>();
        for (var i = 1; i <= 159; i++)
        {
            if (i > 157) { units.Add(new WorkflowUnit(U(i), $"u{i}", "IN_REVIEW", false)); continue; }
            var compile = i <= 149 ? "PASSED" : "FAILED";
            var tests = i <= 119 ? "PASSED" : i <= 149 ? "FAILED" : null;
            var eq = i <= 25 ? "PASSED" : i <= 36 ? "FAILED" : i <= 119 ? "SKIPPED" : null;
            units.Add(new WorkflowUnit(U(i), $"u{i}", "SIGNED", true, compile, tests, eq));
        }
        var waves = Enumerable.Range(0, 7)
            .Select(w => new WorkflowWave(Guid.NewGuid(), w + 1, $"Wave {w + 1}",
                Enumerable.Range(1, 213).Where(i => i % 7 == w).Select(U).ToList()))
            .ToList();
        return new WorkflowSnapshot
        {
            CorpusId = Corpus,
            CorpusName = "HUGE",
            CorpusState = "PARSED",
            HasVersion = true,
            FileCount = 63,
            RoutineCount = 213,
            PatternRunState = "SUCCEEDED",
            ClusterCount = 65,
            DocCounts = new Dictionary<string, int>
            {
                ["module"] = 63, ["glossary"] = 32, ["assessment"] = 1, ["functional-requirement"] = 14, ["nfr"] = 26, ["routine-summary"] = 213,
            },
            TargetStack = null,
            DefaultTarget = "java-spring",
            Plan = new WorkflowPlan(Guid.NewGuid(), "draft", waves),
            Units = units,
            Assemblies = new[] { new WorkflowAssembly(Guid.NewGuid(), null, "FAILED", "PASSED", "FAILED", 1856, 25, 120, DateTimeOffset.UnixEpoch) },
        };
    }

    [Fact]
    public void A_HUGE_like_project_lands_in_Verify_flagged_as_run_outside_the_workflow()
    {
        var wf = Derive(HugeLike());
        Assert.Equal(ProjectWorkflowDeriver.Verify, wf.CurrentPhase);
        Assert.Equal("verify", wf.CurrentPhaseKey);
        Assert.Equal("blocked", wf.CurrentState); // earlier gates are unmet
        Assert.True(wf.RunOutsideWorkflow);
        Assert.Equal("outside-plan", wf.Scope.Kind);
        Assert.Contains(wf.OutsideReasons, r => r.Contains("still a draft"));
        Assert.Contains(wf.OutsideReasons, r => r.Contains("before the Assess & decide gate"));

        Assert.Equal("done", wf.Phases[0].State);
        Assert.Equal("done", wf.Phases[1].State);
        Assert.Equal("in_progress", wf.Phases[2].State); // assessed, no decision recorded
        Assert.Equal("in_progress", wf.Phases[3].State); // drafted, not approved
        Assert.Contains("157 of 159 signed", wf.Phases[4].Gate.Checks.Single(c => c.Label == ProjectWorkflowDeriver.SignedCheckLabel).Detail);
        Assert.Contains("119 of 159", wf.Phases[5].Gate.Checks.Single(c => c.Label.StartsWith("Pass rate")).Detail);
        var tests = wf.Phases[6].Gate.Checks.Single(c => c.Label.StartsWith("Tests pass together"));
        Assert.True(tests.Met);
        Assert.Contains("1,831 of 1,856", tests.Detail);
        Assert.Contains("11 differ", wf.Phases[6].Gate.Checks.Single(c => c.Label == "Equivalence differences reviewed").Detail);
        Assert.Equal("not_started", wf.Phases[7].State);

        // pointed back at the first gate it skipped
        Assert.Equal(ProjectWorkflowDeriver.Assess, wf.NextAction.Phase);
        Assert.Equal("record_project_decision", wf.NextAction.Tool);
        Assert.Contains("run outside the workflow", wf.Summary);
    }

    [Fact]
    public void Specs_for_units_in_no_wave_of_the_approved_plan_flag_the_project()
    {
        var s = Planned() with { Units = new[] { Signed(1), new WorkflowUnit(U(99), "stray", "DRAFT", false) } };
        var wf = Derive(s);
        Assert.True(wf.RunOutsideWorkflow);
        Assert.Contains(wf.OutsideReasons, r => r.Contains("in no wave"));
    }

    [Fact]
    public void Specs_in_a_later_wave_before_the_current_one_is_verified_flag_the_project()
    {
        var s = Planned() with { Units = new[] { Signed(1), Signed(5) } };
        var wf = Derive(s);
        Assert.Equal(1, wf.Scope.WaveNumber);
        Assert.True(wf.RunOutsideWorkflow);
        Assert.Contains(wf.OutsideReasons, r => r.Contains("waves after wave 1"));
    }

    [Fact]
    public void Specs_without_any_plan_flag_the_project_and_place_it_by_its_data()
    {
        var s = Understood(Empty()) with { Units = new[] { Signed(1), new WorkflowUnit(U(2), "u2", "DRAFT", false) } };
        var wf = Derive(s);
        Assert.True(wf.RunOutsideWorkflow);
        Assert.Contains(wf.OutsideReasons, r => r.Contains("no migration plan"));
        Assert.Equal(ProjectWorkflowDeriver.Specify, wf.CurrentPhase);
        Assert.Equal("blocked", wf.CurrentState);
        Assert.Equal(ProjectWorkflowDeriver.Assess, wf.NextAction.Phase);
    }

    [Fact]
    public void The_derivation_is_pure_the_same_snapshot_gives_the_same_workflow()
    {
        var s = HugeLike();
        var a = JsonSerializer.Serialize(Derive(s));
        var b = JsonSerializer.Serialize(Derive(s));
        Assert.Equal(a, b);
    }

    // ── the project setting ─────────────────────────────────────────────

    [Fact]
    public void The_pass_threshold_is_a_project_setting_defaulting_to_90()
    {
        Assert.Equal(90, ProjectSettings.Default.Workflow!.PassThresholdPercent);
        Assert.Equal(90, ProjectSettings.Parse("{}").Workflow?.PassThresholdPercent ?? WorkflowSettings.DefaultPassThresholdPercent);
        Assert.Equal(75, ProjectSettings.Parse("{\"workflow\":{\"passThresholdPercent\":75}}").Workflow!.PassThresholdPercent);

        using var ok = JsonDocument.Parse("{\"workflow\":{\"passThresholdPercent\":80}}");
        var (settings, errors) = ProjectSettings.Validate(ok.RootElement);
        Assert.Empty(errors);
        Assert.Equal(80, settings!.Workflow!.PassThresholdPercent);

        using var bad = JsonDocument.Parse("{\"workflow\":{\"passThresholdPercent\":0,\"x\":1}}");
        var (_, problems) = ProjectSettings.Validate(bad.RootElement);
        Assert.Contains(problems, e => e.Contains("passThresholdPercent"));
        Assert.Contains(problems, e => e.Contains("workflow.x"));
    }

    // ── the guard ───────────────────────────────────────────────────────

    private static GuardDecision Decide(WorkflowSnapshot s, GuardRequest r) =>
        WorkflowGuard.Decide(s, ProjectWorkflowDeriver.Derive(s), r);

    [Fact]
    public void The_guard_refuses_a_plan_before_the_decision_and_names_the_next_step()
    {
        var d = Decide(Understood(Empty()), new GuardRequest(WorkflowAction.GeneratePlan));
        Assert.False(d.Allowed);
        Assert.Equal("workflow.assess_gate_unmet", d.Code);
        Assert.Equal("run_assessment", d.NextStep?.Tool);
        Assert.False(d.Enforced);

        Assert.True(Decide(Decided(Empty()), new GuardRequest(WorkflowAction.GeneratePlan)).Allowed);
        Assert.True(Decide(Planned("draft"), new GuardRequest(WorkflowAction.ApprovePlan)).Allowed);
    }

    [Fact]
    public void The_guard_refuses_specs_without_an_approved_plan()
    {
        var d = Decide(Planned("draft"), new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(1) }));
        Assert.False(d.Allowed);
        Assert.Equal("workflow.plan_gate_unmet", d.Code);
        Assert.Contains("still a draft", d.Reason);
        Assert.Equal("Approve the migration plan", d.NextStep?.Sentence);
    }

    [Fact]
    public void The_guard_allows_the_current_wave_and_refuses_a_later_one_with_the_reason()
    {
        var s = Planned() with { Units = new[] { Signed(1), Signed(2), Signed(3) } };
        Assert.True(Decide(s, new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(4) })).Allowed);

        var later = Decide(s, new GuardRequest(WorkflowAction.BulkExtract, new[] { U(4), U(5) }));
        Assert.False(later.Allowed);
        Assert.Equal("workflow.wave_not_open", later.Code);
        Assert.StartsWith("Wave 2 can't start: wave 1", later.Reason);
        Assert.Contains("3 of 4 signed", later.Reason);
    }

    [Fact]
    public void The_guard_refuses_units_outside_the_plan()
    {
        var d = Decide(Planned(), new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(99) }));
        Assert.False(d.Allowed);
        Assert.Equal("workflow.unit_outside_plan", d.Code);
    }

    [Fact]
    public void The_guard_holds_code_generation_until_the_wave_is_signed()
    {
        var unsigned = Planned() with { Units = new[] { Signed(1), Signed(2), Signed(3), new WorkflowUnit(U(4), "u4", "DRAFT", false) } };
        var d = Decide(unsigned, new GuardRequest(WorkflowAction.GenerateScaffold, new[] { U(1) }));
        Assert.False(d.Allowed);
        Assert.Equal("workflow.wave_not_signed", d.Code);
        Assert.Equal("get_review_queue", d.NextStep?.Tool);

        var signed = Planned() with { Units = new[] { Signed(1), Signed(2), Signed(3), Signed(4) } };
        Assert.True(Decide(signed, new GuardRequest(WorkflowAction.GenerateScaffold, new[] { U(1) })).Allowed);
        // a work run that drafts specs for the wave is specifying, not building
        Assert.True(Decide(unsigned, new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(4) }, Wave1, new[] { "extract", "signoff", "scaffold" })).Allowed);
        Assert.False(Decide(unsigned, new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(1) }, Stages: new[] { "scaffold", "compile" })).Allowed);
    }

    [Fact]
    public void The_guard_allows_assembling_the_wave_once_it_builds_and_refuses_ad_hoc_assemblies()
    {
        var green = Planned() with { Units = new[] { Green(1), Green(2), Green(3), Green(4) } };
        // wave 1 passes Build but is not yet verified, so it is still the current wave
        var wf = ProjectWorkflowDeriver.Derive(green);
        Assert.Equal(1, wf.Scope.WaveNumber);
        Assert.True(Decide(green, new GuardRequest(WorkflowAction.StartAssembly, WaveId: Wave1)).Allowed);

        var adHoc = Decide(green, new GuardRequest(WorkflowAction.StartAssembly, PathPrefix: "htdocs/societe/"));
        Assert.False(adHoc.Allowed);
        Assert.Equal("workflow.assembly_outside_wave", adHoc.Code);
        Assert.Contains("htdocs/societe/", adHoc.Reason);

        var early = Decide(green, new GuardRequest(WorkflowAction.StartAssembly, WaveId: Wave2));
        Assert.False(early.Allowed);
        Assert.Equal("workflow.wave_not_open", early.Code);

        var failing = Planned() with { Units = new[] { Green(1), Signed(2), Signed(3), Signed(4) } };
        var notBuilt = Decide(failing, new GuardRequest(WorkflowAction.StartAssembly, WaveId: Wave1));
        Assert.False(notBuilt.Allowed);
        Assert.Equal("workflow.wave_not_built", notBuilt.Code);
    }

    [Fact]
    public void For_HUGE_every_build_step_is_refused_and_pointed_at_the_skipped_decision()
    {
        var huge = HugeLike();
        foreach (var action in new[] { WorkflowAction.ExtractSpec, WorkflowAction.GenerateScaffold, WorkflowAction.StartAssembly, WorkflowAction.StartWorkRun, WorkflowAction.GeneratePlan })
        {
            var d = Decide(huge, new GuardRequest(action, new[] { U(1) }));
            Assert.False(d.Allowed, action.ToString());
            Assert.Equal("workflow.assess_gate_unmet", d.Code);
            Assert.Equal("Decide: migrate this project to Java Spring", d.NextStep?.Sentence);
        }
    }

    // ── the tool and the mock brain ─────────────────────────────────────

    [Fact]
    public void Get_workflow_is_a_read_tool_any_persona_may_use()
    {
        var tool = new CopilotToolRegistry().Find("get_workflow");
        Assert.NotNull(tool);
        Assert.False(tool!.Mutating);
        Assert.Empty(tool.AllowedPersonas);
    }

    [Theory]
    [InlineData("What's next for this project?", "get_workflow")]
    [InlineData("what is next? show the workflow", "get_workflow")]
    [InlineData("Show the workflow", "get_workflow")]
    [InlineData("Which phase are we in?", "get_workflow")]
    [InlineData("What's blocking us?", "get_workflow")]
    [InlineData("What should we do next?", "get_workflow")]
    [InlineData("Generate the module docs and glossary", "generate_docs")]
    // every next action the workflow can name routes to the tool it maps to
    [InlineData("Run the pattern analysis", "survey_corpus")]
    [InlineData("Run the assessment", "run_assessment")]
    [InlineData("Migrate this project to Java Spring", "set_target_stack")]
    [InlineData("Draft a migration plan", "generate_migration_plan")]
    [InlineData("Run wave 2", "run_wave")]
    [InlineData("What's waiting for sign-off?", "get_review_queue")]
    [InlineData("Assemble wave 2", "assemble_module")]
    [InlineData("Assemble every code unit into one application", "assemble_module")]
    [InlineData("How did the assembly go?", "get_assembly")]
    [InlineData("Show the flow board", "get_flow_board")]
    // the docs search still answers questions about the docs
    [InlineData("What do the docs say about `Login`?", "search_docs")]
    public void The_mock_brain_routes_workflow_sentences(string sentence, string tool)
    {
        var routed = MockCopilotBrain.RouteOrNull(sentence);
        Assert.NotNull(routed);
        Assert.Equal(tool, routed!.Value.Tool);
    }

    [Fact]
    public void The_docs_sentence_asks_for_the_module_and_glossary_stages()
    {
        var (_, input) = MockCopilotBrain.RouteOrNull("Generate the module docs and glossary")!.Value;
        var json = JsonSerializer.SerializeToElement(input);
        var stages = json.GetProperty("stages").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "module", "glossary" }, stages);
    }

    [Fact]
    public void Each_next_action_sentence_routes_to_the_tool_it_names()
    {
        var snapshots = new[]
        {
            Empty(), Understood(Empty()) with { PatternRunState = "SUCCEEDED", DocCounts = new Dictionary<string, int>() },
            Understood(Empty()), Decided(Empty()) with { Decision = null }, Decided(Empty()), Planned("draft"), Planned(),
            Planned() with { Decision = Decision(templates: true), Templates = new WorkflowTemplates(3, 2, 1) },
            Planned() with { Units = new[] { Signed(1), Signed(2), Signed(3), new WorkflowUnit(U(4), "u4", "IN_REVIEW", false) } },
            Planned() with { Units = new[] { Green(1), Green(2), Green(3), Green(4) } },
            Planned() with { Units = new[] { Green(1), Green(2), Green(3), Green(4) }, Assemblies = new[] { Assembly(Wave1, 10, 5) } },
            HugeLike(),
        };
        foreach (var s in snapshots)
        {
            var next = ProjectWorkflowDeriver.Derive(s).NextAction;
            if (next.Tool is null) continue; // a route only — the page's button
            var routed = MockCopilotBrain.RouteOrNull(next.Sentence);
            Assert.True(routed is not null, next.Sentence);
            Assert.Equal(next.Tool, routed!.Value.Tool);
        }
    }

    [Fact]
    public void An_assemblys_wave_is_read_from_its_selection()
    {
        Assert.Equal(Wave1, ProjectWorkflowService.WaveIdOf($"{{\"pathPrefix\":null,\"waveId\":\"{Wave1}\",\"unitIds\":null}}"));
        Assert.Null(ProjectWorkflowService.WaveIdOf("{\"pathPrefix\":\"htdocs/\",\"waveId\":null}"));
        Assert.Null(ProjectWorkflowService.WaveIdOf("not json"));
    }
}
