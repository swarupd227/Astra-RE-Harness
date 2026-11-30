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
        "generate_migration_plan", "approve_migration_plan",
    };

    private void RegisterWorkflowTools()
    {
        _tools.Add(new CopilotTool
        {
            Name = "get_workflow",
            Agent = "programme",
            Description = "The project's guided workflow: phases 0–7 (Intake, Understand, Assess & decide, Plan, then per wave Specify, Build, Verify, then Close), each phase's state (not_started, in_progress, done, blocked), its gate as plain text with met/unmet and the numbers behind it, whether the project was run outside the workflow (and why), the recorded decision, overrides and deferred code units, and the ONE next action as a sentence plus the tool it maps to. Use for 'what's next for this project', 'show the workflow', 'which phase are we in', 'what's blocking us'. Suggest the next action's sentence as the chip.",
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
