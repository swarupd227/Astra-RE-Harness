using System.Text.Json;
using Astra.Api.Conversations;
using Astra.Api.Workflow;

namespace Astra.Api.Copilot;

/// <summary>
/// The guided project workflow: which phase the project is in, each phase's gate with the numbers behind it, whether the
/// project was run outside the workflow, and the single next action (<see cref="ProjectWorkflowDeriver"/>). Read-only.
/// </summary>
public sealed partial class CopilotToolRegistry
{
    private void RegisterWorkflowTools()
    {
        _tools.Add(new CopilotTool
        {
            Name = "get_workflow",
            Agent = "programme",
            Description = "The project's guided workflow: phases 0–7 (Intake, Understand, Assess & decide, Plan, then per wave Specify, Build, Verify, then Close), each phase's state (not_started, in_progress, done, blocked), its gate as plain text with met/unmet and the numbers behind it, whether the project was run outside the workflow (and why), and the ONE next action as a sentence plus the tool it maps to. Use for 'what's next for this project', 'show the workflow', 'which phase are we in', 'what's blocking us'. Suggest the next action's sentence as the chip.",
            InputSchema = Obj(("corpusId", Str("Programme id or name. Optional in a programme thread."))),
            Execute = GetWorkflowAsync,
        });
    }

    private static async Task<ToolResult> GetWorkflowAsync(JsonElement input, ToolContext ctx)
    {
        var corpus = await ResolveCorpusAsync(input, ctx);
        if (corpus is null) return ToolResult.Failure("corpus.not_found", "Which programme? Name it, or ask from its thread.");
        var wf = await ctx.Services.GetRequiredService<ProjectWorkflowService>().GetAsync(ctx.Db, corpus.Id, ctx.Ct);
        if (wf is null) return ToolResult.Failure("corpus.not_found", $"{corpus.Name} was not found.");
        return new ToolResult(true, ModelPayload(wf), wf.Summary, new[] { WorkflowArtifact(wf) });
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
