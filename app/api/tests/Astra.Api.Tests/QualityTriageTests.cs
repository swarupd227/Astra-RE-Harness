using Astra.Api.Auth;
using Astra.Api.Copilot;
using Astra.Api.Persistence.Entities;
using Astra.Api.Validation.Quality;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>People decide on quality findings (with a reason, never the engineer); the triage agent only explains.</summary>
public class QualityTriageTests
{
    private static QualityFinding F(string rule, string file, string message, string severity = "critical", string source = "rule", int? line = 10) =>
        new(rule, "security", severity, file, line, message, "why", "fix", Source: source);

    [Fact]
    public void A_finding_keeps_its_key_when_the_line_or_a_number_in_its_message_moves()
    {
        var a = QualityDecisions.FindingKey("PMD-Complexity", "src/A.java", "Method has a complexity of 16");
        Assert.Equal(a, QualityDecisions.FindingKey("PMD-Complexity", "src/A.java", "Method has a complexity of 17"));
        Assert.Equal(a, QualityDecisions.FindingKey(F("PMD-Complexity", "src/A.java", "Method has a complexity of 16", line: 99)));
        Assert.NotEqual(a, QualityDecisions.FindingKey("PMD-Complexity", "src/B.java", "Method has a complexity of 16"));
        Assert.Matches("^[0-9a-f]{32}$", a);
    }

    [Theory]
    [InlineData(Persona.Engineer, "accept-risk", "a reason long enough here", "rule", "Only an SME or an Admin")]
    [InlineData(Persona.Observer, "accept-risk", "a reason long enough here", "rule", "Only an SME or an Admin")]
    [InlineData(Persona.Sme, "ignore", "a reason long enough here", "rule", "must be one of")]
    [InlineData(Persona.Sme, "accept-risk", "too short", "rule", "at least 15")]
    [InlineData(Persona.Admin, "accept-risk", "a reason long enough here", "ai", "advisory")]
    public void Only_an_sme_or_admin_decides_with_a_reason_and_never_on_an_ai_finding(Persona persona, string decision, string reason, string source, string expected) =>
        Assert.Contains(expected, QualityDecisions.Refusal(persona, decision, reason, source));

    [Fact]
    public void An_sme_with_a_reason_may_decide() =>
        Assert.Null(QualityDecisions.Refusal(Persona.Sme, "false-positive", "the input is a constant, never user data", "tool"));

    [Fact]
    public void An_accepted_finding_stops_counting_and_a_revoked_one_counts_again()
    {
        var blocker = F("SEC-SQL-CONCAT", "src/Repo.java", "SQL built by concatenation");
        var other = F("SEC-SECRET-KEY", "src/Config.java", "Hard-coded key");
        var ai = F("AI-SECURITY", "src/Repo.java", "Maybe unsafe", source: "ai");
        var findings = new[] { blocker, other, ai };
        var decision = new QualityDecision { Id = Guid.NewGuid(), FindingKey = QualityDecisions.FindingKey(blocker), Decision = "accept-risk", DecidedAt = DateTimeOffset.UtcNow };

        var counted = QualityDecisions.Counted(findings, QualityDecisions.Active(new[] { decision }));
        Assert.Equal(new[] { other }, counted.ToArray());
        Assert.False(QualityRules.Summarise(counted).Passed);

        var all = QualityDecisions.Counted(findings, QualityDecisions.Active(new[] { decision, new QualityDecision
        {
            Id = Guid.NewGuid(), FindingKey = QualityDecisions.FindingKey(other), Decision = "false-positive", DecidedAt = DateTimeOffset.UtcNow,
        } }));
        Assert.Empty(all);
        Assert.True(QualityRules.Summarise(all).Passed);

        decision.RevokedAt = DateTimeOffset.UtcNow;
        Assert.Contains(blocker, QualityDecisions.Counted(findings, QualityDecisions.Active(new[] { decision })));
    }

    private static QualityTriageService.RunFinding RF(string rule, string file, int? line, string severity = "minor", string source = "tool") =>
        new(rule, severity, "standards", source, file, line, $"{rule} message", "the tool's reason", "the tool's fix", QualityDecisions.FindingKey(rule, file, $"{rule} message"));

