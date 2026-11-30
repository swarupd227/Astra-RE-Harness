using System.Text.Json;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Copilot;
using Astra.Api.Persistence.Entities;
using Astra.Api.Workflow;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// The guided workflow W3: runs in wave order (the current wave is the lowest not through Verify), the decision's scope
/// limiting the waves, out-of-wave refusals, the next-wave unlock with equivalence review records, the Admin's standing
/// override (grant, expiry, revoke, audit), narration when the workflow changes, and the mock brain's new sentences.
/// No database: snapshots in, decisions out.
/// </summary>
public class ProjectWorkflowW3Tests
{
    private static readonly Guid Corpus = Guid.Parse("c50f0f61-1ff5-40d3-8190-89e365929dc8");
    private static readonly Guid Wave1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Wave2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Wave3 = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static Guid U(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static WorkflowDecision Decision(string kind = "all", params string[] scope) =>
        new(Guid.NewGuid(), 1, "java-spring", "canonical", kind, scope, false, "", "Admin A", DateTimeOffset.UnixEpoch);

    /// <summary>Decided and planned (approved): wave 1 = units 1–4, wave 2 = units 5–6, wave 3 = unit 7.</summary>
    private static WorkflowSnapshot Planned(WorkflowDecision? decision = null) => new()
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
        Decision = decision ?? Decision(),
        Plan = new WorkflowPlan(Guid.NewGuid(), "approved", new[]
        {
            new WorkflowWave(Wave1, 1, "Wave 1", new[] { U(1), U(2), U(3), U(4) }),
            new WorkflowWave(Wave2, 2, "Wave 2", new[] { U(5), U(6) }),
            new WorkflowWave(Wave3, 3, "Wave 3", new[] { U(7) }),
        }),
    };

    private static WorkflowSnapshot Enforced(WorkflowSnapshot s) => s with { EnforceGlobal = true, EnforceProject = true };

    private static WorkflowUnit Signed(int n) => new(U(n), $"u{n}", "SIGNED", false);
    private static WorkflowUnit Green(int n, string? eq = "PASSED", string? review = null) =>
        new(U(n), $"u{n}", "SIGNED", true, "PASSED", "PASSED", eq, review);

    private static WorkflowAssembly Assembly(Guid wave, int total = 100, int failed = 0) =>
        new(Guid.NewGuid(), wave, failed == 0 ? "PASSED" : "FAILED", "PASSED", failed == 0 ? "PASSED" : "FAILED", total, failed, 4, DateTimeOffset.UnixEpoch);

    /// <summary>Wave 1 green and assembled; the unit at <paramref name="differs"/> has a failed equivalence run with the given review.</summary>
    private static WorkflowSnapshot Wave1Built(int? differs = null, string? review = null) => Planned() with
    {
        Units = Enumerable.Range(1, 4).Select(n => n == differs ? Green(n, "FAILED", review) : Green(n)).ToList(),
        Assemblies = new[] { Assembly(Wave1) },
    };

    private static ProjectWorkflow Derive(WorkflowSnapshot s) => ProjectWorkflowDeriver.Derive(s);
    private static GuardDecision Decide(WorkflowSnapshot s, GuardRequest r) => WorkflowGuard.Decide(s, Derive(s), r);

    // ── wave order ──────────────────────────────────────────────────────

    [Fact]
    public void The_current_wave_is_the_lowest_wave_not_through_Verify_and_later_waves_are_locked()
    {
        var wf = Derive(Planned() with { Units = new[] { Signed(1) } });
        Assert.Equal(1, wf.Scope.WaveNumber);
        Assert.Equal(new[] { true, false, false }, wf.Waves.Select(w => w.Unlocked));
        Assert.NotNull(wf.Wave);
        Assert.Equal(1, wf.Wave!.Number);
        Assert.Equal(3, wf.Wave.Of);
        Assert.Equal("open", wf.Wave.Status);
        Assert.StartsWith("Wave 2 unlocks when wave 1 passes Verify: Specify", wf.Wave.Unlock);

        var next = Derive(Wave1Built());
        Assert.True(next.Waves[0].Verified);
        Assert.Equal(2, next.Scope.WaveNumber);
        Assert.Equal(new[] { true, true, false }, next.Waves.Select(w => w.Unlocked));
        Assert.StartsWith("Wave 3 unlocks when wave 2 passes Verify", next.Wave!.Unlock);
    }

