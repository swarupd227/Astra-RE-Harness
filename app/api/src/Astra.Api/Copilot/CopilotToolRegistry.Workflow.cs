using System.Text.Json;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Conversations;
using Astra.Api.Llm.Dependency;
using Astra.Api.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Copilot;

/// <summary>
/// The guided project workflow: which phase the project is in, each phase's gate with the numbers behind it, whether the
/// project was run outside the workflow, and the single next action (<see cref="ProjectWorkflowDeriver"/>) — plus the
/// workflow's own writes (W2): the Admin's decision, plan approval and deferring code units, each behind a Confirm card.
/// The guarded tools accept an Admin's <c>overrideReason</c>, shown on their Confirm card.
/// </summary>
public sealed partial class CopilotToolRegistry
{
    /// <summary>The tools the workflow guard orders; each accepts <c>overrideReason</c> (Admin only, audited).</summary>
    public static readonly IReadOnlySet<string> GuardedTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "extract_spec", "generate_scaffold", "run_wave", "extract_many", "generate_many", "assemble_module",
        "generate_migration_plan", "approve_migration_plan", "generate_closing_report",
    };

    private void RegisterWorkflowTools()
    {
        _tools.Add(new CopilotTool
        {
            Name = "get_workflow",
            Agent = "programme",
            Description = "The project's guided workflow: phases 0–7 (Intake, Understand, Assess & decide, Plan, then per wave Specify, Build, Verify, then Close), each phase's state (not_started, in_progress, done, blocked), its gate as plain text with met/unmet and the numbers behind it (for Verify also the current wave's acceptance results from requirements and its equivalence coverage), whether the project was run outside the workflow (and why), the recorded decision, overrides and deferred code units, and the ONE next action as a sentence plus the tool it maps to. Use for 'what's next for this project', 'show the workflow', 'which phase are we in', 'what's blocking us'. Suggest the next action's sentence as the chip.",
            InputSchema = Obj(("corpusId", Str("Programme id or name. Optional in a programme thread."))),
            Execute = GetWorkflowAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "record_project_decision",
            Agent = "planning",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Admin },
            Description = "Record the project's phase-2 decision (the Assess & decide gate): the target stack (java-spring, dotnet10, dotnet8, react-python …), the mode (canonical, or faithful 1:1 to .NET 10), the scope (modules as path prefixes, or a list of code units; neither = the whole project), whether pattern templates are used, and a rationale. Supersedes the previous decision (kept in the history) and sets the project's target stack. Use for 'Decide: migrate this project to Java Spring, modules application/model'. Admin only.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("targetStack", Str("Target stack id or phrase ('Java Spring', '.NET 10'); 'default' = the language's default.")),
                ("mode", Enum("canonical", "faithful")),
                ("modules", Arr("Path prefixes in scope, e.g. application/model/. Optional.")),
                ("units", Arr("Code unit names or ids in scope (instead of modules). Optional.")),
                ("useTemplates", Bool("Use one pattern template per multi-member pattern. Default false.")),
                ("rationale", Str("Why this decision. Optional."))),
            Describe = DescribeDecisionAsync,
            Execute = RecordDecisionAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "approve_migration_plan",
            Agent = "planning",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Admin },
            Description = "Approve the programme's draft migration plan (the Plan gate): its waves become the order specs are drafted and code is built in, and any previously approved plan for the same source version is archived. Defaults to the latest draft. Use for 'approve the migration plan'. Admin only.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("planId", Str("Plan id. Optional: the latest draft."))),
            Describe = async (input, ctx) =>
            {
                var corpus = await ResolveCorpusAsync(input, ctx);
                var plan = corpus is null ? null : await DraftPlanAsync(input, ctx, corpus.Id);
                return plan is null
                    ? $"approve the migration plan of {corpus?.Name ?? "this programme"} (no draft found — it will report that)"
                    : $"approve the {plan.TotalWaves}-wave migration plan ({plan.StrategyName}, {plan.TotalRoutines} code units, drafted {plan.CreatedAt:yyyy-MM-dd}) for {corpus!.Name}; an earlier approved plan for the same source is archived";
            },
            Execute = ApprovePlanAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "defer_units",
            Agent = "spec",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Sme, Persona.Admin },
            Description = "Defer code units out of the current wave's Specify gate with a reason (the gate counts them as resolved: signed or deferred). Use for 'defer `X` and `Y` because …'. SME or Admin.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("units", Arr("Code unit names or ids.")),
                ("reason", Str("Why they leave the wave (required)."))),
            Describe = async (input, ctx) =>
            {
                var corpus = await ResolveCorpusAsync(input, ctx);
                var units = ReadArray(input, "units");
                return $"defer {(units.Count == 0 ? "the named code units" : string.Join(", ", units.Take(10).Select(u => $"`{u}`")) + (units.Count > 10 ? $" (+{units.Count - 10})" : ""))} in {corpus?.Name ?? "this programme"} out of the Specify gate — reason: \"{Read(input, "reason") ?? "(none given: it will be refused)"}\"";
            },
            Execute = DeferUnitsAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "review_equivalence",
            Agent = "validation",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Sme, Persona.Admin },
            Description = "Review code units' equivalence differences (the Verify gate's 'equivalence differences reviewed'): for each unit whose latest equivalence run FAILED, record either an accepted deviation (the difference is acceptable modernisation, e.g. 'Spring MVC shape; data and session effects match') or must_fix, with a reason. A unit whose latest run did not fail is reported, not reviewed. A newer failing run needs a new review. Use for 'accept the equivalence differences for `X` because …', 'mark the equivalence differences for `X` as must fix because …'. SME or Admin.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("units", Arr("Code unit names or ids.")),
                ("verdict", Enum("accepted", "must_fix")),
                ("reason", Str("Why (required)."))),
            Describe = async (input, ctx) =>
            {
                var corpus = await ResolveCorpusAsync(input, ctx);
                var units = ReadArray(input, "units");
                var verdict = EquivalenceReviewRules.NormaliseVerdict(Read(input, "verdict"));
                var names = units.Count == 0 ? "the named code units" : string.Join(", ", units.Take(10).Select(u => $"`{u}`")) + (units.Count > 10 ? $" (+{units.Count - 10})" : "");
                return $"record the equivalence differences of {names} in {corpus?.Name ?? "this programme"} as "
                    + (verdict == EquivalenceReviewRules.MustFix ? "must fix (the wave cannot pass Verify until they are fixed)" : verdict is null ? $"'{Read(input, "verdict")}' (not a verdict: it will be refused)" : "an accepted deviation (counts as reviewed in the Verify gate)")
                    + $", as {ctx.Actor.DisplayName} — reason: \"{Read(input, "reason") ?? "(none given: it will be refused)"}\"";
            },
            Execute = ReviewEquivalenceAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "grant_workflow_override",
            Agent = "programme",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Admin },
            Description = "Grant a standing override on the project's guided workflow: for a number of hours (default 24, at most 168) out-of-order steps of one kind — all, specs, plan, wave runs (work runs), code generation or assembly — go ahead for whoever may run them (so an Engineer's build steps, which an Admin cannot run, can be let through), and each use writes a workflow.override audit row citing this grant. Needs a reason. Use for 'grant an override for 24 hours because …', 'let the engineers run wave 3 out of order for 8 hours because …'. Admin only.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("action", Str("all (default), specs, plan, wave runs, code generation or assembly.")),
                ("hours", Int("How long it lasts. Default 24, at most 168.")),
                ("reason", Str("Why (required)."))),
            Describe = async (input, ctx) =>
            {
                var corpus = await ResolveCorpusAsync(input, ctx);
                var action = WorkflowGrants.NormaliseAction(Read(input, "action"));
                var hours = ReadInt(input, "hours") ?? WorkflowGrants.DefaultHours;
                return $"grant a standing override on {corpus?.Name ?? "this programme"} for {(action is null ? $"'{Read(input, "action")}' (not a step the workflow orders: it will be refused)" : WorkflowGrants.Describe(action))} for {hours} hour{(hours == 1 ? "" : "s")}, as {ctx.Actor.DisplayName} — reason: \"{Read(input, "reason") ?? "(none given: it will be refused)"}\". "
                    + "While it lasts, those steps go ahead out of order for whoever may run them, and each use is audited citing this grant.";
            },
            Execute = GrantOverrideAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "revoke_workflow_override",
            Agent = "programme",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Admin },
            Description = "Revoke the project's standing workflow override(s): one by id, or every active one. From then on out-of-order steps are refused again on an enforced project. Use for 'revoke the override'. Admin only.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("grantId", Str("Grant id. Optional: every active grant."))),
            Describe = async (input, ctx) =>
            {
                var corpus = await ResolveCorpusAsync(input, ctx);
                if (corpus is null) return "revoke the standing workflow override (name the programme first)";
                var now = DateTimeOffset.UtcNow;
                var active = await ctx.Db.WorkflowOverrideGrants.AsNoTracking()
                    .Where(g => g.CorpusId == corpus.Id && g.RevokedAt == null && g.ExpiresAt > now).ToListAsync(ctx.Ct);
                if (Read(input, "grantId") is { Length: > 0 } raw && Guid.TryParse(raw, out var id)) active = active.Where(g => g.Id == id).ToList();
                return active.Count == 0
                    ? $"revoke the standing workflow override on {corpus.Name} (none is active: it will report that)"
                    : $"revoke {active.Count} standing override(s) on {corpus.Name}: " + string.Join("; ", active.Select(g => $"{WorkflowGrants.Describe(g.Action)} until {g.ExpiresAt:yyyy-MM-dd HH:mm} UTC, granted by {g.GrantedBy} (\"{g.Reason}\")"))
                        + ". Out-of-order steps are refused again from then on.";
            },
            Execute = RevokeOverrideAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "generate_closing_report",
            Agent = "programme",
            Mutating = true,
            AllowedPersonas = new[] { Persona.Admin },
            Description = "Generate the project's closing report (the Close phase) and store it as the next version: built from the platform's records without a model — repository facts, scope and decision, per-wave results (specs signed or deferred, compile, test pack, equivalence same/differ/could-not-compare/reviewed, acceptance per requirement, assembled applications), overrides and deviations with reasons, the model cost the ledger can attribute, and what is not done; unmeasured items say 'not measured'. Downloadable as Markdown, HTML, PDF and an evidence pack zip. The Close gate is met when every wave is verified and the latest report matches the project's current data; a report generated before that is interim and needs an override. Use for 'generate the closing report', 'close the project'. Admin only.",
            InputSchema = Obj(("corpusId", Str("Programme id or name. Optional in a programme thread."))),
            Describe = DescribeClosingReportAsync,
            Execute = GenerateClosingReportAsync,
        });
        _tools.Add(new CopilotTool
        {
            Name = "get_closing_report",
            Agent = "programme",
            Description = "Read the project's stored closing report: its version, whether it is complete or interim, whether it still matches the project's data (out of date otherwise), the per-wave results, what is not done, the cost statement and the download links. Use for 'show the closing report', 'is the closing report current', 'download the evidence pack'.",
            InputSchema = Obj(
                ("corpusId", Str("Programme id or name. Optional in a programme thread.")),
                ("version", Int("A specific version. Default: the latest."))),
            Execute = GetClosingReportAsync,
        });
    }

    private static async Task<string> DescribeClosingReportAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return "generate the closing report (name the programme first)";
        var wf = await ctx.Services.GetRequiredService<ProjectWorkflowService>().GetAsync(ctx.Db, corpus.Id, ctx.Ct);
        var next = (await ctx.Db.ClosingReports.AsNoTracking().Where(r => r.CorpusId == corpus.Id)
            .OrderByDescending(r => r.Version).Select(r => (int?)r.Version).FirstOrDefaultAsync(ctx.Ct) ?? 0) + 1;
        var verified = wf?.Waves.Count(w => w.Verified) ?? 0;
        var waves = wf?.Waves.Count ?? 0;
        var state = waves > 0 && verified == waves
            ? $"every wave is verified ({verified} of {waves}), so this report closes the project"
            : waves == 0 ? "there is no approved plan, so the report is interim and does not close the project"
            : $"{verified} of {waves} waves verified, so the report is interim and does not close the project";
        return $"generate closing report version {next} for {corpus.Name} from the project's records (no model calls) and store it, as {ctx.Actor.DisplayName}: {state}";
    }

    private static async Task<ToolResult> GenerateClosingReportAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return NoCorpus(input);
        var narrator = ctx.Services.GetRequiredService<WorkflowNarrator>();
        var before = await narrator.CaptureAsync(corpus.Id, ctx.Ct);
        try
        {
            var (stored, error) = await ctx.Services.GetRequiredService<ClosingReportService>().GenerateAsync(
                ctx.Db, corpus.Id, ctx.Actor, ctx.Services.GetRequiredService<IAuditLogger>(), null, OverrideReasonOf(input), ctx.Ct);
            if (error is not null) return ToolResult.Failure(error.Code, error.Message);
            narrator.NarrateAfter(corpus.Id, before);
            return ClosingResult(stored!, $"generated closing report version {stored!.Record.Version} for {corpus.Name} ({(stored.Record.Complete ? "complete" : "interim")})");
        }
        catch (WorkflowRefusedException refused)
        {
            return WorkflowRefusal(refused.Decision);
        }
    }

    private static async Task<ToolResult> GetClosingReportAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return NoCorpus(input);
        var version = ReadInt(input, "version");
        var stored = await ctx.Services.GetRequiredService<ClosingReportService>().GetAsync(ctx.Db, corpus.Id, version, ctx.Ct);
        if (stored is null)
            return ToolResult.Failure("closing_report.none",
                $"{corpus.Name} has no closing report{(version is { } v ? $" version {v}" : "")} yet. An Admin generates it with \"{ProjectWorkflowDeriver.GenerateClosingSentence}\".");
        return ClosingResult(stored, $"read closing report version {stored.Record.Version} of {corpus.Name}{(stored.Current ? "" : " (out of date)")}");
    }

    private static ToolResult ClosingResult(StoredClosingReport stored, string summary) =>
        new(true, ClosingReportCards.ModelPayload(stored), summary,
            new[] { ToolResult.Artifact("closingReport", stored.Record.CorpusId.ToString(), ClosingReportCards.From(stored)) });

    private static async Task<ToolResult> ReviewEquivalenceAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return NoCorpus(input);
        var (outcomes, error) = await ctx.Services.GetRequiredService<WorkflowRecordsService>().ReviewEquivalenceAsync(
            ctx.Db, corpus.Id, ReadArray(input, "units"), Read(input, "verdict"), Read(input, "reason"), ctx.Actor,
            ctx.Services.GetRequiredService<IAuditLogger>(), null, ctx.Ct);
        if (error is not null) return ToolResult.Failure(error.Code, error.Message, outcomes.Count > 0 ? outcomes : null);
        var wf = await ctx.Services.GetRequiredService<ProjectWorkflowService>().GetAsync(ctx.Db, corpus.Id, ctx.Ct);
        var reviewed = outcomes.Where(o => o.Outcome != "skipped").ToList();
        return new ToolResult(true,
            new { reviewed = reviewed.Select(o => new { o.Name, verdict = o.Outcome }), skipped = outcomes.Where(o => o.Outcome == "skipped").Select(o => new { o.Name, o.Reason }), reason = Read(input, "reason"), workflow = wf is null ? null : ModelPayload(wf) },
            $"recorded {reviewed.Count} equivalence review(s) in {corpus.Name} as {(reviewed.FirstOrDefault()?.Outcome == EquivalenceReviewRules.MustFix ? "must fix" : "accepted deviations")}",
            wf is null ? null : new[] { WorkflowArtifact(wf) });
    }

    private static async Task<ToolResult> GrantOverrideAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return NoCorpus(input);
        var (grant, error) = await ctx.Services.GetRequiredService<WorkflowRecordsService>().GrantAsync(
            ctx.Db, corpus.Id, Read(input, "action"), Read(input, "reason"), ReadInt(input, "hours"), ctx.Actor,
            ctx.Services.GetRequiredService<IAuditLogger>(), null, ctx.Ct);
        if (error is not null) return ToolResult.Failure(error.Code, error.Message);
        var wf = await ctx.Services.GetRequiredService<ProjectWorkflowService>().GetAsync(ctx.Db, corpus.Id, ctx.Ct);
        return new ToolResult(true,
            new { grant = WorkflowGrants.ToGrant(grant!), covers = WorkflowGrants.Describe(grant!.Action), workflow = wf is null ? null : ModelPayload(wf) },
            $"granted a standing override on {corpus.Name} for {WorkflowGrants.Describe(grant.Action)} until {grant.ExpiresAt:yyyy-MM-dd HH:mm} UTC",
            wf is null ? null : new[] { WorkflowArtifact(wf) });
    }

    private static async Task<ToolResult> RevokeOverrideAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return NoCorpus(input);
        Guid? id = Read(input, "grantId") is { Length: > 0 } raw && Guid.TryParse(raw, out var g) ? g : null;
        var (revoked, error) = await ctx.Services.GetRequiredService<WorkflowRecordsService>().RevokeAsync(
            ctx.Db, corpus.Id, id, ctx.Actor, ctx.Services.GetRequiredService<IAuditLogger>(), null, ctx.Ct);
        if (error is not null) return ToolResult.Failure(error.Code, error.Message);
        var wf = await ctx.Services.GetRequiredService<ProjectWorkflowService>().GetAsync(ctx.Db, corpus.Id, ctx.Ct);
        return new ToolResult(true,
            new { revoked = revoked.Select(WorkflowGrants.ToGrant), workflow = wf is null ? null : ModelPayload(wf) },
            $"revoked {revoked.Count} standing override(s) on {corpus.Name}",
            wf is null ? null : new[] { WorkflowArtifact(wf) });
    }

    /// <summary>
    /// Every guarded tool accepts <c>overrideReason</c>, and its Confirm card says so. Applied after all tools are
    /// registered, so the guarded set is declared once (<see cref="GuardedTools"/>).
    /// </summary>
    private void ApplyWorkflowOverrideArguments()
    {
        for (var i = 0; i < _tools.Count; i++)
        {
            var t = _tools[i];
            if (!GuardedTools.Contains(t.Name)) continue;
            if (t.InputSchema is Dictionary<string, object?> schema && schema.TryGetValue("properties", out var p) && p is Dictionary<string, object> props)
                props["overrideReason"] = Str("Admin only: the reason to run this out of the guided workflow's order. Audited. Omit unless the user gave one.");
            var describe = t.Describe;
            _tools[i] = new CopilotTool
            {
                Name = t.Name,
                Description = t.Description + " If the workflow refuses it (out of order), say why and offer its next step; an Admin may give overrideReason to run it anyway.",
                InputSchema = t.InputSchema,
                Agent = t.Agent,
                AllowedPersonas = t.AllowedPersonas,
                Mutating = t.Mutating,
                Describe = async (input, ctx) =>
                    WithOverrideNote(describe is not null ? await describe(input, ctx) : $"run {t.Name}", input),
                Execute = t.Execute,
            };
        }
    }

    /// <summary>The Confirm card's sentence, with the override and its reason when one is given.</summary>
    public static string WithOverrideNote(string sentence, JsonElement input) =>
        OverrideReasonOf(input) is { } reason
            ? $"{sentence} — overriding the guided workflow (Admin only, audited), reason: \"{reason}\""
            : sentence;

    internal static string? OverrideReasonOf(JsonElement input) => WorkflowOverrides.Normalise(Read(input, "overrideReason"));

    /// <summary>A blocked step as a tool failure: the guard's reason and the next step, never hidden.</summary>
    public static ToolResult WorkflowRefusal(GuardDecision d) =>
        ToolResult.Failure(d.StatusCode == StatusCodes.Status403Forbidden ? WorkflowGuard.OverrideAdminOnly : WorkflowGuard.OutOfOrder,
            d.Message,
            new
            {
                code = d.GateCode ?? d.Code,
                phase = d.Phase,
                nextStep = d.NextStep is { } n ? new { sentence = n.Sentence, tool = n.Tool } : null,
                note = "The guided workflow refused this step on this project. Tell the user the reason and offer the next step's sentence as the chip; an Admin may run it anyway with overrideReason.",
            });

    private static async Task<ToolResult> GetWorkflowAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return ToolResult.Failure("corpus.not_found", "Which programme? Name it, or ask from its thread.");
        var wf = await ctx.Services.GetRequiredService<ProjectWorkflowService>().GetAsync(ctx.Db, corpus.Id, ctx.Ct);
        if (wf is null) return ToolResult.Failure("corpus.not_found", $"{corpus.Name} was not found.");
        return new ToolResult(true, ModelPayload(wf), wf.Summary, new[] { WorkflowArtifact(wf) });
    }

    private static DecisionInput DecisionInputOf(JsonElement input)
    {
        bool? templates = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("useTemplates", out var t)
            && t.ValueKind is JsonValueKind.True or JsonValueKind.False ? t.GetBoolean() : null;
        return new DecisionInput(Read(input, "targetStack"), Read(input, "mode"), ReadArray(input, "modules"), ReadArray(input, "units"),
            templates, Read(input, "rationale"));
    }

    private static async Task<string> DescribeDecisionAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        var name = corpus?.Name ?? "this programme";
        var settings = Artefacts.ProjectSettings.Parse(corpus?.SettingsJson);
        var fallback = settings.TargetStack;
        if (fallback is null && corpus?.LatestVersionId is { } vid)
            fallback = Llm.TargetStacks.DefaultFor(await (
                from s in ctx.Db.Subroutines.AsNoTracking()
                join f in ctx.Db.SourceFiles.AsNoTracking() on s.SourceFileId equals f.Id
                where f.SourceVersionId == vid
                group s by s.SourceLanguage into g
                orderby g.Count() descending
                select g.Key).FirstOrDefaultAsync(ctx.Ct));
        var (d, errors) = ProjectDecisionRules.Validate(DecisionInputOf(input), fallback);
        if (d is null) return $"record the decision for {name} (it will be refused: {string.Join("; ", errors)})";
        var previous = corpus is null ? 0 : await ctx.Db.ProjectDecisions.AsNoTracking()
            .Where(x => x.CorpusId == corpus.Id && x.SupersededAt == null).Select(x => x.Version).FirstOrDefaultAsync(ctx.Ct);
        var scope = d.ScopeKind switch
        {
            "modules" => $"modules {string.Join(", ", d.Scope.Take(8))}{(d.Scope.Count > 8 ? $" (+{d.Scope.Count - 8})" : "")}",
            "units" => $"{d.Scope.Count} named code unit(s)",
            _ => "the whole project",
        };
        return $"record the decision for {name} as {ctx.Actor.DisplayName}: migrate to {d.TargetStack} ({(d.Mode == "faithful" ? "faithful 1:1" : "canonical")}), scope {scope}, pattern templates {(d.UseTemplates ? "yes" : "no")}"
            + (d.Rationale.Length > 0 ? $"; rationale: \"{d.Rationale}\"" : "")
            + $". This sets the project's target stack to {d.TargetStack}"
            + (previous > 0 ? $" and supersedes decision {previous} (kept in the history)." : ".");
    }

    private static async Task<ToolResult> RecordDecisionAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return NoCorpus(input);
        var (row, error) = await ctx.Services.GetRequiredService<ProjectDecisionService>().RecordAsync(
            ctx.Db, corpus.Id, DecisionInputOf(input), ctx.Actor, ctx.Services.GetRequiredService<IAuditLogger>(), null, ctx.Ct);
        if (error is not null) return ToolResult.Failure(error.Code, error.Message);
        var wf = await ctx.Services.GetRequiredService<ProjectWorkflowService>().GetAsync(ctx.Db, corpus.Id, ctx.Ct);
        var decision = ProjectWorkflowService.ToDecision(row!);
        return new ToolResult(true,
            new { decision, workflow = wf is null ? null : ModelPayload(wf) },
            $"recorded decision {decision.Version} for {corpus.Name}: {decision.Label}",
            wf is null ? null : new[] { WorkflowArtifact(wf) });
    }

    private static async Task<Persistence.Entities.MigrationPlan?> DraftPlanAsync(JsonElement input, ToolContext ctx, Guid corpusId)
    {
        var q = ctx.Db.MigrationPlans.AsNoTracking().Where(p => p.CorpusId == corpusId && p.Status == "draft" && p.ArchivedAt == null);
        if (Read(input, "planId") is { Length: > 0 } raw && Guid.TryParse(raw, out var id)) q = q.Where(p => p.Id == id);
        return await q.OrderByDescending(p => p.CreatedAt).FirstOrDefaultAsync(ctx.Ct);
    }

    private static async Task<ToolResult> ApprovePlanAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return NoCorpus(input);
        var draft = await DraftPlanAsync(input, ctx, corpus.Id);
        if (draft is null)
            return ToolResult.Failure("migration_plan.no_draft", $"{corpus.Name} has no draft migration plan to approve. Draft one first (\"Draft a migration plan\").");
        try
        {
            var plan = await ctx.Services.GetRequiredService<MigrationPlanner>().ApproveAsync(draft.Id, ctx.Actor, ctx.Ct, OverrideReasonOf(input));
            var (artifact, payload) = await ArtifactBuilders.PlanWavesAsync(ctx.Db, plan, ctx.Ct);
            return ToolResult.Success(payload, $"approved the {plan.TotalWaves}-wave plan for {corpus.Name}", artifact);
        }
        catch (WorkflowRefusedException refused)
        {
            return WorkflowRefusal(refused.Decision);
        }
        catch (InvalidOperationException ex)
        {
            return ToolResult.Failure("migration_plan.cannot_approve", ex.Message);
        }
    }

    private static async Task<ToolResult> DeferUnitsAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return NoCorpus(input);
        var (count, names, error) = await ctx.Services.GetRequiredService<ProjectDecisionService>().DeferAsync(
            ctx.Db, corpus.Id, ReadArray(input, "units"), Read(input, "reason"), ctx.Actor,
            ctx.Services.GetRequiredService<IAuditLogger>(), null, ctx.Ct);
        if (error is not null) return ToolResult.Failure(error.Code, error.Message);
        var wf = await ctx.Services.GetRequiredService<ProjectWorkflowService>().GetAsync(ctx.Db, corpus.Id, ctx.Ct);
        return new ToolResult(true,
            new { deferred = count, units = names, reason = Read(input, "reason"), workflow = wf is null ? null : ModelPayload(wf) },
            $"deferred {count} code unit(s) in {corpus.Name}",
            wf is null ? null : new[] { WorkflowArtifact(wf) });
    }

    /// <summary>What the model reads: the placement, the flags, each gate in one line, and the next action.</summary>
    public static object ModelPayload(ProjectWorkflow wf) => new
    {
        corpusId = wf.CorpusId,
        programme = wf.CorpusName,
        currentPhase = new { number = wf.CurrentPhase, key = wf.CurrentPhaseKey, title = wf.CurrentPhaseTitle, state = wf.CurrentState, gate = wf.CurrentGate },
        scope = wf.Scope.Label,
        wf.RunOutsideWorkflow,
        wf.OutsideReasons,
        wf.ThresholdPercent,
        enforced = wf.Enforce,
        decision = wf.Decision is { } d ? new { d.Version, d.Label, d.Rationale, d.DecidedBy, d.DecidedAt } : null,
        overrides = wf.OverrideCount,
        deferred = wf.DeferredCount,
        activeGrants = (wf.ActiveGrants ?? Array.Empty<WorkflowGrant>()).Select(g => new { g.Id, covers = WorkflowGrants.Describe(g.Action), g.Reason, g.GrantedBy, g.ExpiresAt }),
        outOfScope = wf.OutOfScopeCount,
        wave = wf.Wave is { } w ? new { w.Number, of = w.Of, w.Status, w.EquivalenceUnreviewed, w.EquivalenceMustFix, w.EquivalenceAccepted, w.UnreviewedUnits, w.MustFixUnits, w.Unlock } : null,
        contextCoverage = wf.ContextCoverage,
        verification = wf.Verification,
        phases = wf.Phases.Select(p => new
        {
            p.Number,
            p.Title,
            p.State,
            gateMet = p.Gate.Met,
            gate = p.Gate.Text,
            checks = p.Gate.Checks.Select(c => $"{(c.Met ? "met" : "unmet")}: {c.Label} — {c.Detail}{(c.Required ? "" : " (not gating)")}"),
        }),
        nextAction = new { wf.NextAction.Sentence, wf.NextAction.Tool, wf.NextAction.Route, wf.NextAction.Why },
        wf.Summary,
    };

    /// <summary>The <c>workflow</c> card: the stepper, the current gate and the one next action.</summary>
    public static ArtifactDto WorkflowArtifact(ProjectWorkflow wf) =>
        ToolResult.Artifact("workflow", wf.CorpusId.ToString(), wf);
}
