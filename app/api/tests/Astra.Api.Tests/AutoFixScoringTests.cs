using Astra.Api.Copilot;
using Astra.Api.Persistence.Entities;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>The fix loop keeps the best round it saw: fewer compile errors is better, a passed build is better still.</summary>
public class AutoFixScoringTests
{
    private static AutoFixService.RoundResult Compile(string status, int errors) =>
        new([new ValidationRun { Stage = "COMPILE", Status = status, MetricsJson = $"{{\"errorCount\":{errors}}}" }]);

    [Fact]
    public void A_failed_build_with_fewer_errors_scores_higher()
    {
        Assert.True(AutoFixService.Scoring(Compile("FAILED", 2)) > AutoFixService.Scoring(Compile("FAILED", 36)));
    }

    [Fact]
    public void A_passed_build_outranks_any_failed_one()
    {
        Assert.True(AutoFixService.Scoring(Compile("PASSED", 0)) > AutoFixService.Scoring(Compile("FAILED", 0)));
        Assert.True(AutoFixService.Scoring(Compile("FAILED", 1)) > AutoFixService.Scoring(Compile("FAILED", 5000)));
    }
}