    [Fact]
    public void Run_the_next_wave_takes_the_current_wave_and_waits_on_an_enforced_project()
    {
        var wf = Derive(Planned() with { Units = Enumerable.Range(1, 4).Select(n => new WorkflowUnit(U(n), $"u{n}", "IN_REVIEW", false)).ToList() });
        Assert.Equal(WaveOrder.Current, WaveOrder.Pick(wf, enforce: true, currentHasAgentWork: true).Kind);

        var waiting = WaveOrder.Pick(wf, enforce: true, currentHasAgentWork: false);
        Assert.Equal(WaveOrder.Waiting, waiting.Kind);
        Assert.Contains("Wave 1 is the current wave and has nothing left for an agent", waiting.Message);
        Assert.Contains("later waves unlock when it passes Verify", waiting.Message);
        Assert.Contains("What's waiting for sign-off?", waiting.Message);

        // a log-only project (older than W2) keeps the old behaviour — the first wave with work — and says so
        var fallback = WaveOrder.Pick(wf, enforce: false, currentHasAgentWork: false);
        Assert.Equal(WaveOrder.Fallback, fallback.Kind);
        Assert.Contains("logged, not enforced", fallback.Message);

        var done = Derive(Planned() with
        {
            Units = Enumerable.Range(1, 7).Select(n => Green(n)).ToList(),
            Assemblies = new[] { Assembly(Wave1), Assembly(Wave2), Assembly(Wave3) },
        });
        Assert.Equal("complete", done.Scope.Kind);
        Assert.Equal(WaveOrder.AllVerified, WaveOrder.Pick(done, true, true).Kind);
        Assert.Equal("complete", done.Wave!.Status);

        Assert.Equal(WaveOrder.Free, WaveOrder.Pick(null, true, false).Kind);
    }

