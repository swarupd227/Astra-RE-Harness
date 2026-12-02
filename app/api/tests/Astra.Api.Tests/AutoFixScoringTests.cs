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
    public void A_build_stopped_at_declaration_errors_ranks_below_one_that_reached_the_bodies()
    {
        var masked = new AutoFixService.RoundResult([new ValidationRun { Stage = "COMPILE", Status = "FAILED",
            MetricsJson = "{\"errorCount\":1,\"declarationErrorsOnly\":true}" }]);
        Assert.True(AutoFixService.Scoring(Compile("FAILED", 97)) > AutoFixService.Scoring(masked));
        Assert.True(Astra.Api.Validation.CompileValidator.DeclarationErrorsOnly(
            "src/G.cs(6,110): error CS0426: The type name 'cFileMode' does not exist in the type 'ScheduleMod'"));
        Assert.False(Astra.Api.Validation.CompileValidator.DeclarationErrorsOnly(
            "src/G.cs(6,110): error CS0426: x\nsrc/P.cs(9,1): error CS0103: The name 'FileExists' does not exist"));
    }

    [Fact]
    public void A_build_stopped_at_a_syntax_error_counts_as_masked()
    {
        Assert.True(Astra.Api.Validation.CompileValidator.DeclarationErrorsOnly(
            "src/Stubs/Units/cLookup.Part3.cs(20,27): error CS1525: Invalid expression term 'ref'"));
        Assert.False(Astra.Api.Validation.CompileValidator.DeclarationErrorsOnly(
            "src/A.cs(1,1): error CS1525: x\nsrc/B.cs(2,2): error CS1503: Argument 1: cannot convert"));
        Assert.NotNull(Astra.Api.Validation.GateFailureDigest.CompileFix("CS1525", "Invalid expression term 'ref'"));
    }

    [Fact]
    public void Any_failed_build_without_a_body_error_counts_as_masked_even_for_an_unlisted_code()
    {
        Assert.True(Astra.Api.Validation.CompileValidator.DeclarationErrorsOnly(
            "src/Stubs/Units/A.Part3.cs(4,11): error CS8955: Source file can not contain both file-scoped and normal namespace declarations."));
        Assert.True(Astra.Api.Validation.CompileValidator.DeclarationErrorsOnly("src/A.cs(1,1): error CS9999: something new"));
        Assert.False(Astra.Api.Validation.CompileValidator.DeclarationErrorsOnly(
            "src/A.cs(1,1): error CS9999: x\nsrc/B.cs(2,2): error CS1061: 'T' does not contain a definition for 'M'"));
        Assert.False(Astra.Api.Validation.CompileValidator.DeclarationErrorsOnly("Build succeeded."));
    }

    [Fact]
    public void A_passed_build_outranks_any_failed_one()
    {
        Assert.True(AutoFixService.Scoring(Compile("PASSED", 0)) > AutoFixService.Scoring(Compile("FAILED", 0)));
        Assert.True(AutoFixService.Scoring(Compile("FAILED", 1)) > AutoFixService.Scoring(Compile("FAILED", 5000)));
    }
}
