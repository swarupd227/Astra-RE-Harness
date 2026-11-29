using Astra.Api.Validation;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>Errors a model repeats round after round get the known way out written under them in the repair hint.</summary>
public class CompileFixHintTests
{
    [Fact]
    public void A_default_on_a_ref_parameter_is_answered_with_overloads()
    {
        var fix = GateFailureDigest.CompileFix("CS1741", "A ref or out parameter cannot have a default value");
        Assert.NotNull(fix);
        Assert.Contains("overload", fix);
    }

    [Fact]
    public void A_struct_passed_as_ref_array_points_at_the_typed_helper()
    {
        Assert.Contains("Vb.FileGet", GateFailureDigest.CompileFix("CS1503",
            "Argument 2: cannot convert from 'ref Faithful.Vb6App.GXStruct' to 'ref System.Array'"));
        Assert.Null(GateFailureDigest.CompileFix("CS1503", "Argument 2: cannot convert from 'int' to 'short'"));
        Assert.Null(GateFailureDigest.CompileFix("CS0103", "The name 'x' does not exist"));
    }
}
