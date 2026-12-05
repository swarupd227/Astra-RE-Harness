using Astra.Api.Conversations;

namespace Astra.Api.Copilot;

/// <summary>
/// Who did the work, for the agent rail. Astra (the orchestrator) writes every chat reply, but the tools it called
/// belong to agents — a reply that ranked routines or approved a plan is the Planning agent's work. These pure rules
/// credit each tool call to its owning agent and say which agents have any action at all; an agent with no tool and
/// no tracked run has nothing to show and is left off the rail until it does.
/// </summary>
public static class AgentCredit
{
    /// <summary>The rail's fixed order.</summary>
    public static readonly string[] Roster =
        { "orchestrator", "discovery", "spec", "migration", "validation", "planning", "architecture", "data", "release", "programme" };

    /// <summary>One credited post: when, in which thread, and the reply text it came with.</summary>
    public sealed record Credit(DateTimeOffset At, Guid ConversationId, string Markdown);

    /// <summary>An orchestrator reply as stored: when, where, its text and its tool calls (JSON array).</summary>
    public sealed record Reply(DateTimeOffset At, Guid ConversationId, string Markdown, string ToolCallsJson);

    /// <summary>
    /// The agents that can act: the orchestrator, every agent that owns a tool, and any agent with a run in flight
    /// (a run is always tracked under an agent, so it is shown while it runs even if no tool names that agent).
    /// </summary>
    public static IReadOnlyList<string> Visible(IEnumerable<CopilotTool> tools, IEnumerable<string> agentsWithRuns)
    {
        var acting = new HashSet<string>(StringComparer.Ordinal) { "orchestrator" };
        foreach (var t in tools) acting.Add(t.Agent);
        foreach (var a in agentsWithRuns) acting.Add(a);
        return Roster.Where(acting.Contains).ToList();
    }

    /// <summary>
    /// The latest reply per agent whose tool was called in it (successful calls only — a refused call did no work).
    /// The orchestrator itself is not credited here; it already owns the reply.
    /// </summary>
    public static Dictionary<string, Credit> FromReplies(IEnumerable<Reply> replies, Func<string, string?> agentOfTool)
    {
        var latest = new Dictionary<string, Credit>(StringComparer.Ordinal);
        foreach (var r in replies)
        {
            if (string.IsNullOrWhiteSpace(r.ToolCallsJson) || r.ToolCallsJson == "[]") continue;
            var calls = ConversationJson.Parse<List<ToolCallDto>>(r.ToolCallsJson);
            if (calls is null) continue;
            foreach (var call in calls)
            {
                if (!call.Ok) continue;
                var agent = agentOfTool(call.Name);
                if (agent is null || agent == "orchestrator") continue;
                if (!latest.TryGetValue(agent, out var have) || have.At < r.At)
                    latest[agent] = new Credit(r.At, r.ConversationId, r.Markdown);
            }
        }
        return latest;
    }
}
