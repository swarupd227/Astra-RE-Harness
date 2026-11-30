using System.Text.Json;
using Astra.Api.Artefacts;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Copilot;
using Astra.Api.Workflow;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// The guided workflow W2: the Admin's decision gate, the plan and template gate, enforcement per project and the
/// global switch, the 409 refusal, Admin-only overrides and their audit rows, deferring code units, and the mock brain's
/// routing of the new sentences. No database: snapshots in, decisions out; the audit logger is a recorder.
/// </summary>
public class ProjectWorkflowW2Tests
{
    private static readonly Guid Corpus = Guid.Parse("b40f0f61-1ff5-40d3-8190-89e365929dc8");
    private static readonly Guid Wave1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Wave2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static Guid U(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static WorkflowDecision Decision(bool templates = false, string stack = "java-spring") =>
        new(Guid.NewGuid(), 1, stack, "canonical", "modules", new[] { "application/model/" }, templates, "leaves first", "Admin A", new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));

    private static WorkflowSnapshot Assessed() => new()
    {
        CorpusId = Corpus,
        CorpusName = "Demo",
        CorpusState = "PARSED",
        HasVersion = true,
        FileCount = 10,
        RoutineCount = 20,
        DefaultTarget = "java-spring",
        PatternRunState = "SUCCEEDED",
        ClusterCount = 5,
        DocCounts = new Dictionary<string, int> { ["module"] = 4, ["glossary"] = 2, ["assessment"] = 1 },
    };

    private static WorkflowSnapshot Planned(string status = "approved", bool templates = false, WorkflowTemplates? t = null) => Assessed() with
    {
        Decision = Decision(templates),
        Templates = t,
        Plan = new WorkflowPlan(Guid.NewGuid(), status, new[]
        {
            new WorkflowWave(Wave1, 1, "Wave 1", new[] { U(1), U(2), U(3), U(4) }),
            new WorkflowWave(Wave2, 2, "Wave 2", new[] { U(5), U(6) }),
        }),
    };

    private static WorkflowUnit Signed(int n) => new(U(n), $"u{n}", "SIGNED", false);
    private static WorkflowUnit Green(int n) => new(U(n), $"u{n}", "SIGNED", true, "PASSED", "PASSED", "PASSED");

    private static ProjectWorkflow Derive(WorkflowSnapshot s) => ProjectWorkflowDeriver.Derive(s);
    private static GuardDecision Decide(WorkflowSnapshot s, GuardRequest r) => WorkflowGuard.Decide(s, Derive(s), r);

    // ── the decision gate ───────────────────────────────────────────────

    [Fact]
    public void The_Assess_gate_is_met_by_an_assessment_and_an_Admin_decision_which_the_workflow_shows()
    {
        var undecided = Derive(Assessed());
        Assert.Equal(ProjectWorkflowDeriver.Assess, undecided.CurrentPhase);
        Assert.Equal("record_project_decision", undecided.NextAction.Tool);
        Assert.Equal("Decide: migrate this project to Java Spring", undecided.NextAction.Sentence);
        Assert.Null(undecided.Decision);

        var decided = Derive(Assessed() with { Decision = Decision() });
        Assert.True(decided.Phases[ProjectWorkflowDeriver.Assess].Gate.Met);
        Assert.Equal(ProjectWorkflowDeriver.Plan, decided.CurrentPhase);
        var check = decided.Phases[ProjectWorkflowDeriver.Assess].Gate.Checks.Single(c => c.Label == "Decision recorded by an Admin");
        Assert.Contains("java-spring · canonical · module application/model/", check.Detail);
        Assert.Contains("Admin A, 2026-11-30", check.Detail);
        Assert.NotNull(decided.Decision);

        // a decision without an assessment does not pass the gate
        var noAssessment = Derive(Assessed() with { DocCounts = new Dictionary<string, int> { ["module"] = 1, ["glossary"] = 1 }, Decision = Decision() });
        Assert.False(noAssessment.Phases[ProjectWorkflowDeriver.Assess].Gate.Met);
        Assert.Equal("run_assessment", noAssessment.NextAction.Tool);
    }

