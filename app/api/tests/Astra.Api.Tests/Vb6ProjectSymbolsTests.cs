using Astra.Api.Llm;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>A unit converted alone is told where the project's other names live, and parts never declare a member twice.</summary>
public class Vb6ProjectSymbolsTests
{
    [Fact]
    public void Every_part_of_a_unit_gets_the_usings_of_all_its_parts()
    {
        var p1 = new FaithfulConversion.PackageFile("src/ScheduleMod.cs", "csharp",
            "using Faithful.Vb6;\nusing static Faithful.Vb6App.mApFile;\nnamespace Faithful.Vb6App;\npublic static partial class ScheduleMod { static void A() { var n = maxRecs; } }\n", []);
        var p3 = new FaithfulConversion.PackageFile("src/ScheduleMod.Part3.cs", "csharp",
            "namespace Faithful.Vb6App;\nusing static Globals;\npublic static partial class ScheduleMod { static void B() { var n = maxRecs; } }\n", []);
        var stub = new FaithfulConversion.PackageFile("src/Stubs/Units/mApFile.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic static partial class mApFile { public static int maxRecs = 0; }\n", []);
        var files = FaithfulParts.UnifyOwnUsings([p1, p3, stub], "ScheduleMod");
        var part3 = files[1].Content;
        Assert.Contains("using static Faithful.Vb6App.mApFile;", part3);
        Assert.Contains("using Faithful.Vb6;", part3);
        Assert.True(part3.IndexOf("namespace Faithful.Vb6App;") < part3.IndexOf("using static Faithful.Vb6App.mApFile;"));
        Assert.Contains("using static Globals;", files[0].Content);
        Assert.Equal(stub.Content, files[2].Content);   // stubs are not touched
        Assert.Empty(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(part3).GetDiagnostics());
    }

    [Fact]
    public void VB6_literals_colours_FileOpen_names_and_indexed_property_calls_are_rewritten()
    {
        var own = new FaithfulConversion.PackageFile("src/ScheduleMod.Part5.cs", "csharp", """
            using Faithful.Vb6;
            namespace Faithful.Vb6App;
            public static partial class ScheduleMod
            {
                static void R(VbFlexGrid g, int n)
                {
                    g.GridColor = (int)0x8000000F;
                    g.GridColorFixed = (int)2147483664;
                    var small = (int)0x0000FFFF;
                    g.BackColorSel = System.Drawing.ColorTranslator.FromWin32((int)0xD7D7D7);
                    Microsoft.VisualBasic.FileSystem.FileOpen(n, "f", Microsoft.VisualBasic.OpenMode.Input, OpenShare: Microsoft.VisualBasic.OpenShare.Shared);
                    var h = g.RowHeight(g.RowPos(g.BottomRow)) + g.TextMatrix(1, g.ColWidth(2));
                }
            }
            """, []);
        var c = FaithfulParts.Dedupe([own], "ScheduleMod")[0].Content;
        Assert.Contains("g.GridColor = unchecked((int)0x8000000F);", c);
        Assert.Contains("g.GridColorFixed = unchecked((int)2147483664);", c);
        Assert.Contains("var small = (int)0x0000FFFF;", c);
        Assert.Contains("g.BackColorSel = ((int)0xD7D7D7);", c);
        Assert.Contains("Share: Microsoft.VisualBasic.OpenShare.Shared", c);
        Assert.DoesNotContain("OpenShare:", c);
        Assert.Contains("g.RowHeight[g.RowPos(g.BottomRow)] + g.TextMatrix[1, g.ColWidth[2]]", c);
        Assert.Empty(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(c).GetDiagnostics());
    }

    [Fact]
    public void A_stub_with_a_default_on_a_ref_parameter_becomes_overloads_that_compile()
    {
        var stub = new FaithfulConversion.PackageFile("src/Stubs/Units/cLookup.Part3.cs", "csharp", """
            namespace Faithful.Vb6App;
            public partial class cLookup
            {
                public object DoLookup(cLookup lo, int p1, string? funcKey = null, ref bool lbSpec = default, object? p11 = null)
                {
                    throw new NotImplementedException();
                }
                public void Plain(int a, string b = "") { }
            }
            """, []);
        var c = FaithfulParts.FixRefDefaultsInStubs(stub).Content;
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(c);
        Assert.Empty(tree.GetDiagnostics());
        Assert.Contains("DoLookup(cLookup lo, int p1, string? funcKey, ref bool lbSpec, object? p11)", c);
        Assert.Contains("DoLookup(cLookup lo, int p1)", c);
        Assert.Contains("DoLookup(cLookup lo, int p1, string? funcKey, ref bool lbSpec)", c);
        Assert.DoesNotContain("lbSpec = default", c);
        Assert.Contains("public void Plain(int a, string b = \"\") { }", c);   // untouched
        var reserved = stub with { Path = "src/Vb6Runtime/Controls.cs" };   // reviewed runtime: never rewritten
        Assert.Equal(reserved.Content, FaithfulParts.FixRefDefaultsInStubs(reserved).Content);
    }

