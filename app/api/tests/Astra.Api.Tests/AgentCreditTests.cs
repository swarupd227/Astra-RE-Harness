using Astra.Api.Copilot;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// The agent rail credits each agent with the replies that used its tools, and lists only agents that can act.
/// </summary>
public class AgentCreditTests
{
    private static readonly Guid ThreadA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ThreadB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    private static string Calls(params (string name, bool ok)[] calls) =>
        "[" + string.Join(",", calls.Select(c => $"{{\"name\":\"{c.name}\",\"input\":{{}},\"summary\":\"s\",\"ok\":{(c.ok ? "true" : "false")},\"durationMs\":5}}")) + "]";

    [Fact]
    public void A_reply_that_used_a_planning_tool_is_credited_to_planning()
    {
        var registry = new CopilotToolRegistry();
        var planningTool = registry.Tools.First(t => t.Agent == "planning").Name;
        var replies = new[]
        {
            new AgentCredit.Reply(T0, ThreadA, "older plan", Calls((planningTool, true))),
            new AgentCredit.Reply(T0.AddMinutes(5), ThreadB, "newer plan", Calls((planningTool, true))),
        };

        var credits = AgentCredit.FromReplies(replies, n => registry.Find(n)?.Agent);

        Assert.True(credits.ContainsKey("planning"));
        Assert.Equal(ThreadB, credits["planning"].ConversationId);
        Assert.Equal("newer plan", credits["planning"].Markdown);
        Assert.False(credits.ContainsKey("orchestrator"));
    }

    [Fact]
    public void A_refused_or_unknown_call_earns_no_credit()
    {
        var replies = new[]
        {
            new AgentCredit.Reply(T0, ThreadA, "x", Calls(("rank_routines", false), ("no_such_tool", true))),
            new AgentCredit.Reply(T0, ThreadA, "y", "[]"),
            new AgentCredit.Reply(T0, ThreadA, "z", "not json"),
        };

        var credits = AgentCredit.FromReplies(replies, n => n == "rank_routines" ? "planning" : null);

        Assert.Empty(credits);
    }

    [Fact]
    public void Agents_without_a_tool_or_a_run_are_not_listed()
    {
        var registry = new CopilotToolRegistry();

        var visible = AgentCredit.Visible(registry.Tools, Array.Empty<string>());

        Assert.Contains("orchestrator", visible);
        Assert.Contains("planning", visible);
        Assert.DoesNotContain("data", visible);
        Assert.DoesNotContain("release", visible);
        // The rail keeps its fixed order.
        Assert.Equal(AgentCredit.Roster.Where(visible.Contains), visible);
    }

    [Fact]
    public void An_agent_with_a_run_in_flight_is_listed_even_without_a_tool()
    {
        var visible = AgentCredit.Visible(Array.Empty<CopilotTool>(), new[] { "release" });

        Assert.Equal(new[] { "orchestrator", "release" }, visible);
    }
}