    [Fact]
    public void The_decision_sentence_names_the_projects_target_when_one_is_set()
    {
        var wf = Derive(Assessed() with { TargetStack = "dotnet10", DefaultTarget = "dotnet10" });
        Assert.Equal("Decide: migrate this project to .NET 10", wf.NextAction.Sentence);
        var routed = MockCopilotBrain.RouteOrNull(wf.NextAction.Sentence);
        Assert.Equal("record_project_decision", routed!.Value.Tool);
        Assert.Equal("dotnet10", JsonSerializer.SerializeToElement(routed.Value.Input).GetProperty("targetStack").GetString());
    }

    [Fact]
    public void A_decision_is_normalised_and_its_rules_are_checked()
    {
        var (d, errors) = ProjectDecisionRules.Validate(new DecisionInput("Java Spring", Modules: new[] { "application\\model", "./lib/" }, UseTemplates: true, Rationale: " leaves first "), null);
        Assert.Empty(errors);
        Assert.Equal("java-spring", d!.TargetStack);
        Assert.Equal("canonical", d.Mode);
        Assert.Equal("modules", d.ScopeKind);
        Assert.Equal(new[] { "application/model/", "lib/" }, d.Scope);
        Assert.True(d.UseTemplates);
        Assert.Equal("leaves first", d.Rationale);

        var (faithful, _) = ProjectDecisionRules.Validate(new DecisionInput(".NET 10", "1:1"), null);
        Assert.Equal("dotnet10-faithful", faithful!.TargetStack);
        Assert.Equal("faithful", faithful.Mode);
        Assert.Equal("all", faithful.ScopeKind);

        var (fallback, _) = ProjectDecisionRules.Validate(new DecisionInput("default"), "java-spring");
        Assert.Equal("java-spring", fallback!.TargetStack);

        Assert.Contains(ProjectDecisionRules.Validate(new DecisionInput("java-spring", "faithful"), null).Errors, e => e.Contains(".NET 10 only"));
        Assert.Contains(ProjectDecisionRules.Validate(new DecisionInput("java-spring", Modules: new[] { "a/" }, Units: new[] { "X" }), null).Errors, e => e.Contains("not both"));
        Assert.Contains(ProjectDecisionRules.Validate(new DecisionInput("java-spring", "sideways"), null).Errors, e => e.Contains("not a mode"));
        Assert.Contains(ProjectDecisionRules.Validate(new DecisionInput("cobol-on-mars"), null).Errors, e => e.Contains("not a target stack"));
        Assert.Contains(ProjectDecisionRules.Validate(new DecisionInput(null), null).Errors, e => e.Contains("name the target stack"));
    }

    [Fact]
    public void Only_an_Admin_decides_and_an_SME_or_Admin_defers()
    {
        Assert.True(ProjectDecisionRules.MayDecide(Persona.Admin));
        Assert.False(ProjectDecisionRules.MayDecide(Persona.Engineer));
        Assert.False(ProjectDecisionRules.MayDecide(Persona.Sme));
        Assert.False(ProjectDecisionRules.MayDecide(Persona.Observer));
        Assert.True(ProjectDecisionRules.MayDefer(Persona.Sme));
        Assert.True(ProjectDecisionRules.MayDefer(Persona.Admin));
        Assert.False(ProjectDecisionRules.MayDefer(Persona.Engineer));
        Assert.False(ProjectDecisionRules.MayDefer(Persona.Observer));
        Assert.NotNull(ProjectDecisionRules.ValidateDeferReason(" "));
        Assert.Null(ProjectDecisionRules.ValidateDeferReason("the vendor owns this unit until January"));
    }

    // ── the plan and template gate ──────────────────────────────────────