    [Fact]
    public void Own_code_with_a_default_on_a_ref_parameter_keeps_its_body_and_gets_forwarding_overloads()
    {
        var own = new FaithfulConversion.PackageFile("src/ScheduleMod.Part4.cs", "csharp", """
            namespace Faithful.Vb6App;
            public enum cFileMode { cFileInfoBrief = 1 }
            public static partial class ScheduleMod
            {
                [System.Obsolete("x")]
                public static bool Get_FX_Record(ref string[] pasRetArr, string psGradeStr, int plRecordNum,
                    ref cFileMode cMode = default, ref short piStart = default, string psStatus = "A")
                {
                    pasRetArr = new string[3];
                    return plRecordNum > 0;
                }
                static void Caller() { string[] a = []; var ok = Get_FX_Record(ref a, "9", 1); }
            }
            """, []);
        var c = FaithfulParts.FixRefDefaultsInStubs(own).Content;
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(c);
        Assert.Empty(tree.GetDiagnostics());
        Assert.DoesNotContain("= default,", c);
        Assert.Contains("public static bool Get_FX_Record(ref string[] pasRetArr, string psGradeStr, int plRecordNum,", c);
        Assert.Contains("pasRetArr = new string[3];", c);                       // the body stays on the full method
        Assert.Contains("cFileMode cMode = default!;", c);                      // shorter form: omitted ref args are locals
        Assert.Contains("return Get_FX_Record(ref pasRetArr, psGradeStr, plRecordNum, ref cMode, ref piStart, psStatus);", c);
        Assert.Contains("string psStatus = \"A\";", c);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(c, "Obsolete"));   // attributes stay on the full method only
        // It compiles: every call form resolves.
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("t", [tree],
            [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
             Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"))],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
    }

    [Fact]
    public void A_default_before_a_required_parameter_gets_the_same_forwarding_overloads()
    {
        var own = new FaithfulConversion.PackageFile("src/ScheduleMod.Part4.cs", "csharp", """
            namespace Faithful.Vb6App;
            public static partial class ScheduleMod
            {
                public static bool Get_FX_Record(ref string[,] pasRetArr, string psGradeStr = "", ref short piStart)
                {
                    piStart = 2;
                    return psGradeStr.Length > 0;
                }
                static void Caller() { string[,] a = new string[1, 1]; var ok = Get_FX_Record(ref a); short s = 0; ok = Get_FX_Record(ref a, "9", ref s); }
            }
            """, []);
        var c = FaithfulParts.FixRefDefaultsInStubs(own).Content;
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(c);
        Assert.Contains("piStart = 2;", c);
        Assert.Contains("string psGradeStr = \"\";", c);
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("t", [tree],
            [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
             Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"))],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
    }

    [Fact]
    public void A_char_literal_compared_with_a_string_becomes_a_string_literal()
    {
        var own = new FaithfulConversion.PackageFile("src/ScheduleMod.Part4.cs", "csharp", """
            using Faithful.Vb6;
            namespace Faithful.Vb6App;
            public static partial class ScheduleMod
            {
                static bool B(string s) => Strings.Mid(s, 1, 1) == 'A' || s != '\'' || s[0] == 'C' || (char)s.Length == 'D';
            }
            """, []);
        var c = FaithfulParts.CharLiteralComparisons(own).Content;
        Assert.Contains("Strings.Mid(s, 1, 1) == \"A\"", c);
        Assert.Contains("s != \"'\"", c);
        Assert.Contains("s[0] == 'C'", c);            // a string index is a char: left alone
        Assert.Contains("(char)s.Length == 'D'", c);
    }

    [Fact]
    public void An_enum_member_named_as_its_own_enum_gets_its_real_enum()
    {
        var own = new FaithfulConversion.PackageFile("src/ScheduleMod.Part5.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic static partial class ScheduleMod { static void B(cShowError e) { e.ShowMessage((int)cErrorCritical.cErrorCritical); } }\n", []);
        var stub = new FaithfulConversion.PackageFile("src/Stubs/Units/cShowError.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic enum cErrorType { cErrorCritical = 1 }\npublic class cShowError { public void ShowMessage(int t) { } }\n", []);
        var files = FaithfulParts.QualifyBareEnumMembers([own, stub], "ScheduleMod");
        Assert.Contains("e.ShowMessage((int)cErrorType.cErrorCritical)", files[0].Content);
    }

    [Fact]
    public void A_bare_enum_member_is_qualified_with_its_only_enum()
    {
        var own = new FaithfulConversion.PackageFile("src/ScheduleMod.Part3.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic static partial class ScheduleMod { static void B(cShowError e) { e.ShowMessage(cErrorCritical); var x = cErrorType.cErrorCritical; } }\n", []);
        var stub = new FaithfulConversion.PackageFile("src/Stubs/Units/cShowError.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic enum cErrorType { cErrorCritical = 1, cErrorWarning = 2 }\npublic class cShowError { public void ShowMessage(cErrorType t) { } }\n", []);
        var files = FaithfulParts.QualifyBareEnumMembers([own, stub], "ScheduleMod");
        Assert.Contains("e.ShowMessage(cErrorType.cErrorCritical)", files[0].Content);
        Assert.Contains("var x = cErrorType.cErrorCritical;", files[0].Content);   // already qualified: unchanged
        Assert.DoesNotContain("cErrorType.cErrorType", files[0].Content);

        var shadowed = own with { Content = own.Content.Replace("static void B(", "static int cErrorCritical; static void B(") };
        Assert.Equal(shadowed.Content, FaithfulParts.QualifyBareEnumMembers([shadowed, stub], "ScheduleMod")[0].Content);
    }

    [Fact]
    public void A_file_mixing_file_scoped_and_block_namespaces_gets_one_block_around_it()
    {
        var f = new FaithfulConversion.PackageFile("src/Stubs/Units/A.cs", "csharp",
            "// stub\nnamespace Faithful.Vb6App;\n\nnamespace AdvancedLookup\n{\n    public partial class AdvLookup { }\n}\n", []);
        var fixedFile = FaithfulParts.FixMixedNamespaces(f).Content;
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(fixedFile);
        Assert.Empty(tree.GetDiagnostics());
        Assert.DoesNotContain("namespace Faithful.Vb6App;", fixedFile);
        Assert.Contains("class AdvLookup", fixedFile);
        var plain = f with { Content = "namespace Faithful.Vb6App;\npublic class B { }\n" };
        Assert.Equal(plain.Content, FaithfulParts.FixMixedNamespaces(plain).Content);
    }

    private const string ScheduleMod = """
        Attribute VB_Name = "ScheduleMod"
        Option Explicit
        Public moBuildMasterSchedule As clsBuildMasterSchedule
        Public lsaMessage() As String
        Public Const MAX_SECTIONS = 99
        Public Type GradeInfo
            Low As Integer
        End Type
        Private mlHidden As Long
        Public Function Messages(ByVal iNo As Integer) As String
        End Function
        Private Sub Secret()
        End Sub
        """;

    private const string BuildCls = """
        VERSION 1.0 CLASS
        Attribute VB_Name = "clsBuildMasterSchedule"
        Public Function Messages(ByVal iNo As Integer) As String
        End Function
        """;

    private const string Unit = """
        Attribute VB_Name = "clsConflictMatrix"
        Private Sub Run()
            lsaMessage(1) = Messages(3)   ' a module function
            Set moBuildMasterSchedule = New clsBuildMasterSchedule
            If x > MAX_SECTIONS Then Secret
            Dim g As GradeInfo
        End Sub
        """;

    private static Vb6ProjectSymbols Build() => Vb6ProjectSymbols.Build(
        [("Module/ScheduleMod.bas", ScheduleMod), ("Class/Build.cls", BuildCls), ("Class/ConflictMatrix.cls", Unit)],
        [("Messages", "Public Function Messages(ByVal iNo As Integer) As String", "Module/ScheduleMod.bas"),
         ("Secret", "Private Sub Secret()", "Module/ScheduleMod.bas"),
         ("Messages", "Public Function Messages(ByVal iNo As Integer) As String", "Class/Build.cls"),
         ("Run", "Private Sub Run()", "Class/ConflictMatrix.cls")]);

    [Fact]
    public void A_unit_is_told_which_module_owns_each_routine_and_variable_it_uses()
    {
        var text = Build().RenderFor(Unit, "clsConflictMatrix");
        Assert.Contains("module `ScheduleMod`", text);
        Assert.Contains("routine `Messages` — `Public Function Messages(ByVal iNo As Integer) As String`", text);
        Assert.Contains("variable `moBuildMasterSchedule` — `Public moBuildMasterSchedule As clsBuildMasterSchedule`", text);
        Assert.Contains("variable `lsaMessage`", text);
        Assert.Contains("constant `MAX_SECTIONS`", text);
        Assert.Contains("type `GradeInfo` — `Public Type GradeInfo: Low As Integer: End Type`", text);
        Assert.Contains("class `clsBuildMasterSchedule`", text);
        Assert.DoesNotContain("Secret", text);          // private to its module
        Assert.DoesNotContain("mlHidden", text);
        Assert.DoesNotContain("Run", text);             // the unit's own
    }

    [Fact]
    public void A_unit_using_nothing_from_elsewhere_says_so()
    {
        var text = Build().RenderFor("Attribute VB_Name = \"clsX\"\nPrivate Sub A()\nEnd Sub", "clsX");
        Assert.StartsWith("(this unit uses nothing", text);
    }

    [Fact]
    public void Parts_keep_each_member_and_the_class_attributes_once()
    {
        var part2 = new FaithfulConversion.PackageFile("src/clsX.Part2.cs", "csharp", """
            namespace Faithful.Vb6App;
            [SourceUnit("Class/X.cls")]
            public partial class clsX
            {
                public void MasterRoster() { }
                public string FormatWithSpace(string s) => s;
            }
            """, ["INV-1"]);
        var part3 = new FaithfulConversion.PackageFile("src/clsX.Part3.cs", "csharp", """
            namespace Faithful.Vb6App;
            [SourceUnit("Class/X.cls")]
            public partial class clsX
            {
                public void MasterRoster() { }
                public void DoGrid() { }
                public string FormatWithSpace(string s) => s + " ";
            }
            """, []);
        var other = new FaithfulConversion.PackageFile("tests/T.cs", "csharp", "not c# at all {", []);
        var result = FaithfulParts.Dedupe([part2, part3, other]);
        Assert.Equal(part2.Content, result[0].Content);
        Assert.DoesNotContain("MasterRoster", result[1].Content);
        Assert.DoesNotContain("FormatWithSpace", result[1].Content);
        Assert.Contains("DoGrid", result[1].Content);
        Assert.DoesNotContain("SourceUnit", result[1].Content);
        Assert.Equal(other, result[2]);
    }

    [Fact]
    public void A_stub_never_declares_the_units_own_class_or_a_runtime_type()
    {
        var own = new FaithfulConversion.PackageFile("src/Stubs/Units/Messages.Part3.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic partial class frmSpec : VbForm { public void Messages() => throw new System.NotImplementedException(); }\npublic static partial class ScheduleMod { public static int X; }\n", []);
        var runtime = new FaithfulConversion.PackageFile("src/Stubs/Units/VbKey.Part4.cs", "csharp",
            "namespace Faithful.Vb6;\npublic static partial class VbKey { public const int vbKeyReturn = 13; }\n", []);
        var real = new FaithfulConversion.PackageFile("src/frmSpec.Part3.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic partial class frmSpec { public void Messages() { } }\n", []);
        var r = FaithfulParts.Dedupe([own, runtime, real], ownClass: "frmSpec");
        Assert.DoesNotContain("class frmSpec", r[0].Content);
        Assert.Contains("ScheduleMod", r[0].Content);
        Assert.DoesNotContain("VbKey", r[1].Content);
        Assert.Contains("class frmSpec", r[2].Content);   // the unit's own file keeps its class
    }

    [Fact]
    public void A_routine_a_part_only_stubbed_or_skipped_is_reported_missing()
    {
        var part = new FaithfulConversion.PackageFile("src/frmSpec.Part5.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic partial class frmSpec { public void SaveData() { } public bool Busy { get; set; } }\n", []);
        var stub = new FaithfulConversion.PackageFile("src/Stubs/Units/SetStrings.Part5.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic partial class frmSpec { public bool SetStrings() => throw new System.NotImplementedException(); }\n", []);
        var missing = FaithfulParts.MissingRoutines([part, stub], "frmSpec", ["SaveData", "Busy", "SetStrings", "ErrorMessages"]);
        Assert.Equal(["SetStrings", "ErrorMessages"], missing);
    }

    [Fact]
    public void Later_parts_see_the_signatures_earlier_parts_wrote()
    {
        var part2 = new FaithfulConversion.PackageFile("src/frmSpec.Part2.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic partial class frmSpec {\n [SourceRoutine(\"a\", \"Check\", 1, 9)]\n public bool Check(ref short iValue, string s = \"\") { return true; }\n public int Count { get; set; }\n}\n", []);
        var main = new FaithfulConversion.PackageFile("src/frmSpec.cs", "csharp", "namespace Faithful.Vb6App;\npublic partial class frmSpec : VbForm { }\n", []);
        var section = FaithfulConversion.EarlierPartsSection([main, part2], "src/frmSpec.cs");
        Assert.Contains("public bool Check(ref short iValue, string s = \"\");", section);
        Assert.Contains("public int Count { get; set; }", section);
        Assert.DoesNotContain("return true", section);
    }

    [Fact]
    public void A_repair_part_answered_with_no_files_keeps_its_previous_files()
    {
        var previous = System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            new { path = "src/clsX.cs", content = "main", derivedFromClaimIds = new[] { "C-1" } },
            new { path = "src/Stubs/Units/Menu.cs", content = "stub1" },
            new { path = "tests/clsXClaimTests.cs", content = "t1" },
            new { path = "src/clsX.Part2.cs", content = "p2" },
            new { path = "src/Stubs/Units/Menu.Part2.cs", content = "stub2" },
            new { path = "tests/clsXClaimTestsPart2.cs", content = "t2" },
            new { path = "src/Vb6Runtime/Controls.cs", content = "runtime" },
        });
        FaithfulConversion.UnitPart Part(int n) => new(n, 3, "", "", "[]", [], "src/clsX.cs");
        Assert.Equal(["src/clsX.cs", "src/Stubs/Units/Menu.cs", "tests/clsXClaimTests.cs"],
            FaithfulConversion.PreviousPartFiles(previous, Part(1), "clsX").Select(f => f.Path));
        Assert.Equal(["src/clsX.Part2.cs", "src/Stubs/Units/Menu.Part2.cs", "tests/clsXClaimTestsPart2.cs"],
            FaithfulConversion.PreviousPartFiles(previous, Part(2), "clsX").Select(f => f.Path));
        Assert.Empty(FaithfulConversion.PreviousPartFiles(previous, Part(3), "clsX"));
        Assert.Equal(["C-1"], FaithfulConversion.PreviousPartFiles(previous, Part(1), "clsX")[0].DerivedFromClaimIds);
    }

    [Fact]
    public void A_repair_round_only_regenerates_the_parts_the_errors_are_in()
    {
        var previous = System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            new { path = "src/frmX.cs", content = "main" },
            new { path = "src/frmX.Part2.cs", content = "p2" },
            new { path = "src/frmX.Part3.cs", content = "p3" },
        });
        FaithfulConversion.UnitPart Part(int n) => new(n, 3, "", "", "[]", [], "src/frmX.cs");
        const string hint = "COMPILE failed:\n- src/frmX.Part2.cs(295,9): error CS0121: The call is ambiguous";
        Assert.Equal(["src/frmX.cs"], FaithfulConversion.KeepUntouchedPart(hint, previous, Part(1), "frmX")!.Select(f => f.Path));
        Assert.Null(FaithfulConversion.KeepUntouchedPart(hint, previous, Part(2), "frmX"));
        Assert.NotNull(FaithfulConversion.KeepUntouchedPart(hint, previous, Part(3), "frmX"));
        Assert.Null(FaithfulConversion.KeepUntouchedPart("TEST_PACK failed: 2 tests", previous, Part(1), "frmX"));   // names no file
        Assert.Null(FaithfulConversion.KeepUntouchedPart(null, previous, Part(1), "frmX"));
    }

    [Fact]
    public void A_repair_answer_keeps_the_declarations_it_dropped_unless_the_errors_name_them()
    {
        var before = new List<FaithfulConversion.PackageFile>
        {
            new("src/clsX.cs", "csharp", """
                namespace Faithful.Vb6App;
                public partial class clsX
                {
                    private string mvarDataPath = "";
                    private string mvarUserPath = "";
                    private int mBroken;
                }
                public enum ReturnFolderPathType { GetExactFolder = 1 }
                """, []),
            new("src/Stubs/Units/frmProgBar.cs", "csharp", "namespace Faithful.Vb6App;\npublic partial class frmProgBar : VbForm { public void Showme(string s) { } }\n", []),
        };
        var answer = new List<FaithfulConversion.PackageFile>
        {
            new("src/clsX.cs", "csharp", "namespace Faithful.Vb6App;\npublic partial class clsX\n{\n    private string mvarUserPath = \"\";\n}\n", []),
        };
        const string hint = "src/clsX.cs(6,5): error CS0102: The type 'clsX' already contains a definition for 'mBroken'";
        var r = FaithfulParts.RestoreDropped(answer, before, hint);
        var main = r.Single(f => f.Path == "src/clsX.cs").Content;
        Assert.Contains("mvarDataPath", main);                 // dropped, put back
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(main, "mvarUserPath"));   // kept, not doubled
        Assert.DoesNotContain("mBroken", main);                // the error named it: dropping it was the fix
        Assert.Contains("enum ReturnFolderPathType", main);    // a dropped type is put back
        Assert.Contains(r, f => f.Path == "src/Stubs/Units/frmProgBar.cs");   // a dropped file is put back
    }

    [Fact]
    public void A_field_and_a_property_of_the_same_name_from_two_parts_are_one_member()
    {
        var a = new FaithfulConversion.PackageFile("src/Stubs/Units/ScheduleMod.Part2.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic partial struct GradeLevelStructure { public short TotalGradeLevels; }\n", []);
        var b = new FaithfulConversion.PackageFile("src/Stubs/Units/ScheduleMod.Part3.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic partial struct GradeLevelStructure { public short TotalGradeLevels { get; set; } public string[] GradeNames; }\n", []);
        var r = FaithfulParts.Dedupe([a, b]);
        Assert.Contains("TotalGradeLevels", r[0].Content);
        Assert.DoesNotContain("TotalGradeLevels", r[1].Content);
        Assert.Contains("GradeNames", r[1].Content);
    }

    [Fact]
    public void A_stored_package_is_re_merged_with_the_current_rules_and_left_alone_when_nothing_changes()
    {
        var manifest = System.Text.Json.JsonSerializer.Serialize(new
        {
            files = new object[]
            {
                new { path = "src/Stubs/Units/S.Part3.cs", content = "namespace Faithful.Vb6App;\npublic partial struct G { public short X { get; set; } }\n" },
                new { path = "src/Stubs/Units/S.cs", content = "namespace Faithful.Vb6App;\npublic partial struct G { public short X; }\n" },
                new { path = "src/Vb6Runtime/Controls.cs", content = "runtime, untouched" },
            },
        });
        var merged = FaithfulParts.RemergeManifest(manifest, null);
        Assert.NotNull(merged);
        using var doc = System.Text.Json.JsonDocument.Parse(merged!);
        var files = doc.RootElement.GetProperty("files").EnumerateArray().ToDictionary(f => f.GetProperty("path").GetString()!, f => f.GetProperty("content").GetString()!);
        Assert.Contains("short X;", files["src/Stubs/Units/S.cs"]);             // the main file's copy is kept
        Assert.DoesNotContain("short X", files["src/Stubs/Units/S.Part3.cs"]);
        Assert.Equal("runtime, untouched", files["src/Vb6Runtime/Controls.cs"]);
        Assert.Null(FaithfulParts.RemergeManifest(merged!, null));            // already merged: nothing to do
    }

    [Fact]
    public void A_VB6_record_read_always_goes_through_the_runtimes_typed_FileGet()
    {
        var vb6 = new FaithfulConversion.PackageFile("src/clsX.Part3.cs", "csharp",
            "using Faithful.Vb6;\nnamespace Faithful.Vb6App;\npublic partial class clsX { void R() { FileSystem.FileGet(n, ref GxRec, id); Microsoft.VisualBasic.FileSystem.FileGet(n, ref s); } }\n", []);
        var other = new FaithfulConversion.PackageFile("src/Unit.cs", "csharp",
            "namespace Faithful.Delphi;\nclass U { void R() { FileSystem.FileGet(n, ref x); } }\n", []);
        var r = FaithfulParts.Dedupe([vb6, other]);
        Assert.Contains("Vb.FileGet(n, ref GxRec, id)", r[0].Content);
        Assert.Contains("Vb.FileGet(n, ref s)", r[0].Content);
        Assert.DoesNotContain("FileSystem.FileGet", r[0].Content);
        Assert.Equal(other, r[1]);                        // not a VB6 file: untouched
    }

    [Fact]
    public void A_re_merge_brings_the_packages_runtime_up_to_date_so_rewritten_calls_compile()
    {
        var manifest = System.Text.Json.JsonSerializer.Serialize(new
        {
            files = new object[]
            {
                new { path = "src/Vb6Runtime/Interaction.cs", content = "old runtime" },
                new { path = "src/Provenance.cs", content = "provenance" },
                new { path = "src/X.cs", content = "using Faithful.Vb6;\nnamespace Faithful.Vb6App;\npublic class X { }\n" },
            },
        });
        var current = new Dictionary<string, string> { ["src/Vb6Runtime/Interaction.cs"] = "new runtime" };
        var merged = FaithfulParts.RemergeManifest(manifest, null, current);
        Assert.NotNull(merged);
        Assert.Contains("new runtime", merged);
        Assert.Contains("provenance", merged);                    // not in the map: left alone
        Assert.Null(FaithfulParts.RemergeManifest(merged!, null, current));
    }

    private const string Part2 = """
        namespace Faithful.Vb6App;
        public static partial class ScheduleMod
        {
            private static short liCount;

            public static void Caller()
            {
                GetPrinters(ref liCount);
            }

            private static void GetPrinters(ref short n, string name = "", ref short def = default)
            {
                n = 1;
            }

            public static void Other() { }
        }
        """;

    [Fact]
    public void An_error_on_a_call_to_an_own_routine_repairs_the_callee_too()
    {
        var previous = System.Text.Json.JsonSerializer.Serialize(new object[] { new { path = "src/ScheduleMod.Part2.cs", content = Part2 } });
        var part = new FaithfulConversion.UnitPart(2, 4, "", "", "[]", ["Caller", "GetPrinters", "Other"], "src/ScheduleMod.Part2.cs");
        var line = Part2.Split('\n').ToList().FindIndex(l => l.Contains("GetPrinters(ref liCount)")) + 1;
        var plan = FaithfulConversion.RoutinesToRepair(
            $"- `src/ScheduleMod.Part2.cs:{line}` CS1503: Argument 1: cannot convert from 'ref string[]' to 'ref string[*,*]'", previous, part, "ScheduleMod");
        Assert.NotNull(plan);
        Assert.Equal(["Caller", "GetPrinters"], plan!.Names);
        Assert.DoesNotContain("Other", plan.CurrentCode);
        Assert.NotNull(Astra.Api.Validation.GateFailureDigest.CompileFix("CS1503",
            "Argument 1: cannot convert from 'ref string[]' to 'ref string[*,*]'"));
    }

    [Fact]
    public void A_repair_whose_errors_sit_in_one_routine_rewrites_only_that_routine()
    {
        var previous = System.Text.Json.JsonSerializer.Serialize(new object[] { new { path = "src/ScheduleMod.Part2.cs", content = Part2 } });
        var part = new FaithfulConversion.UnitPart(2, 4, "", "", "[]", ["Caller", "GetPrinters", "Other"], "src/ScheduleMod.Part2.cs");
        var line = Part2.Split('\n').ToList().FindIndex(l => l.Contains("void GetPrinters")) + 1;
        var hint = $"- `src/ScheduleMod.Part2.cs:{line}` CS1741: A ref or out parameter cannot have a default value";
        var plan = FaithfulConversion.RoutinesToRepair(hint, previous, part, "ScheduleMod");
        Assert.NotNull(plan);
        Assert.Equal(["GetPrinters"], plan!.Names);
        Assert.Contains("void GetPrinters", plan.CurrentCode);
        Assert.DoesNotContain("Caller", plan.CurrentCode);

        // An error outside any routine regenerates the part instead.
        Assert.Null(FaithfulConversion.RoutinesToRepair("- `src/ScheduleMod.Part2.cs:3` CS0102: dup", previous, part, "ScheduleMod"));

        // A routine error plus an error in one of the part's stub files: the stub is repaired with the routine.
        var withStub = System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            new { path = "src/ScheduleMod.Part2.cs", content = Part2 },
            new { path = "src/Stubs/Units/cLookup.Part2.cs", content = "namespace Faithful.Vb6App;\npublic partial class cLookup { public void F(ref short x = 0) { } }\n" },
        });
        var both = FaithfulConversion.RoutinesToRepair(hint + "\n- `src/Stubs/Units/cLookup.Part2.cs:2` CS1741: default on ref", withStub, part, "ScheduleMod");
        Assert.NotNull(both);
        Assert.Equal(["src/Stubs/Units/cLookup.Part2.cs"], both!.Stubs!.Select(s => s.Path));

        // Errors only in a stub: the stub alone is repaired, no routine is named.
        var stubOnly = FaithfulConversion.RoutinesToRepair("- `src/Stubs/Units/cLookup.Part2.cs:2` CS0426: no such type", withStub, part, "ScheduleMod");
        Assert.NotNull(stubOnly);
        Assert.Empty(stubOnly!.Names);
        Assert.Single(stubOnly.Stubs!);
        Assert.Null(FaithfulConversion.RoutinesToRepair(null, previous, part, "ScheduleMod"));
    }

    [Fact]
    public void Rewritten_routines_are_spliced_in_place_and_everything_else_is_kept()
    {
        const string answer = """
            namespace Faithful.Vb6App;
            public static partial class ScheduleMod
            {
                private static void GetPrinters(ref short n, string name, ref short def) { n = 1; }
                private static void GetPrinters(ref short n) { string name = ""; short def = 0; GetPrinters(ref n, name, ref def); }
            }
            """;
        var spliced = FaithfulParts.SpliceRoutines(Part2, answer, "ScheduleMod", ["GetPrinters"]);
        Assert.NotNull(spliced);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(spliced!, "void GetPrinters").Count);
        Assert.DoesNotContain("= default", spliced);
        Assert.Contains("public static void Caller()", spliced);
        Assert.Contains("private static short liCount;", spliced);
        Assert.True(spliced.IndexOf("void Caller", StringComparison.Ordinal) < spliced.IndexOf("void GetPrinters", StringComparison.Ordinal));
        Assert.True(spliced.IndexOf("void GetPrinters", StringComparison.Ordinal) < spliced.IndexOf("void Other", StringComparison.Ordinal));
        Assert.Null(FaithfulParts.SpliceRoutines(Part2, "namespace X; class Y {}", "ScheduleMod", ["GetPrinters"]));
    }

    [Fact]
    public void An_answer_that_rewrote_the_whole_part_only_contributes_the_routines_asked_for()
    {
        const string whole = """
            namespace Faithful.Vb6App;
            public static partial class ScheduleMod
            {
                public static void Caller() { BROKEN(); }
                private static void GetPrinters(ref short n) { n = 2; }
                private static void NewHelper() { }
                public static void Other() { ALSO_BROKEN(); }
            }
            """;
        var spliced = FaithfulParts.SpliceRoutines(Part2, whole, "ScheduleMod", ["GetPrinters"])!;
        Assert.Contains("GetPrinters(ref liCount);", spliced);      // the old Caller is kept
        Assert.DoesNotContain("BROKEN", spliced);
        Assert.Contains("n = 2;", spliced);                         // the routine asked for is taken
        Assert.Contains("NewHelper", spliced);                      // a member the file did not have is taken
    }

    [Fact]
    public void A_library_enum_stubbed_as_a_class_with_its_own_name_becomes_global_constants()
    {
        var stub = new FaithfulConversion.PackageFile("src/Stubs/Units/frmSCMainMenu.Part2.cs", "csharp", """
            namespace Faithful.Vb6App;
            public static class pdPageSetup
            {
                public const int pdPageSetup = 1;
                public const int pdPrinterSetup = 2;
            }
            """, []);
        var code = new FaithfulConversion.PackageFile("src/ScheduleMod.Part2.cs", "csharp",
            "using Faithful.Vb6;\nnamespace Faithful.Vb6App;\npublic static partial class ScheduleMod { static void P() { V.PrintDialog(pdPageSetup.pdPageSetup); V.PrintDialog(pdPageSetup.pdPrinterSetup); } }\n", []);
        var r = FaithfulParts.Dedupe([stub, code]);
        Assert.DoesNotContain("class pdPageSetup", r[0].Content);
        Assert.Contains("static partial class Globals", r[0].Content);
        Assert.Contains("const int pdPageSetup = 1", r[0].Content);
        Assert.Contains("V.PrintDialog(Globals.pdPageSetup)", r[1].Content);
        Assert.Contains("V.PrintDialog(Globals.pdPrinterSetup)", r[1].Content);

        // The same shape used as a type elsewhere is a type: left alone.
        var typed = new FaithfulConversion.PackageFile("src/Stubs/Units/Printer.cs", "csharp",
            "namespace Faithful.Vb6App;\npublic static class ShowPageSetup { public const int ShowPageSetup = 1; }\n", []);
        var user = new FaithfulConversion.PackageFile("src/ScheduleMod.Part3.cs", "csharp",
            "using Faithful.Vb6;\nnamespace Faithful.Vb6App;\npublic static partial class ScheduleMod { static void R(ShowPageSetup p) { var x = ShowPageSetup.ShowPageSetup; } }\n", []);
        var t = FaithfulParts.Dedupe([typed, user]);
        Assert.Contains("class ShowPageSetup", t[0].Content);
        Assert.Contains("ShowPageSetup.ShowPageSetup", t[1].Content);
    }

    [Fact]
    public void A_module_qualified_name_of_a_namespace_level_type_loses_the_module()
    {
        var module = new FaithfulConversion.PackageFile("src/ScheduleMod.cs", "csharp", """
            namespace Faithful.Vb6App;
            public enum cFileMode { cFileInfoBrief = 1 }
            public static partial class ScheduleMod
            {
                public enum Inner { A }
                public static int cFileMode2;
            }
            """, []);
        var stub = new FaithfulConversion.PackageFile("src/Stubs/Units/Globals.Part3.cs", "csharp", """
            namespace Faithful.Vb6App;
            public static partial class Globals
            {
                public static bool Get(ScheduleMod.cFileMode m, ScheduleMod.Inner i) => m == ScheduleMod.cFileMode.cFileInfoBrief;
            }
            """, []);
        var r = FaithfulParts.Dedupe([module, stub]);
        Assert.Contains("Get(cFileMode m, ScheduleMod.Inner i)", r[1].Content);   // nested type keeps its qualifier
        Assert.Contains("m == cFileMode.cFileInfoBrief", r[1].Content);
    }

    [Fact]
    public void A_VB6_function_returning_through_its_own_name_gets_a_result_local()
    {
        var f = new FaithfulConversion.PackageFile("src/ScheduleMod.Part2.cs", "csharp", """
            using Faithful.Vb6;
            namespace Faithful.Vb6App;
            public static partial class ScheduleMod
            {
                public static string Num2Date(int n)
                {
                    if (n == 0) { Num2Date = ""; return Num2Date; }
                    Num2Date = n.ToString();
                    var again = Num2Date(n - 1);
                }
                public static void NotAFunction() { }
            }
            """, []);
        var c = FaithfulParts.Dedupe([f])[0].Content;
        Assert.Contains("string Num2Date_Result = default!;", c);
        Assert.Contains("Num2Date_Result = \"\"; return Num2Date_Result;", c);
        Assert.Contains("Num2Date_Result = n.ToString();", c);
        Assert.Contains("Num2Date(n - 1)", c);                       // the call stays a call
        Assert.Contains("return Num2Date_Result;", c.Substring(c.IndexOf("Num2Date(n - 1)", StringComparison.Ordinal)));
    }

    /// <summary>Re-merge a downloaded package with the current rules: set FAITHFUL_PACKAGE_DIR (and FAITHFUL_CLASS);
    /// every src/*.cs file is rewritten in place, so the folder can then be built.</summary>
    [Fact]
    public void A_real_package_can_be_re_merged_on_request()
    {
        var dir = Environment.GetEnvironmentVariable("FAITHFUL_PACKAGE_DIR");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        var files = Directory.EnumerateFiles(Path.Combine(dir, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(dir, p).Replace('\\', '/'))
            .Where(p => !p.StartsWith("src/Vb6Runtime/") && p != "src/Provenance.cs")
            .OrderBy(p => p.Contains(".Part") ? 1 : 0).ThenBy(p => p, StringComparer.Ordinal)
            .Select(p => new FaithfulConversion.PackageFile(p, "csharp", File.ReadAllText(Path.Combine(dir, p)), []))
            .ToList();
        foreach (var f in FaithfulParts.Dedupe(files, Environment.GetEnvironmentVariable("FAITHFUL_CLASS")))
            File.WriteAllText(Path.Combine(dir, f.Path), f.Content);
    }

    /// <summary>For a look at a real project: set VB6_FACTS_DIR (a folder of .frm/.cls/.bas) and VB6_UNIT (a file in it).</summary>
    [Fact]
    public void A_real_projects_symbols_can_be_shown_on_request()
    {
        var dir = Environment.GetEnvironmentVariable("VB6_FACTS_DIR");
        var unit = Environment.GetEnvironmentVariable("VB6_UNIT");
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(unit) || !Directory.Exists(dir)) return;
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(Evidence.Vb6Facts.IsVb6)
            .Select(p => (Path: Path.GetRelativePath(dir, p).Replace('\\', '/'), Text: File.ReadAllText(p, System.Text.Encoding.Latin1))).ToList();
        var routines = files.SelectMany(f => System.Text.RegularExpressions.Regex.Matches(f.Text,
                @"^\s*((?:Public|Private|Friend)\s+)?(?:Static\s+)?(?:Sub|Function|Property\s+(?:Get|Let|Set))\s+(\w+)[^\r\n]*", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => (m.Groups[2].Value, m.Value.Trim(), f.Path))).ToList();
        var symbols = Vb6ProjectSymbols.Build(files, routines);
        var text = files.First(f => f.Path.EndsWith(unit, StringComparison.OrdinalIgnoreCase)).Text;
        File.WriteAllText(Path.Combine(dir, "..", "vb6-symbols.txt"), symbols.RenderFor(text, FaithfulConversion.Vb6NameOf(text) ?? ""));
    }
}