    [Fact]
    public void An_ad_hoc_unit_list_outside_the_current_wave_is_out_of_order()
    {
        var s = Wave1Built(); // current wave = 2
        Assert.True(Decide(s, new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(5), U(6) })).Allowed);

        var later = Decide(s, new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(7) }));
        Assert.False(later.Allowed);
        Assert.Equal("workflow.wave_not_open", later.Code);

        var earlier = Decide(s, new GuardRequest(WorkflowAction.GenerateScaffold, new[] { U(1) }));
        Assert.False(earlier.Allowed);
        Assert.Equal("workflow.outside_current_wave", earlier.Code);
        Assert.Contains("wave 1, which has passed Verify", earlier.Reason);

        // gates on existing code stay unordered
        Assert.True(Decide(s, new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(1) }, Stages: new[] { "compile" })).Allowed);

        // enforced → blocked; log-only → allowed and only logged
        var enforced = WorkflowGuard.Resolve(earlier, true, true, null, Persona.Engineer);
        Assert.True(enforced.Blocks);
        Assert.False(WorkflowGuard.Resolve(earlier, true, false, null, Persona.Engineer).Blocks);
    }

    // ── the decision's scope ────────────────────────────────────────────

    [Fact]
    public void The_decisions_scope_limits_the_waves_and_the_units_left_out_are_reported()
    {
        var s = Planned(Decision("modules", "application/model/")) with { OutOfScope = new HashSet<Guid> { U(3), U(4), U(6) } };
        var effective = ProjectWorkflowDeriver.EffectivePlan(s)!;
        Assert.Equal(new[] { U(1), U(2) }, effective.Waves[0].UnitIds);
        Assert.Equal(new[] { U(5) }, effective.Waves[1].UnitIds);

        var wf = Derive(s with { Units = new[] { Signed(1), Signed(2) } });
        Assert.Equal(3, wf.OutOfScopeCount);
        Assert.Equal(2, wf.Waves[0].Units);
        Assert.Equal(2, wf.Waves[0].OutOfScope);
        // wave 1 is fully signed once its two in-scope units are
        Assert.True(wf.Phases[ProjectWorkflowDeriver.Specify].Gate.Met);
        var check = wf.Phases[ProjectWorkflowDeriver.Plan].Gate.Checks.Single(c => c.Label == "Waves limited to the decision's scope");
        Assert.False(check.Required);
        Assert.Contains("4 of 7 planned code units in scope", check.Detail);
        Assert.Contains("3 code units outside it are left out of the waves", check.Detail);

        var refused = Decide(s, new GuardRequest(WorkflowAction.StartWorkRun, new[] { U(3) }));
        Assert.False(refused.Allowed);
        Assert.Equal("workflow.unit_out_of_scope", refused.Code);
        Assert.Contains("outside the decision's scope", refused.Reason);

        // out-of-scope work is flagged, not silently counted
        var worked = Derive(s with { Units = new[] { Signed(3) } });
        Assert.Contains(worked.OutsideReasons, r => r.Contains("outside the decision's scope"));
    }

    [Theory]
    [InlineData("modules", "application/model/", "application/model/User.php", true)]
    [InlineData("modules", "application/model/", "Application/Model/User.php", true)]
    [InlineData("modules", "application/model/", "application/controller/User.php", false)]
    [InlineData("modules", "lib/util.php", "lib/util.php", true)]
    [InlineData("all", "", "anything.php", true)]
    public void Scope_rules_match_path_prefixes(string kind, string scope, string path, bool expected) =>
        Assert.Equal(expected, WorkflowScopeRules.InScope(kind, scope.Length == 0 ? Array.Empty<string>() : new[] { scope }, Guid.NewGuid(), path));

    [Fact]
    public void A_units_scope_matches_by_id()
    {
        Assert.True(WorkflowScopeRules.InScope("units", new[] { U(1).ToString() }, U(1), "x"));
        Assert.False(WorkflowScopeRules.InScope("units", new[] { U(1).ToString() }, U(2), "x"));
        Assert.True(WorkflowScopeRules.InScope(null, U(2), "x"));
    }

    // ── unlock rules and equivalence reviews ────────────────────────────

    [Fact]
    public void An_unreviewed_equivalence_difference_keeps_the_next_wave_locked()
    {
        var wf = Derive(Wave1Built(differs: 2));
        Assert.False(wf.Waves[0].Verified);
        Assert.Equal(1, wf.Scope.WaveNumber);
        Assert.False(wf.Waves[1].Unlocked);
        Assert.Equal(ProjectWorkflowDeriver.Verify, wf.CurrentPhase);
        Assert.Equal(1, wf.Waves[0].EquivalenceUnreviewed);
        Assert.Equal(1, wf.Wave!.EquivalenceUnreviewed);
        Assert.Equal(new[] { "u2" }, wf.Wave.UnreviewedUnits);
        var check = wf.Phases[ProjectWorkflowDeriver.Verify].Gate.Checks.Single(c => c.Label == "Equivalence differences reviewed");
        Assert.False(check.Met);
        Assert.Contains("1 differ (not reviewed)", check.Detail);
        Assert.Contains("Accept the equivalence differences for `u2` because", wf.NextAction.Why);
    }

    [Fact]
    public void An_accepted_deviation_counts_as_reviewed_and_unlocks_the_next_wave()
    {
        var wf = Derive(Wave1Built(differs: 2, review: "accepted"));
        Assert.True(wf.Waves[0].Verified);
        Assert.Equal(2, wf.Scope.WaveNumber);
        Assert.True(wf.Waves[1].Unlocked);
        Assert.Equal(1, wf.Waves[0].EquivalenceAccepted);
    }

    [Fact]
    public void A_must_fix_review_blocks_and_points_at_the_repair()
    {
        var wf = Derive(Wave1Built(differs: 3, review: "must_fix"));
        Assert.False(wf.Waves[0].Verified);
        Assert.Equal(1, wf.Wave!.EquivalenceMustFix);
        var check = wf.Phases[ProjectWorkflowDeriver.Verify].Gate.Checks.Single(c => c.Label == "Equivalence differences reviewed");
        Assert.Contains("1 must fix", check.Detail);
        Assert.Equal("generate_scaffold", wf.NextAction.Tool);
        Assert.Equal("Regenerate the code for u3 with the equivalence errors fixed, then re-run the equivalence gate", wf.NextAction.Sentence);
        var routed = MockCopilotBrain.RouteOrNull(wf.NextAction.Sentence);
        Assert.Equal("generate_scaffold", routed!.Value.Tool);
    }

    [Fact]
    public void Unlock_needs_every_unit_signed_or_deferred_and_the_build_threshold()
    {
        // one unit unsigned
        var unsigned = Wave1Built() with { Units = new[] { Green(1), Green(2), Green(3), new WorkflowUnit(U(4), "u4", "IN_REVIEW", false) } };
        Assert.False(Derive(unsigned).Waves[0].Verified);
        // deferred instead → resolved
        Assert.True(Derive(unsigned with { Deferred = new Dictionary<Guid, string> { [U(4)] = "vendor" } }).Waves[0].Verified);
        // build below 90%: 3 of 4 pass
        var failing = Wave1Built() with { Units = new[] { Green(1), Green(2), Green(3), new WorkflowUnit(U(4), "u4", "SIGNED", true, "FAILED", null, null) } };
        Assert.False(Derive(failing).Waves[0].Verified);
        Assert.True(Derive(failing with { ThresholdPercent = 75 }).Waves[0].Verified);
        // the assembly's tests below the threshold
        Assert.False(Derive(Wave1Built() with { Assemblies = new[] { Assembly(Wave1, 100, 20) } }).Waves[0].Verified);
    }

    [Theory]
    [InlineData("accepted", "accepted")]
    [InlineData("accept", "accepted")]
    [InlineData("accepted deviation", "accepted")]
    [InlineData("must fix", "must_fix")]
    [InlineData("must_fix", "must_fix")]
    [InlineData("reject", "must_fix")]
    [InlineData("sideways", null)]
    public void Review_verdicts_are_normalised(string raw, string? expected) =>
        Assert.Equal(expected, EquivalenceReviewRules.NormaliseVerdict(raw));

    [Fact]
    public void Only_an_SME_or_Admin_reviews_and_a_reason_is_required()
    {
        Assert.True(EquivalenceReviewRules.MayReview(Persona.Sme));
        Assert.True(EquivalenceReviewRules.MayReview(Persona.Admin));
        Assert.False(EquivalenceReviewRules.MayReview(Persona.Engineer));
        Assert.False(EquivalenceReviewRules.MayReview(Persona.Observer));
        Assert.NotNull(EquivalenceReviewRules.ValidateReason(""));
        Assert.Null(EquivalenceReviewRules.ValidateReason("Spring MVC shape; data and session effects match"));
    }

    // ── standing overrides ──────────────────────────────────────────────

    private static WorkflowGrant Grant(string action = "all") =>
        new(Guid.Parse("99999999-9999-9999-9999-999999999999"), action, "client demo on Friday", "Admin A", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(24));

    [Fact]
    public void A_standing_override_lets_an_Engineers_out_of_order_step_through_citing_the_grant()
    {
        var s = Enforced(Wave1Built());
        var refusal = Decide(s, new GuardRequest(WorkflowAction.GenerateScaffold, new[] { U(7) }));
        Assert.False(refusal.Allowed);

        var noGrant = WorkflowGuard.Resolve(refusal, true, true, null, Persona.Engineer);
        Assert.True(noGrant.Blocks);

        var granted = WorkflowGuard.Resolve(refusal, true, true, null, Persona.Engineer, new[] { Grant() });
        Assert.True(granted.Allowed);
        Assert.True(granted.Overridden);
        Assert.Equal(Grant().Id, granted.GrantId);
        Assert.Equal("client demo on Friday", granted.OverrideReason);

        // a grant for one action does not cover another
        Assert.True(WorkflowGuard.Resolve(refusal, true, true, null, Persona.Engineer, new[] { Grant(nameof(WorkflowAction.StartAssembly)) }).Blocks);
        Assert.True(WorkflowGuard.Resolve(refusal, true, true, null, Persona.Engineer, new[] { Grant(nameof(WorkflowAction.GenerateScaffold)) }).Allowed);
        // an Engineer's own override reason without a grant is still refused (Admin only)
        Assert.Equal(403, WorkflowGuard.Resolve(refusal, true, true, "please", Persona.Engineer).StatusCode);
        // with a grant, the Engineer's reason does not turn it into a 403
        Assert.True(WorkflowGuard.Resolve(refusal, true, true, "please", Persona.Engineer, new[] { Grant() }).Allowed);
    }

    [Theory]
    [InlineData(null, "all")]
    [InlineData("everything", "all")]
    [InlineData("wave runs", "StartWorkRun")]
    [InlineData("run_wave", "StartWorkRun")]
    [InlineData("code generation", "GenerateScaffold")]
    [InlineData("assembly", "StartAssembly")]
    [InlineData("specs", "specs")]
    [InlineData("plan", "plan")]
    [InlineData("coffee", null)]
    public void Grant_actions_are_normalised(string? raw, string? expected) =>
        Assert.Equal(expected, WorkflowGrants.NormaliseAction(raw));

    [Fact]
    public void Grants_cover_their_actions_and_expire_or_are_revoked()
    {
        Assert.True(WorkflowGrants.Covers("all", WorkflowAction.StartAssembly));
        Assert.True(WorkflowGrants.Covers("specs", WorkflowAction.BulkExtract));
        Assert.True(WorkflowGrants.Covers("plan", WorkflowAction.ApprovePlan));
        Assert.False(WorkflowGrants.Covers("specs", WorkflowAction.GenerateScaffold));

        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var row = new WorkflowOverrideGrant { Action = "all", GrantedAt = now, ExpiresAt = now.AddHours(WorkflowGrants.DefaultHours) };
        Assert.True(WorkflowGrants.IsActive(row, now.AddHours(23)));
        Assert.False(WorkflowGrants.IsActive(row, now.AddHours(25)));
        row.RevokedAt = now.AddHours(1);
        Assert.False(WorkflowGrants.IsActive(row, now.AddHours(2)));
        Assert.Equal(24, WorkflowGrants.DefaultHours);
    }

    private sealed class RecordingAudit : IAuditLogger
    {
        public readonly List<(string Event, string? Persona, JsonElement Payload)> Rows = new();

        public Task LogAsync(string eventType, string targetType, Guid? targetId, DevPersonaContext? actor, object? payload = null,
            HttpContext? httpContext = null, CancellationToken ct = default)
        {
            Rows.Add((eventType, actor?.Persona.ToString(), JsonSerializer.SerializeToElement(payload)));
            return Task.CompletedTask;
        }
    }

    private static WorkflowGuard Guard() =>
        new(null!, new ProjectWorkflowService(new ConfigurationBuilder().Build()), NullLogger<WorkflowGuard>.Instance);

    private static DevPersonaContext As(Persona p) => new() { Persona = p, DisplayName = $"{p} person" };

    [Fact]
    public async Task Each_use_of_a_grant_is_audited_as_an_override_citing_the_grant()
    {
        var s = Enforced(Wave1Built()) with { Grants = new[] { Grant() } };
        var audit = new RecordingAudit();
        var d = await Guard().ApplyAsync(Corpus, s, new GuardRequest(WorkflowAction.StartAssembly, WaveId: Wave3), As(Persona.Engineer), audit, CancellationToken.None);
        Assert.True(d.Allowed);
        var row = Assert.Single(audit.Rows);
        Assert.Equal(WorkflowGuard.OverrideEvent, row.Event);
        Assert.Equal("Engineer", row.Persona);
        Assert.Equal(Grant().Id.ToString(), row.Payload.GetProperty("grantId").GetString());
        Assert.Equal("Admin A", row.Payload.GetProperty("grantedBy").GetString());
        Assert.True(row.Payload.GetProperty("viaGrant").GetBoolean());
        Assert.Equal("client demo on Friday", row.Payload.GetProperty("reason").GetString());

        // without the grant (revoked or expired: the loader leaves it out) the same step is refused
        var refusedAudit = new RecordingAudit();
        var refused = await Guard().ApplyAsync(Corpus, s with { Grants = Array.Empty<WorkflowGrant>() },
            new GuardRequest(WorkflowAction.StartAssembly, WaveId: Wave3), As(Persona.Engineer), refusedAudit, CancellationToken.None);
        Assert.True(refused.Blocks);
        Assert.Equal(WorkflowGuard.RefusedEvent, Assert.Single(refusedAudit.Rows).Event);
    }

    [Fact]
    public async Task Granting_and_revoking_are_Admin_only()
    {
        var svc = new WorkflowRecordsService();
        var (grant, error) = await svc.GrantAsync(null!, Corpus, "all", "demo", 24, As(Persona.Engineer), new RecordingAudit(), null, CancellationToken.None);
        Assert.Null(grant);
        Assert.Equal(403, error!.Status);
        var (_, revokeError) = await svc.RevokeAsync(null!, Corpus, null, As(Persona.Sme), new RecordingAudit(), null, CancellationToken.None);
        Assert.Equal(403, revokeError!.Status);
        var (_, bad) = await svc.GrantAsync(null!, Corpus, "coffee", "demo", 24, As(Persona.Admin), new RecordingAudit(), null, CancellationToken.None);
        Assert.Equal("workflow.grant_invalid", bad!.Code);
        var (_, tooLong) = await svc.GrantAsync(null!, Corpus, "all", "demo", 24 * 30, As(Persona.Admin), new RecordingAudit(), null, CancellationToken.None);
        Assert.Contains("1 to 168 hours", tooLong!.Message);
        var (_, noReason) = await svc.GrantAsync(null!, Corpus, "all", " ", 24, As(Persona.Admin), new RecordingAudit(), null, CancellationToken.None);
        Assert.Contains("reason", noReason!.Message);
        var (_, review) = await svc.ReviewEquivalenceAsync(null!, Corpus, new[] { "X" }, "accepted", "fine", As(Persona.Engineer), new RecordingAudit(), null, CancellationToken.None);
        Assert.Equal(403, review!.Status);
    }

    [Fact]
    public void The_workflow_shows_its_active_grants()
    {
        var wf = Derive(Wave1Built() with { Grants = new[] { Grant() } });
        Assert.Single(wf.ActiveGrants!);
        var payload = JsonSerializer.SerializeToElement(CopilotToolRegistry.ModelPayload(wf));
        Assert.Equal("every out-of-order step", payload.GetProperty("activeGrants")[0].GetProperty("covers").GetString());
        Assert.Equal(2, payload.GetProperty("wave").GetProperty("Number").GetInt32());
    }

    // ── narration ───────────────────────────────────────────────────────

    [Fact]
    public void A_wave_passing_Verify_is_narrated_with_the_next_step_as_the_chip()
    {
        var before = Derive(Wave1Built(differs: 2));
        var after = Derive(Wave1Built(differs: 2, review: "accepted"));
        var change = WorkflowNarration.Compare(before, after);
        Assert.NotNull(change);
        Assert.Equal("Wave 1 passed Verify, so wave 2 is unlocked.", change!.Sentences[0]);
        Assert.Contains("Next: **Run wave 2**", change.Markdown);
        Assert.Equal("Run wave 2", change.Chip.Intent);
        Assert.Equal("Run wave 2", change.Chip.Label);
    }

    [Fact]
    public void A_gate_met_in_the_same_wave_is_narrated_and_nothing_is_said_when_nothing_changed()
    {
        var before = Derive(Planned() with { Units = new[] { Signed(1), Signed(2), Signed(3), new WorkflowUnit(U(4), "u4", "IN_REVIEW", false) } });
        var after = Derive(Planned() with { Units = new[] { Signed(1), Signed(2), Signed(3), Signed(4) } });
        var change = WorkflowNarration.Compare(before, after);
        Assert.NotNull(change);
        Assert.StartsWith("The Specify gate is met for wave 1:", change!.Sentences[0]);
        Assert.Equal(after.NextAction.Sentence, change.Chip.Intent);
        Assert.InRange(change.Sentences.Count, 1, 2);

        Assert.Null(WorkflowNarration.Compare(after, after));
        Assert.Null(WorkflowNarration.Compare(null, after));
    }

    [Fact]
    public void Every_wave_verified_and_a_lost_gate_are_narrated()
    {
        var lastOpen = Planned() with
        {
            Units = Enumerable.Range(1, 7).Select(n => Green(n)).ToList(),
            Assemblies = new[] { Assembly(Wave1), Assembly(Wave2) },
        };
        var allDone = lastOpen with { Assemblies = new[] { Assembly(Wave1), Assembly(Wave2), Assembly(Wave3) } };
        var change = WorkflowNarration.Compare(Derive(lastOpen), Derive(allDone));
        Assert.Equal("Wave 3 passed Verify, so every wave of the plan is now verified.", change!.Sentences[0]);

        // a failing build in the current wave: the Build gate is no longer met
        var built = Planned() with { Units = Enumerable.Range(1, 4).Select(n => Green(n)).ToList() };
        var broken = Planned() with { Units = new[] { Green(1), Green(2), new WorkflowUnit(U(3), "u3", "SIGNED", true, "FAILED"), new WorkflowUnit(U(4), "u4", "SIGNED", true, "FAILED") } };
        var lost = WorkflowNarration.Compare(Derive(built), Derive(broken));
        Assert.NotNull(lost);
        Assert.Contains(lost!.Sentences, x => x.StartsWith("The Build gate for wave 1 is no longer met"));
    }

    [Fact]
    public void A_finished_runs_summary_ends_with_the_workflows_next_step()
    {
        var wf = Derive(Planned() with { Units = new[] { Signed(1) } });
        Assert.Equal("Next for the workflow (Specify, wave 1): **Run wave 1**.", WorkflowNarration.NextStepLine(wf));
    }

    // ── the copilot tools and the mock brain ────────────────────────────

    [Theory]
    [InlineData("review_equivalence", new[] { Persona.Sme, Persona.Admin })]
    [InlineData("grant_workflow_override", new[] { Persona.Admin })]
    [InlineData("revoke_workflow_override", new[] { Persona.Admin })]
    public void The_W3_writes_are_mutating_tools_with_their_personas(string name, Persona[] personas)
    {
        var tool = new CopilotToolRegistry().Find(name);
        Assert.NotNull(tool);
        Assert.True(tool!.Mutating);
        Assert.NotNull(tool.Describe);
        Assert.Equal(personas.OrderBy(p => p), tool.AllowedPersonas.OrderBy(p => p));
    }

    private static JsonElement Input(string sentence, string tool)
    {
        var routed = MockCopilotBrain.RouteOrNull(sentence);
        Assert.True(routed is not null, sentence);
        Assert.Equal(tool, routed!.Value.Tool);
        return JsonSerializer.SerializeToElement(routed.Value.Input);
    }

    [Fact]
    public void The_mock_brain_routes_the_W3_sentences()
    {
        var next = Input("Run the next wave", "run_wave");
        Assert.Equal(JsonValueKind.Null, next.GetProperty("wave").ValueKind);
        Assert.False(next.GetProperty("allWaves").GetBoolean());

        var accept = Input("Accept the equivalence differences for `UserController.login` because Spring MVC shape; data and session effects match", "review_equivalence");
        Assert.Equal(new[] { "UserController.login" }, accept.GetProperty("units").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("accepted", accept.GetProperty("verdict").GetString());
        Assert.Equal("Spring MVC shape; data and session effects match", accept.GetProperty("reason").GetString());

        var fix = Input("Mark the equivalence differences for `Login` as must fix because the session is not cleared", "review_equivalence");
        Assert.Equal("must_fix", fix.GetProperty("verdict").GetString());
        Assert.Equal(new[] { "Login" }, fix.GetProperty("units").EnumerateArray().Select(e => e.GetString()));

        var grant = Input("Grant an override for 24 hours because the client demo is on Friday", "grant_workflow_override");
        Assert.Equal(24, grant.GetProperty("hours").GetInt32());
        Assert.Equal("all", grant.GetProperty("action").GetString());
        Assert.Equal("the client demo is on Friday", grant.GetProperty("reason").GetString());

        var scoped = Input("Grant a standing override for wave runs for 2 days because the steering committee asked", "grant_workflow_override");
        Assert.Equal(48, scoped.GetProperty("hours").GetInt32());
        Assert.Equal("wave runs", scoped.GetProperty("action").GetString());

        Input("Revoke the override", "revoke_workflow_override");
        Input("revoke the standing overrides", "revoke_workflow_override");

        // the W2 override clause still works, and "accept the risk" is still a quality decision
        Assert.Equal("the client demo needs it on Friday",
            Input("Run wave 2, override: the client demo needs it on Friday", "run_wave").GetProperty("overrideReason").GetString());
        Input("Cancel the wave run, override: wrong wave", "control_work_run");
        Input("Accept the risk of RUFF-B904 in service.py for `X` because it is test code", "accept_quality_risk");
    }

    [Fact]
    public void The_frontend_review_sentences_route_to_the_review_tool()
    {
        // the sentences EquivalenceReviewAction.tsx sends
        Input("Accept the equivalence differences for `u2` because redirects differ only in shape", "review_equivalence");
        Input("Mark the equivalence differences for `u2` as must fix because the totals differ", "review_equivalence");
    }
}