    [Fact]
    public void Templates_are_not_gating_when_the_decision_does_not_use_them_or_none_is_proposed_yet()
    {
        var off = Derive(Planned(templates: false, t: new WorkflowTemplates(3, 1, 0)));
        Assert.True(off.Phases[ProjectWorkflowDeriver.Plan].Gate.Met);
        Assert.Contains(off.Phases[ProjectWorkflowDeriver.Plan].Gate.Checks, c => c.Label == "Pattern templates approved" && !c.Required);

        var notMeasured = Derive(Planned(templates: true, t: new WorkflowTemplates(3, 0, 0)));
        Assert.True(notMeasured.Phases[ProjectWorkflowDeriver.Plan].Gate.Met);
        var check = notMeasured.Phases[ProjectWorkflowDeriver.Plan].Gate.Checks.Single(c => c.Label == "Pattern templates approved");
        Assert.False(check.Required);
        Assert.Contains("not measured", check.Detail);

        Assert.True(Derive(Planned(templates: true, t: null)).Phases[ProjectWorkflowDeriver.Plan].Gate.Met);
        Assert.True(Derive(Planned(templates: true, t: new WorkflowTemplates(0, 0, 0))).Phases[ProjectWorkflowDeriver.Plan].Gate.Met);
    }

    [Fact]
    public void Once_templates_are_proposed_every_multi_member_pattern_needs_an_approved_one()
    {
        var partial = Planned(templates: true, t: new WorkflowTemplates(3, 2, 1));
        var wf = Derive(partial);
        Assert.False(wf.Phases[ProjectWorkflowDeriver.Plan].Gate.Met);
        Assert.Equal(ProjectWorkflowDeriver.Plan, wf.CurrentPhase);
        var check = wf.Phases[ProjectWorkflowDeriver.Plan].Gate.Checks.Single(c => c.Label == "Pattern templates approved");
        Assert.True(check.Required);
        Assert.Contains("1 of 3 multi-member patterns have an approved template", check.Detail);
        Assert.Equal("get_pattern_clusters", wf.NextAction.Tool);
        Assert.Equal("get_pattern_clusters", MockCopilotBrain.RouteOrNull(wf.NextAction.Sentence)!.Value.Tool);

        var refused = Decide(partial, new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(1) }));
        Assert.False(refused.Allowed);
        Assert.Equal("workflow.plan_gate_unmet", refused.Code);

        Assert.True(Derive(Planned(templates: true, t: new WorkflowTemplates(3, 3, 3))).Phases[ProjectWorkflowDeriver.Plan].Gate.Met);
    }

    [Fact]
    public void A_draft_plan_is_approved_by_the_approve_tool_and_the_guard_requires_the_decision_first()
    {
        var draft = Derive(Planned("draft"));
        Assert.Equal("approve_migration_plan", draft.NextAction.Tool);
        Assert.Equal("approve_migration_plan", MockCopilotBrain.RouteOrNull(draft.NextAction.Sentence)!.Value.Tool);

        var undecided = Planned("draft") with { Decision = null };
        var d = Decide(undecided, new GuardRequest(WorkflowAction.ApprovePlan));
        Assert.False(d.Allowed);
        Assert.Equal("workflow.assess_gate_unmet", d.Code);
        Assert.Equal("record_project_decision", d.NextStep?.Tool);
    }

    // ── deferring code units ────────────────────────────────────────────

    [Fact]
    public void Deferred_units_count_as_resolved_in_Specify_and_leave_the_waves_build()
    {
        var s = Planned() with
        {
            Units = new[] { Signed(1), Signed(2), Signed(3) },
            Deferred = new Dictionary<Guid, string> { [U(4)] = "the vendor owns it until January" },
        };
        var wf = Derive(s);
        Assert.True(wf.Phases[ProjectWorkflowDeriver.Specify].Gate.Met);
        Assert.Contains("1 deferred", wf.Phases[ProjectWorkflowDeriver.Specify].Gate.Checks.Single(c => c.Label == ProjectWorkflowDeriver.SignedCheckLabel).Detail);
        Assert.Equal(1, wf.DeferredCount);
        Assert.Equal(ProjectWorkflowDeriver.Build, wf.CurrentPhase);
        Assert.True(Decide(s, new GuardRequest(WorkflowAction.GenerateScaffold, new[] { U(1) })).Allowed);

        // 3 of the 3 units still in the wave pass: the build gate is met without the deferred one
        var built = Derive(s with { Units = new[] { Green(1), Green(2), Green(3) } });
        Assert.True(built.Phases[ProjectWorkflowDeriver.Build].Gate.Met);
        Assert.Contains("3 of 3", built.Phases[ProjectWorkflowDeriver.Build].Gate.Checks.Single(c => c.Label.StartsWith("Pass rate")).Detail);

        // without the deferral the same wave is not signed
        Assert.False(Derive(s with { Deferred = new Dictionary<Guid, string>() }).Phases[ProjectWorkflowDeriver.Specify].Gate.Met);
    }

    // ── enforcement ─────────────────────────────────────────────────────

    private static GuardDecision Refusal() => Decide(Planned("draft"), new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(1) }));

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void A_refusal_blocks_only_when_the_global_switch_and_the_projects_setting_are_both_on(bool global, bool project, bool blocks)
    {
        var d = WorkflowGuard.Resolve(Refusal(), global, project, null, Persona.Engineer);
        Assert.False(d.Allowed);
        Assert.Equal(blocks, d.Enforced);
        Assert.Equal(blocks, d.Blocks);
        Assert.Equal(blocks, (Planned() with { EnforceGlobal = global, EnforceProject = project }).Enforce);
        // an allowed step is never blocked
        Assert.False(WorkflowGuard.Resolve(GuardDecision.Allow(WorkflowAction.ExtractSpec, 4), global, project, null, Persona.Engineer).Blocks);
    }

    [Fact]
    public void Existing_projects_read_as_not_enforced_and_new_projects_are_created_enforced()
    {
        Assert.False(ProjectSettings.Parse(null).Workflow?.Enforce ?? false);
        Assert.False(ProjectSettings.Parse("{}").Workflow?.Enforce ?? false);
        Assert.False(ProjectSettings.Parse("{\"targetStack\":\"java-spring\",\"workflow\":{\"passThresholdPercent\":90}}").Workflow!.Enforce);
        Assert.False(ProjectSettings.Parse("{\"workflow\":null}").Workflow?.Enforce ?? false);

        var fresh = ProjectSettings.ForNewProject();
        Assert.True(fresh.Workflow!.Enforce);
        Assert.Equal(90, fresh.Workflow.PassThresholdPercent);
        Assert.True(ProjectSettings.Parse(fresh.ToJson()).Workflow!.Enforce);

        using var ok = JsonDocument.Parse("{\"workflow\":{\"enforce\":true,\"passThresholdPercent\":80}}");
        var (settings, errors) = ProjectSettings.Validate(ok.RootElement);
        Assert.Empty(errors);
        Assert.True(settings!.Workflow!.Enforce);
        Assert.Equal(80, settings.Workflow.PassThresholdPercent);
        Assert.True(ProjectSettings.NamesWorkflowEnforce(ok.RootElement));

        using var omitted = JsonDocument.Parse("{\"workflow\":{\"passThresholdPercent\":80}}");
        Assert.False(ProjectSettings.NamesWorkflowEnforce(omitted.RootElement));
        using var bad = JsonDocument.Parse("{\"workflow\":{\"enforce\":\"yes\"}}");
        Assert.Contains(ProjectSettings.Validate(bad.RootElement).Errors, e => e.Contains("workflow.enforce"));
    }

    [Fact]
    public void A_blocked_step_answers_409_with_the_reason_and_the_next_step()
    {
        var d = WorkflowGuard.Resolve(Refusal(), true, true, null, Persona.Engineer);
        Assert.Equal(409, d.StatusCode);
        var body = JsonSerializer.SerializeToElement(d.RefusalBody(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("workflow.out_of_order", body.GetProperty("error").GetString());
        Assert.Contains("still a draft", body.GetProperty("message").GetString());
        Assert.Contains("Approve the migration plan", body.GetProperty("message").GetString());
        Assert.Equal("Approve the migration plan", body.GetProperty("nextStep").GetProperty("sentence").GetString());
        Assert.Equal("approve_migration_plan", body.GetProperty("nextStep").GetProperty("tool").GetString());
        Assert.Equal("workflow.plan_gate_unmet", body.GetProperty("code").GetString());

        // the copilot tool says the same, as a failure
        var tool = CopilotToolRegistry.WorkflowRefusal(d);
        Assert.False(tool.Ok);
        Assert.Contains("still a draft", tool.Summary);
        var payload = JsonSerializer.SerializeToElement(tool.ModelPayload);
        Assert.Equal("workflow.out_of_order", payload.GetProperty("error").GetString());
    }

    // ── the Admin override ──────────────────────────────────────────────

    [Fact]
    public void An_Admin_override_with_a_reason_lets_an_enforced_step_through()
    {
        var d = WorkflowGuard.Resolve(Refusal(), true, true, "  client demo on Friday  ", Persona.Admin);
        Assert.True(d.Allowed);
        Assert.True(d.Overridden);
        Assert.False(d.Blocks);
        Assert.Equal("client demo on Friday", d.OverrideReason);
        Assert.Equal("workflow.plan_gate_unmet", d.GateCode);

        // an empty reason is no override
        Assert.True(WorkflowGuard.Resolve(Refusal(), true, true, "   ", Persona.Admin).Blocks);
    }

    [Theory]
    [InlineData(Persona.Engineer)]
    [InlineData(Persona.Sme)]
    [InlineData(Persona.Observer)]
    public void An_override_by_anyone_but_an_Admin_is_refused_with_403(Persona persona)
    {
        var d = WorkflowGuard.Resolve(Refusal(), true, true, "I need it now", persona);
        Assert.True(d.Blocks);
        Assert.False(d.Overridden);
        Assert.Equal(403, d.StatusCode);
        Assert.Equal(WorkflowGuard.OverrideAdminOnly, d.Code);
        var body = JsonSerializer.SerializeToElement(d.RefusalBody());
        Assert.Equal("workflow.override_admin_only", body.GetProperty("error").GetString());
        Assert.Contains("Only an Admin", body.GetProperty("message").GetString());
    }

    private sealed class RecordingAudit : IAuditLogger
    {
        public readonly List<(string Event, Guid? Target, string? Persona, JsonElement Payload)> Rows = new();
        public bool Fail { get; init; }

        public Task LogAsync(string eventType, string targetType, Guid? targetId, DevPersonaContext? actor, object? payload = null,
            HttpContext? httpContext = null, CancellationToken ct = default)
        {
            if (Fail) throw new InvalidOperationException("audit store down");
            Rows.Add((eventType, targetId, actor?.Persona.ToString(), JsonSerializer.SerializeToElement(payload)));
            return Task.CompletedTask;
        }
    }

    private static WorkflowGuard Guard() =>
        new(null!, new ProjectWorkflowService(new ConfigurationBuilder().Build()), NullLogger<WorkflowGuard>.Instance);

    private static DevPersonaContext As(Persona p) => new() { Persona = p, DisplayName = $"{p} person" };

    [Fact]
    public async Task An_override_is_audited_with_the_action_the_reason_the_actor_and_the_gate()
    {
        var snapshot = Planned("draft") with { EnforceGlobal = true, EnforceProject = true };
        var audit = new RecordingAudit();
        var d = await Guard().ApplyAsync(Corpus, snapshot,
            new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(1) }, OverrideReason: "pilot unit for the steering committee"),
            As(Persona.Admin), audit, CancellationToken.None);
        Assert.True(d.Allowed);
        var row = Assert.Single(audit.Rows);
        Assert.Equal(WorkflowGuard.OverrideEvent, row.Event);
        Assert.Equal(Corpus, row.Target);
        Assert.Equal("Admin", row.Persona);
        Assert.Equal("ExtractSpec", row.Payload.GetProperty("action").GetString());
        Assert.Equal("pilot unit for the steering committee", row.Payload.GetProperty("reason").GetString());
        Assert.Equal("workflow.plan_gate_unmet", row.Payload.GetProperty("gate").GetString());
    }

    [Fact]
    public async Task A_refusal_is_audited_as_refused_and_an_unaudited_override_does_not_go_ahead()
    {
        var snapshot = Planned("draft") with { EnforceGlobal = true, EnforceProject = true };
        var audit = new RecordingAudit();
        var refused = await Guard().ApplyAsync(Corpus, snapshot,
            new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(1) }, OverrideReason: "because"), As(Persona.Engineer), audit, CancellationToken.None);
        Assert.True(refused.Blocks);
        var row = Assert.Single(audit.Rows);
        Assert.Equal(WorkflowGuard.RefusedEvent, row.Event);
        Assert.True(row.Payload.GetProperty("enforced").GetBoolean());
        Assert.Equal(WorkflowGuard.OverrideAdminOnly, row.Payload.GetProperty("code").GetString());

        var failing = new RecordingAudit { Fail = true };
        var unaudited = await Guard().ApplyAsync(Corpus, snapshot,
            new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(1) }, OverrideReason: "pilot"), As(Persona.Admin), failing, CancellationToken.None);
        Assert.True(unaudited.Blocks);
        Assert.Equal("workflow.override_not_audited", unaudited.Code);

        // a log-only project (every project older than W2) is never blocked: the refusal is audited, not enforced
        var logOnly = new RecordingAudit();
        var allowed = await Guard().ApplyAsync(Corpus, snapshot with { EnforceProject = false },
            new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(1) }), As(Persona.Engineer), logOnly, CancellationToken.None);
        Assert.False(allowed.Blocks);
        Assert.False(Assert.Single(logOnly.Rows).Payload.GetProperty("enforced").GetBoolean());

        // an in-order step writes nothing
        var quiet = new RecordingAudit();
        var ok = await Guard().ApplyAsync(Corpus, Planned() with { EnforceGlobal = true, EnforceProject = true },
            new GuardRequest(WorkflowAction.ExtractSpec, new[] { U(1) }), As(Persona.Engineer), quiet, CancellationToken.None);
        Assert.True(ok.Allowed);
        Assert.Empty(quiet.Rows);
    }

    [Fact]
    public void Gates_on_existing_code_are_not_ordered_by_the_workflow()
    {
        var d = Decide(Planned("draft"), new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(1) }, Stages: new[] { "compile", "test-pack" }));
        Assert.True(d.Allowed);
        Assert.False(Decide(Planned("draft"), new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(1) }, Stages: new[] { "scaffold", "compile" })).Allowed);
    }

    // ── the copilot tools ───────────────────────────────────────────────

    [Theory]
    [InlineData("record_project_decision", new[] { Persona.Admin })]
    [InlineData("approve_migration_plan", new[] { Persona.Admin })]
    [InlineData("defer_units", new[] { Persona.Sme, Persona.Admin })]
    public void The_workflow_writes_are_mutating_tools_with_their_personas(string name, Persona[] personas)
    {
        var tool = new CopilotToolRegistry().Find(name);
        Assert.NotNull(tool);
        Assert.True(tool!.Mutating);
        Assert.NotNull(tool.Describe);
        Assert.Equal(personas.OrderBy(p => p), tool.AllowedPersonas.OrderBy(p => p));
    }

    [Fact]
    public void Every_guarded_tool_accepts_an_override_reason_and_the_Confirm_card_shows_it()
    {
        var registry = new CopilotToolRegistry();
        foreach (var name in CopilotToolRegistry.GuardedTools)
        {
            var tool = registry.Find(name);
            Assert.True(tool is not null, name);
            Assert.True(tool!.Mutating, name);
            var schema = JsonSerializer.SerializeToElement(tool.InputSchema);
            Assert.True(schema.GetProperty("properties").TryGetProperty("overrideReason", out _), name);
        }
        Assert.False(JsonSerializer.SerializeToElement(registry.Find("sign_spec")!.InputSchema).GetProperty("properties").TryGetProperty("overrideReason", out _));

        var input = JsonSerializer.SerializeToElement(new { overrideReason = "client demo" });
        Assert.Equal("draft the spec for `X` — overriding the guided workflow (Admin only, audited), reason: \"client demo\"",
            CopilotToolRegistry.WithOverrideNote("draft the spec for `X`", input));
        Assert.Equal("draft the spec for `X`", CopilotToolRegistry.WithOverrideNote("draft the spec for `X`", JsonSerializer.SerializeToElement(new { })));
    }

    // ── the mock brain ──────────────────────────────────────────────────

    private static JsonElement Input(string sentence, string tool)
    {
        var routed = MockCopilotBrain.RouteOrNull(sentence);
        Assert.True(routed is not null, sentence);
        Assert.Equal(tool, routed!.Value.Tool);
        return JsonSerializer.SerializeToElement(routed.Value.Input);
    }

    [Fact]
    public void The_mock_brain_routes_a_decision_with_its_stack_scope_mode_templates_and_rationale()
    {
        var a = Input("Decide: migrate this project to Java Spring, modules application/model", "record_project_decision");
        Assert.Equal("java-spring", a.GetProperty("targetStack").GetString());
        Assert.Equal("canonical", a.GetProperty("mode").GetString());
        Assert.Equal(new[] { "application/model" }, a.GetProperty("modules").EnumerateArray().Select(e => e.GetString()));

        var b = Input("Decide: migrate this project to Java Spring, modules application/model and application/core, with pattern templates because the controllers share one shape", "record_project_decision");
        Assert.Equal(new[] { "application/model", "application/core" }, b.GetProperty("modules").EnumerateArray().Select(e => e.GetString()));
        Assert.True(b.GetProperty("useTemplates").GetBoolean());
        Assert.Equal("the controllers share one shape", b.GetProperty("rationale").GetString());

        var c = Input("Decide: convert this project 1:1 to .NET 10, units `Login`, `Logout`", "record_project_decision");
        Assert.Equal("faithful", c.GetProperty("mode").GetString());
        Assert.Equal("dotnet10", c.GetProperty("targetStack").GetString());
        Assert.Equal(new[] { "Login", "Logout" }, c.GetProperty("units").EnumerateArray().Select(e => e.GetString()));

        var plain = Input("Decide: migrate this project to Java Spring", "record_project_decision");
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("modules").ValueKind);

        // the W1 sentence still only sets the target
        Input("Migrate this project to Java Spring", "set_target_stack");
    }

    [Fact]
    public void The_mock_brain_routes_approval_deferral_and_an_override_clause()
    {
        Input("Approve the migration plan", "approve_migration_plan");
        Input("approve the plan", "approve_migration_plan");

        var defer = Input("Defer `Login` and `Logout` because the vendor owns them until January", "defer_units");
        Assert.Equal(new[] { "Login", "Logout" }, defer.GetProperty("units").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("the vendor owns them until January", defer.GetProperty("reason").GetString());

        var wave = Input("Run wave 2, override: the client demo needs it on Friday", "run_wave");
        Assert.Equal("the client demo needs it on Friday", wave.GetProperty("overrideReason").GetString());
        var extract = Input("Extract `Login` overriding the workflow because it is the pilot unit", "extract_spec");
        Assert.Equal("it is the pilot unit", extract.GetProperty("overrideReason").GetString());
        Assert.Equal("Login", extract.GetProperty("subroutineId").GetString());

        // sentences without an override are unchanged
        Assert.False(Input("Run wave 2", "run_wave").TryGetProperty("overrideReason", out _));
    }
}
