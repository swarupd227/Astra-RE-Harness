using Astra.Api.Assembly;
using Astra.Api.Llm.CleanArchitecture;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>Assembled units are reconciled with each other's real conversions by checked line-range edits.</summary>
public class AssemblyReconcileTests
{
    private const string Caller = "namespace Faithful.Vb6App;\n" +             // 1
                                  "public partial class clsMatrix\n" +          // 2
                                  "{\n" +                                      // 3
                                  "    public string Name(short i)\n" +         // 4
                                  "    {\n" +                                  // 5
                                  "        return Info.Names(i);\n" +          // 6
                                  "    }\n" +                                  // 7
                                  "}\n";                                       // 8

    private const string Real = "namespace Faithful.Vb6App;\n" +
                                "public struct GradeInfo { public string[] Names; }\n" +
                                "public static partial class ScheduleMod\n{\n    public static string ToDate(string psDate, short piIn, ref string psDayMonth) => psDate;\n}\n";

    private static Dictionary<string, string> Files() => new(StringComparer.Ordinal)
    {
        ["src/clsMatrix.cs"] = Caller,
        ["src/ScheduleMod.cs"] = Real,
        ["src/Vb6Runtime/Controls.cs"] = "namespace Faithful.Vb6;\npublic class VbForm { }\n",
    };

    [Fact]
    public void A_matching_edit_is_applied_and_the_rest_of_the_file_is_kept()
    {
        var edit = new ReconcileEdit("src/clsMatrix.cs", 6, 6, "        return Info.Names(i);", "        return Info.Names[i];", "Names is an array field");
        var (files, outcomes) = AssemblyReconcile.Apply(Files(), [edit]);
        Assert.Null(Assert.Single(outcomes).Rejected);
        Assert.Contains("return Info.Names[i];", files["src/clsMatrix.cs"]);
        Assert.Equal(Caller.Replace("Names(i)", "Names[i]"), files["src/clsMatrix.cs"]);
    }

    [Fact]
    public void Edits_are_checked_before_any_is_applied()
    {
        var (files, outcomes) = AssemblyReconcile.Apply(Files(),
        [
            new ReconcileEdit("src/clsMatrix.cs", 6, 6, "return Something.Else();", "x", "wrong original"),
            new ReconcileEdit("src/Vb6Runtime/Controls.cs", 2, 2, "public class VbForm { }", "public class VbForm { int x; }", "runtime"),
            new ReconcileEdit("tests/UnitTests.cs", 1, 1, "", "x", "tests"),
            new ReconcileEdit("src/clsMatrix.cs", 7, 99, "", "x", "out of range"),
            new ReconcileEdit("src/clsMatrix.cs", 5, 6, "    {\n        return Info.Names(i);", "    {\n        return Info.Names[i];", "ok"),
            new ReconcileEdit("src/clsMatrix.cs", 6, 7, "        return Info.Names(i);\n    }", "x", "overlaps"),
        ]);
        Assert.Equal(new string?[] { "the original text does not match those lines", "not a file an edit may change", "not a file an edit may change",
            "line range outside the file", null, "overlaps another edit" }, outcomes.Select(o => o.Rejected).ToArray());
        Assert.Equal(Files()["src/Vb6Runtime/Controls.cs"], files["src/Vb6Runtime/Controls.cs"]);
        Assert.Contains("Names[i]", files["src/clsMatrix.cs"]);
    }

    [Fact]
    public void Several_edits_in_one_file_keep_their_line_numbers_true()
    {
        var (files, _) = AssemblyReconcile.Apply(Files(),
        [
            new ReconcileEdit("src/clsMatrix.cs", 1, 1, "namespace Faithful.Vb6App;", "namespace Faithful.Vb6App;\nusing static Faithful.Vb6App.ScheduleMod;", "using"),
            new ReconcileEdit("src/clsMatrix.cs", 6, 6, "return Info.Names(i);", "        string lsDayMonth = \"\";\n        return ToDate(Info.Names[i], 0, ref lsDayMonth);", "ref"),
        ]);
        var lines = files["src/clsMatrix.cs"].Split('\n');
        Assert.Equal("using static Faithful.Vb6App.ScheduleMod;", lines[1]);
        Assert.Equal("        string lsDayMonth = \"\";", lines[6]);
        Assert.Equal("        return ToDate(Info.Names[i], 0, ref lsDayMonth);", lines[7]);
    }