    [Fact]
    public void A_finding_is_named_by_rule_and_a_unique_file_name_and_a_line_narrows_it()
    {
        var findings = new[]
        {
            RF("RUFF-B904", "backend/app/service.py", 80), RF("RUFF-B904", "backend/app/service.py", 102),
            RF("RUFF-B904", "backend/app/api.py", 39), RF("RUFF-F401", "backend/tests/service.py", 3),
        };
        Assert.Equal(2, QualityDecisionService.Match(findings, "ruff-b904", "service.py", null).Count);
        Assert.Single(QualityDecisionService.Match(findings, "RUFF-B904", "backend/app/service.py", 102));
        Assert.Single(QualityDecisionService.Match(findings, "RUFF-B904", "api.py", null));
        Assert.Empty(QualityDecisionService.Match(findings, "RUFF-B904", "other.py", null));
        // "service.py" names two files for F401? Only one has it, so it is unique for that rule.
        Assert.Single(QualityDecisionService.Match(findings, "RUFF-F401", "service.py", null));
    }

    [Fact]
    public void The_model_items_are_kept_only_for_known_findings_with_a_known_recommendation()
    {
        const string json = """
            {"items":[
              {"index":0,"plain":"Errors lose their cause.","impact":"Harder to debug.","recommendation":"accept-risk","rationale":"Low impact."},
              {"index":0,"plain":"duplicate","impact":"","recommendation":"fix","rationale":""},
              {"index":5,"plain":"no such finding","impact":"","recommendation":"fix","rationale":""},
              {"index":1,"plain":"x","impact":"","recommendation":"ignore-it","rationale":""},
              {"index":2,"plain":"","impact":"","recommendation":"fix","rationale":""}]}
            """;
        var items = QualityTriageService.ParseItems(json, 3);
        var only = Assert.Single(items);
        Assert.Equal(0, only.Key);
        Assert.Equal("accept-risk", only.Value.Recommendation);
    }

    [Fact]
    public void Without_a_model_a_finding_is_explained_from_the_rule_text_and_the_advice_is_to_fix_it()
    {
        var fb = QualityTriageService.Fallback(RF("SEC-SECRET-KEY", "a.py", 1, severity: "blocker", source: "rule"));
        Assert.Equal("the tool's reason", fb.Plain);
        Assert.Equal("fix", fb.Recommendation);
        Assert.Contains("blocks the quality gate", fb.Impact);
    }

    [Fact]
    public void The_triage_agent_reads_the_code_around_each_finding()
    {
        var text = QualityTriageService.RenderFindings(new[] { RF("RUFF-B904", "backend/app/service.py", 3) },
            new Dictionary<string, string> { ["backend/app/service.py"] = "a\nb\nc\nd\ne\nf\ng\nh" });
        Assert.Contains("[0] minor · tool · RUFF-B904 · backend/app/service.py:3", text);
        Assert.Contains("> 3| c", text);
        Assert.Contains("6| f", text);
        Assert.DoesNotContain("7| g", text);
    }

    [Fact]
    public void Blocking_weight_findings_are_triaged_first()
    {
        var ordered = QualityTriageService.Order(new[] { RF("A", "a", 1, "minor"), RF("B", "b", 1, "critical", "ai"), RF("C", "c", 1, "critical") })
            .Select(f => f.Rule).ToArray();
        Assert.Equal(new[] { "C", "B", "A" }, ordered);
    }

    [Theory]
    [InlineData("Explain the quality findings for `CalculateApiPremium`", "explain_quality_findings")]
    [InlineData("triage the quality findings of `CalculateApiPremium`", "explain_quality_findings")]
    [InlineData("Accept the risk of RUFF-B904 in service.py for `CalculateApiPremium` because the error is logged upstream", "accept_quality_risk")]
    [InlineData("Mark DOTNET-CA2100 in Repo.cs line 12 as a false positive for `Repo` because the query is a constant", "accept_quality_risk")]
    public void Decisions_and_explanations_can_be_typed_into_a_thread(string text, string tool)
    {
        var routed = MockCopilotBrain.RouteOrNull(text);
        Assert.NotNull(routed);
        Assert.Equal(tool, routed!.Value.Tool);
        if (tool == "accept_quality_risk")
        {
            var input = routed.Value.Input.ToString()!;
            Assert.Contains("rule = ", input);
            Assert.Contains(text.Contains("false positive") ? "decision = false-positive" : "decision = accept-risk", input);
            Assert.Contains("reason = the", input);
        }
    }
}
