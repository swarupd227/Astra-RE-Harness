using Astra.Api.Llm;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>Names a converted unit uses but never got declared are added from the symbol table / its own source.</summary>
public class Vb6MissingDeclarationsTests
{
    private const string Symbols = """
        - module `mApFile`:
            - routine `FileExists` — `Public Function FileExists(ByVal psFilename As String, Optional pbNoNetworkCheck As Boolean) As Boolean`
            - routine `HandleError` — `Public Function HandleError(Optional ByVal tintFNum%, Optional tstrPathFile$)`
        - module `modGnlLookup`:
            - variable `msDataPath` — `Public msDataPath       As String`
        - class `cAPFile`:
            - routine `MaxRecs` — `Public Property Get MaxRecs() As Long`
        """;

    private const string UnitSource = """
        Attribute VB_Name = "ScheduleMod"
        Option Explicit
        Public Const SUPER_DELUXE_SPEC_FILE = "SuperDeluxeSpec.FSC"
        Public Const MAX_SECTIONS = 99
        Public gsUserName As String
        Public Function Messages() As Integer
        End Function
        """;

    private static FaithfulConversion.PackageFile Code(string body) => new("src/ScheduleMod.Part2.cs", "csharp",
        "using Faithful.Vb6;\nusing static Faithful.Vb6App.mApFile;\nnamespace Faithful.Vb6App;\npublic static partial class ScheduleMod\n{\n" + body + "\n}\n", []);

    [Fact]
    public void A_used_but_undeclared_module_member_is_stubbed_from_the_symbol_table()
    {
        var files = Vb6MissingDeclarations.Fill(
            [Code("static void R() { if (!FileExists(msDataPath + SUPER_DELUXE_SPEC_FILE)) HandleError(1); var n = MaxRecs; }"),
             new("src/Stubs/Units/mApFile.cs", "csharp", "namespace Faithful.Vb6App;\npublic static class mApFile { }\n", [])],
            Symbols, UnitSource, "ScheduleMod", isModule: true);

        var apFile = files.Single(f => f.Path == "src/Stubs/Units/mApFile.Missing.cs").Content;
        Assert.Contains("public static partial class mApFile", apFile);
        Assert.Contains("public static bool FileExists(string psFilename, bool pbNoNetworkCheck = false)", apFile);
        Assert.Contains("public static object HandleError(short tintFNum = 0, string tstrPathFile = \"\")", apFile);
        Assert.Contains("public static string msDataPath = \"\";", files.Single(f => f.Path == "src/Stubs/Units/modGnlLookup.Missing.cs").Content);

        var own = files.Single(f => f.Path == "src/ScheduleMod.Declarations.cs").Content;
        Assert.Contains("public const string SUPER_DELUXE_SPEC_FILE = \"SuperDeluxeSpec.FSC\";", own);
        Assert.DoesNotContain("MAX_SECTIONS", own);            // not used: not added
        Assert.DoesNotContain(files, f => f.Content.Contains("MaxRecs =>"));   // a class's member needs its object: left alone
    }

    [Fact]
    public void The_same_name_on_an_unrelated_type_does_not_count_and_an_earlier_missing_file_is_kept()
    {
        var files = Vb6MissingDeclarations.Fill(
            [Code("static void R() { if (!mApFile.FileExists(\"x\")) HandleError(1); }"),
             new("src/Stubs/Scripting/FileSystemObject.cs", "csharp",
                 "namespace Faithful.Vb6App;\npublic class FileSystemObject { public bool FileExists(string p) => true; }\n", []),
             new("src/Stubs/Units/mApFile.Missing.cs", "csharp",
                 "namespace Faithful.Vb6App;\npublic static partial class mApFile\n{\n    public static object HandleError(short tintFNum = 0, string tstrPathFile = \"\") => throw new NotImplementedException();\n}\n", [])],
            Symbols, UnitSource, "ScheduleMod", isModule: true);

        var apFile = files.Single(f => f.Path == "src/Stubs/Units/mApFile.Missing.cs").Content;
        Assert.Contains("public static bool FileExists(string psFilename, bool pbNoNetworkCheck = false)", apFile);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(apFile, "HandleError\\("));   // kept once, not dropped or repeated
        Assert.Empty(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(apFile).GetDiagnostics());
    }

    [Fact]
    public void Nothing_is_added_when_everything_used_is_declared()
    {
        var code = Code("public const string SUPER_DELUXE_SPEC_FILE = \"x\"; static void R() { var s = SUPER_DELUXE_SPEC_FILE; }");
        var files = Vb6MissingDeclarations.Fill([code], Symbols, UnitSource, "ScheduleMod", isModule: true);
        Assert.Single(files);
    }
}
