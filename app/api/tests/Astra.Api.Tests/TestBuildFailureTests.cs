using Astra.Api.Validation;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// Tests that do not compile are the generated code's fault (a FAILED gate the fix loop repairs), not the platform's
/// (ERRORED, which stops the loop) — found on a real C++ → .NET 10 run whose tests used StringReader without
/// implicit usings.
/// </summary>
public class TestBuildFailureTests
{
    private const string RealLog = """
          Determining projects to restore...
        /tmp/astra-testpack-38a0/tests/DivideOperationTests.cs(124,25): error CS0246: The type or namespace name 'StringReader' could not be found (are you missing a using directive or an assembly reference?) [/tmp/astra-testpack-38a0/tests/Calculator.Divide.Tests.csproj]
        /tmp/astra-testpack-38a0/tests/DivideOperationTests.cs(125,26): error CS0246: The type or namespace name 'StringWriter' could not be found (are you missing a using directive or an assembly reference?) [/tmp/astra-testpack-38a0/tests/Calculator.Divide.Tests.csproj]

        Build FAILED.

        /tmp/astra-testpack-38a0/tests/DivideOperationTests.cs(124,25): error CS0246: The type or namespace name 'StringReader' could not be found (are you missing a using directive or an assembly reference?) [/tmp/astra-testpack-38a0/tests/Calculator.Divide.Tests.csproj]
        /tmp/astra-testpack-38a0/tests/DivideOperationTests.cs(125,26): error CS0246: The type or namespace name 'StringWriter' could not be found (are you missing a using directive or an assembly reference?) [/tmp/astra-testpack-38a0/tests/Calculator.Divide.Tests.csproj]
            0 Warning(s)
            23 Error(s)

        Time Elapsed 00:00:03.16
        """;

    [Fact]
    public void Compiler_errors_in_the_log_mean_the_tests_did_not_compile()
    {
        Assert.True(TestBuildFailure.TryRead(RealLog, out var errors, out var first));
        Assert.Equal(23, errors); // MSBuild's own count, not the doubled lines
        Assert.StartsWith("CS0246 The type or namespace name 'StringReader' could not be found", first);
        Assert.StartsWith("Tests did not compile: 23 errors — CS0246", TestBuildFailure.Summary(errors, first));
    }

    [Fact]
    public void Without_a_count_line_distinct_errors_are_counted()
    {
        const string log = "x.cs(1,1): error CS0103: The name 'y' does not exist in the current context [p.csproj]\n" +
                           "x.cs(1,1): error CS0103: The name 'y' does not exist in the current context [p.csproj]\n";
        Assert.True(TestBuildFailure.TryRead(log, out var errors, out _));
        Assert.Equal(1, errors);
        Assert.Equal("Tests did not compile: 1 error — CS0103 The name 'y' does not exist in the current context",
            TestBuildFailure.Summary(errors, "CS0103 The name 'y' does not exist in the current context"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Test run aborted: the test host process crashed.")]
    [InlineData("warning CS8618: Non-nullable field must contain a non-null value")]
    public void A_log_without_compiler_errors_is_not_a_build_failure(string log) =>
        Assert.False(TestBuildFailure.TryRead(log, out _, out _));

    /// <summary>The model writes tests that rely on implicit usings (System.IO, System.Linq …), so every .NET archetype
    /// project — test projects included — must enable them.</summary>
    [Fact]
    public void Every_dotnet_archetype_project_enables_implicit_usings()
    {
        var root = FindInSourceTree(Path.Combine("src", "Astra.Api", "Llm", "Archetypes"));
        var missing = Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
            .Where(p => !File.ReadAllText(p).Contains("<ImplicitUsings>enable</ImplicitUsings>"))
            .Select(p => Path.GetRelativePath(root, p))
            .ToList();
        Assert.Empty(missing);
    }

    private static string FindInSourceTree(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate {relative} above {AppContext.BaseDirectory}");
    }
}
