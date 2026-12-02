using Astra.Api.Acceptance;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>An SME or Admin accepts a requirement whose acceptance test could not be written or failed; it counts, said apart.</summary>
public class AcceptanceAcceptTests
{
    private static AcceptanceResult R(string reference, string status) =>
        new(reference, "functional", Guid.NewGuid(), reference + " title", status, status + " detail", new[] { "U" }, Array.Empty<string>(), Array.Empty<AcceptanceCase>());

    private static AcceptanceReport Report(params AcceptanceResult[] results)
    {
        var counts = AcceptanceRules.Count(results);
        var (status, summary) = AcceptanceRules.Verdict(counts);
        return new AcceptanceReport(status, summary, counts, results, Guid.NewGuid(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    [Fact]
    public void An_untestable_requirement_accepted_by_review_counts_with_the_passes_and_says_so()
    {
        var report = Report(R("FR-001", RequirementStatus.Passed), R("FR-004", RequirementStatus.NotGenerated), R("FR-006", RequirementStatus.NotCovered));
        Assert.Equal(AcceptanceStatus.Failed, report.Status);

        var (accepted, error) = AcceptanceRules.Accept(report, "fr-004", "Admin (Admin)", "spreadsheet cells only; premiums checked by equivalence 28/28");
        Assert.Null(error);
        Assert.Equal(AcceptanceStatus.Passed, accepted!.Status);
        Assert.Equal(2, accepted.Counts.Passed);
        Assert.Equal(1, accepted.Counts.Accepted);
        Assert.Contains("1 of them accepted by review", accepted.Summary);
        var r = accepted.Results.Single(x => x.Ref == "FR-004");
        Assert.Equal(RequirementStatus.Accepted, r.Status);
        Assert.Contains("accepted by Admin (Admin): spreadsheet cells only", r.Detail);
        Assert.Contains("was not generated", r.Detail);
    }

    [Fact]
    public void Only_a_requirement_that_did_not_pass_and_is_covered_can_be_accepted()
    {
        var report = Report(R("FR-001", RequirementStatus.Passed), R("FR-006", RequirementStatus.NotCovered));
        Assert.Contains("already passes", AcceptanceRules.Accept(report, "FR-001", "x", "a long enough reason here").Error);
        Assert.Contains("not covered", AcceptanceRules.Accept(report, "FR-006", "x", "a long enough reason here").Error);
        Assert.Contains("No requirement", AcceptanceRules.Accept(report, "FR-999", "x", "a long enough reason here").Error);
    }
}