    [Fact]
    public void An_edit_longer_than_the_limit_is_rejected()
    {
        var big = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"// {i}")) + "\n";
        var (_, outcomes) = AssemblyReconcile.Apply(new Dictionary<string, string> { ["src/Big.cs"] = big },
            [new ReconcileEdit("src/Big.cs", 1, 40, big.TrimEnd(), "// gone", "too big")]);
        Assert.Equal($"more than {AssemblyReconcile.MaxEditLines} lines", Assert.Single(outcomes).Rejected);
    }

    [Fact]
    public void The_names_an_error_is_about_and_their_real_declarations_are_found()
    {
        var errors = new[]
        {
            new CleanLayers.CompileError("src/clsMatrix.cs", 6, "CS1955", "Non-invocable member 'GradeInfo.Names' cannot be used like a method."),
        };
        var names = AssemblyReconcile.NamesIn(errors, Files());
        Assert.Contains("GradeInfo", names);
        Assert.Contains("Names", names);
        Assert.Contains("Info", names);
        Assert.DoesNotContain("return", names);

        var decls = AssemblyReconcile.Declarations(Files(), new HashSet<string> { "GradeInfo", "ToDate" });
        Assert.Contains("// src/ScheduleMod.cs:2", decls);
        Assert.Contains("public string[] Names;", decls);
        Assert.Contains("public static string ToDate(string psDate, short piIn, ref string psDayMonth);", decls);
        Assert.Contains("(none found", AssemblyReconcile.Declarations(Files(), new HashSet<string> { "Nowhere" }));
    }

    [Fact]
    public void The_model_sees_the_file_numbered()
    {
        var numbered = AssemblyReconcile.Numbered(Caller);
        Assert.StartsWith("1| namespace Faithful.Vb6App;\n", numbered);
        Assert.Contains("6|         return Info.Names(i);\n", numbered);
        Assert.Equal(8, numbered.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void Edits_are_read_from_the_tool_answer_and_default_to_the_file_asked_about()
    {
        var edits = AssemblyReconcile.ParseEdits("""
            {"edits":[{"startLine":6,"endLine":6,"original":"a","replacement":"b","reason":"r"},
                      {"path":"src\\Stubs\\Units\\X.cs","startLine":1,"endLine":1,"original":"c","replacement":"d","reason":"stub"},
                      {"path":"src/Y.cs","startLine":1}]}
            """, "src/clsMatrix.cs");
        Assert.Equal(2, edits.Count);
        Assert.Equal("src/clsMatrix.cs", edits[0].Path);
        Assert.Equal("src/Stubs/Units/X.cs", edits[1].Path);
        Assert.Empty(AssemblyReconcile.ParseEdits("not json", "src/a.cs"));
    }

    [Fact]
    public void The_report_lists_every_kept_edit()
    {
        var md = AssemblyReconcile.Describe([(1, new ReconcileEdit("src/clsMatrix.cs", 6, 6, "", "", "Names is an array field"))], 42, 0, ["round 2: a reconcile call failed: x"]);
        Assert.Contains("## Reconciled at assembly", md);
        Assert.Contains("42 compile error line(s) before, 0 after", md);
        Assert.Contains("`src/clsMatrix.cs` lines 6–6: Names is an array field", md);
        Assert.Contains("round 2: a reconcile call failed", md);
    }

    [Fact]
    public async Task The_mock_reconciler_proposes_nothing()
    {
        var answer = await new MockAssemblyReconciler().ReconcileAsync(new ReconcileRequest("src/a.cs", "", [], ""), CancellationToken.None);
        Assert.Empty(answer.Edits);
        Assert.Null(answer.Call);
    }

    [Fact]
    public void What_a_dropped_stub_of_a_converted_unit_has_that_the_application_lacks_is_kept_and_compiles()
    {
        // The real ScheduleMod, and stubs other units wrote (Globals; GradeLevelStructure with an array field).
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/ScheduleMod.cs"] = "namespace Faithful.Vb6App;\npublic static partial class ScheduleMod\n{\n" +
                                     "    public static string ToDate(string psDate, ref string psDayMonth) => psDate;\n    public static int COURSE_LENGTH;\n}\n",
        };
        var stubs = new List<(string Unit, string Path, string Content)>
        {
            ("B", "src/Stubs/Libraries/Globals.cs", "namespace Faithful.Vb6App;\npublic static partial class Globals { public static string mvarDataPath = \"\"; }\n"),
            ("B", "src/Stubs/Units/GradeLevelStructure.cs", "namespace Faithful.Vb6App;\npublic struct GradeLevelStructure { public short TotalGradeLevels; public string[] GRADEPrefixed; }\n"),
        };
        // ConflictMatrix's stub of ScheduleMod, dropped because ScheduleMod is converted.
        var dropped = new List<(string Unit, string Path, string Content)>
        {
            ("A", "src/Stubs/Units/ScheduleMod.cs", """
                namespace Faithful.Vb6App;
                public partial struct GradeLevelStructure
                {
                    public string GXFileName(int index) => throw new System.NotImplementedException();
                    public int TotalGradeLevels => throw new System.NotImplementedException();
                    public string GRADEPrefixed(int index) => throw new System.NotImplementedException();
                }
                public enum GetExactFolder { Exact = 1 }
                public static partial class ScheduleMod
                {
                    public static string ToDate(string psDate, short a, short b, string psDayMonth = "") => throw new System.NotImplementedException();
                    public static void GetInactiveCourses(int[] courses) => throw new System.NotImplementedException();
                    public static int COURSE_LENGTH;
                    public static string mvarDataPath = "";
                }
                """),
        };

        var carried = DotnetFaithfulAssembler.CarryUnconverted(dropped, files, stubs);
        Assert.Contains("ScheduleMod.GetInactiveCourses", carried);
        Assert.Contains("GetExactFolder", carried);
        Assert.DoesNotContain("ScheduleMod.ToDate", carried);         // the real one stands
        Assert.DoesNotContain("ScheduleMod.COURSE_LENGTH", carried);
        Assert.DoesNotContain("ScheduleMod.mvarDataPath", carried);   // Globals declares it: no shadowing

        var conflicts = new List<AssemblyConflict>();
        var merged = DotnetFaithfulAssembler.MergeStubs(stubs, conflicts);
        var schedule = Assert.Single(merged, m => m.Path.EndsWith("/ScheduleMod.cs", StringComparison.Ordinal)).Content;
        Assert.Contains("public static partial class ScheduleMod", schedule);
        Assert.Contains("GetInactiveCourses", schedule);
        var grade = Assert.Single(merged, m => m.Path.EndsWith("/GradeLevelStructure.cs", StringComparison.Ordinal)).Content;
        Assert.Contains("GXFileName", grade);
        Assert.Contains("public string[] GRADEPrefixed;", grade);
        Assert.DoesNotContain("string GRADEPrefixed(int index)", grade);
        Assert.DoesNotContain("int TotalGradeLevels =>", grade);
        Assert.Contains(conflicts, c => c.Detail.Contains("GradeLevelStructure.GRADEPrefixed"));

        // Real code and merged stubs build together.
        var trees = files.Values.Concat(merged.Select(m => m.Content)).Select(s => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(s));
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("t", trees,
            [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
             Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"))],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
    }

    [Theory]
    [InlineData("Passed!  - Failed:     0, Passed:    50, Skipped:     2, Total:    52, Duration: 1 s - X.dll (net10.0)", 52, 0, 2)]
    [InlineData("Test Run Successful.\nTotal tests: 101\n     Passed: 86\n    Skipped: 15\n Total time: 0.89 Seconds\n", 101, 0, 15)]
    [InlineData("Test Run Failed.\r\nTotal tests: 10\r\n     Passed: 7\r\n     Failed: 3\r\n Total time: 1 Seconds\r\n", 10, 3, 0)]
    [InlineData("no summary here", 0, 0, 0)]
    public void Test_counts_are_read_from_either_dotnet_test_summary(string log, int total, int failed, int skipped) =>
        Assert.Equal((total, failed, skipped), AssemblyService.DotnetTestCounts(log));

    [Fact]
    public void Stub_overloads_with_different_parameter_types_are_both_kept()
    {
        var conflicts = new List<AssemblyConflict>();
        var merged = DotnetFaithfulAssembler.MergeStubs(
        [
            ("A", "src/Stubs/Units/frmErrMesg.cs", "namespace Faithful.Vb6App;\npublic partial class frmErrMesg { public short ShowMessage(short t, string[] m, short r) => throw new System.NotImplementedException(); }\n"),
            ("B", "src/Stubs/Units/frmErrMesg.cs", "namespace Faithful.Vb6App;\npublic partial class frmErrMesg { public short ShowMessage(cErrorType t, string[] m, short r) => throw new System.NotImplementedException(); }\n"),
            ("C", "src/Stubs/Units/frmErrMesg.cs", "namespace Faithful.Vb6App;\npublic partial class frmErrMesg { public static short ShowMessage(short kind, string[] lines, short ret) => throw new System.NotImplementedException(); }\n"),
        ], conflicts);
        var content = Assert.Single(merged).Content;
        Assert.Contains("ShowMessage(short t,", content);
        Assert.Contains("ShowMessage(cErrorType t,", content);
        Assert.DoesNotContain("short kind", content);   // same parameter types as A's: C# cannot overload on static-ness
    }
}
