using System.Text.Json;
using Astra.Api.Artefacts;
using Astra.Api.Copilot;
using Astra.Api.Llm.CleanArchitecture;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>The Clean Architecture stage's pure rules: which files are restructured, what an answer may change, the
/// fallback to 1:1, error attribution, the layer map, the project switch and the sentences that start it.</summary>
public class CleanArchitectureTests
{
    private static Dictionary<string, string> Package() => new(StringComparer.Ordinal)
    {
        ["Faithful.Unit.csproj"] = "<Project />",
        ["src/Provenance.cs"] = "namespace Faithful.Provenance;",
        ["src/Vb6Runtime/Controls.cs"] = "namespace Faithful.Vb6;",
        ["src/Stubs/Units/Globals.cs"] = "namespace Faithful.Vb6App; public static class Globals { }",
        ["src/ScheduleMod.Part3.cs"] = "namespace Faithful.Vb6App;\npublic static partial class ScheduleMod { public static int C() => 3; }",
        ["src/ScheduleMod.cs"] = "namespace Faithful.Vb6App;\npublic static partial class ScheduleMod { public static string gsPath = \"\"; }",
        ["src/ScheduleMod.Part2.cs"] = "namespace Faithful.Vb6App;\npublic static partial class ScheduleMod { public static int B(ref int x) => x; }",
        ["src/View_frmX.razor"] = "<p/>",
        ["tests/ScheduleModClaimTests.cs"] = "namespace Faithful.Tests;",
    };

    [Fact]
    public void Own_parts_are_the_class_files_declarations_first()
    {
        var parts = CleanLayers.OwnParts(Package());
        Assert.Equal(["src/ScheduleMod.cs", "src/ScheduleMod.Part2.cs", "src/ScheduleMod.Part3.cs"], parts.Select(p => p.Path));
        Assert.Equal([1, 2, 3], parts.Select(p => p.Number));
        Assert.All(parts, p => Assert.Equal("ScheduleMod", p.ClassName));
    }

    [Fact]
    public void An_answer_may_change_only_its_facade_and_its_class_layer_folders()
    {
        var part = CleanLayers.OwnParts(Package())[1];
        var (accepted, dropped) = CleanLayers.Accept(
        [
            ("src/ScheduleMod.Part2.cs", "facade"),
            ("src/Application/ScheduleMod/ScheduleModService.Part2.cs", "svc"),
            ("src/Domain/ScheduleMod/Grade.cs", "dom"),
            ("src/Application/Other/Leak.cs", "no"),
            ("tests/ScheduleModClaimTests.cs", "no"),
            ("src/Vb6Runtime/Controls.cs", "no"),
            ("src/ScheduleMod.cs", "another part's file"),
            ("src/Domain/ScheduleMod/../../Escape.cs", "no"),
        ], part);
        Assert.Equal(["src/Application/ScheduleMod/ScheduleModService.Part2.cs", "src/Domain/ScheduleMod/Grade.cs", "src/ScheduleMod.Part2.cs"],
            accepted.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(5, dropped.Count);
    }

    [Fact]
    public void A_part_not_restructured_keeps_its_1to1_file_and_everything_else_is_carried_over()
    {
        var original = Package();
        var parts = CleanLayers.OwnParts(original);
        var restructured = new Dictionary<int, IReadOnlyDictionary<string, string>>
        {
            [2] = new Dictionary<string, string> { ["src/ScheduleMod.Part2.cs"] = "FACADE2", ["src/Application/ScheduleMod/S2.cs"] = "S2" },
        };
        var files = CleanLayers.Compose(original, restructured, parts);
        Assert.Equal("FACADE2", files["src/ScheduleMod.Part2.cs"]);
        Assert.Equal("S2", files["src/Application/ScheduleMod/S2.cs"]);
        Assert.Equal(original["src/ScheduleMod.cs"], files["src/ScheduleMod.cs"]);
        foreach (var k in original.Keys.Where(k => k != "src/ScheduleMod.Part2.cs")) Assert.Equal(original[k], files[k]);

        // Dropping the part (the fallback) gives back exactly the 1:1 package.
        Assert.Equal(original, CleanLayers.Compose(original, new Dictionary<int, IReadOnlyDictionary<string, string>>(), parts));
    }

    [Fact]
    public void Compile_errors_point_at_the_part_that_wrote_the_file()
    {
        var parts = CleanLayers.OwnParts(Package());
        var restructured = new Dictionary<int, IReadOnlyDictionary<string, string>>
        {
            [1] = new Dictionary<string, string> { ["src/ScheduleMod.cs"] = "F1", ["src/Application/ScheduleMod/ScheduleModService.cs"] = "S" },
            [3] = new Dictionary<string, string> { ["src/ScheduleMod.Part3.cs"] = "F3", ["src/Domain/ScheduleMod/Grade.cs"] = "G" },
        };
        var log = """
            /tmp/astra-compile-1/src/Application/ScheduleMod/ScheduleModService.cs(12,5): error CS0103: The name 'x' does not exist in the current context [/tmp/astra-compile-1/Faithful.Unit.csproj]
            /tmp/astra-compile-1/src/ScheduleMod.Part2.cs(3,1): error CS0246: The type 'Y' could not be found [/tmp/astra-compile-1/Faithful.Unit.csproj]
            /tmp/astra-compile-1/src/Application/ScheduleMod/ScheduleModService.cs(12,5): error CS0103: The name 'x' does not exist in the current context [/tmp/astra-compile-1/Faithful.Unit.csproj]
            """;
        var paths = CleanLayers.Compose(Package(), restructured, parts).Keys;
        var errors = CleanLayers.Errors(log, paths);
        Assert.Equal(2, errors.Count);
        Assert.Equal("src/Application/ScheduleMod/ScheduleModService.cs", errors[0].Path);
        Assert.Equal("CS0103", errors[0].Code);
        // Part 2 is still 1:1, so an error in its file names no restructured part.
        Assert.Equal([1], CleanLayers.PartsWithErrors(errors, restructured, parts).Order());
    }

    [Fact]
    public void The_layer_map_reads_the_moved_routines_source_attributes()
    {
        var files = new Dictionary<string, string>
        {
            ["src/Application/ScheduleMod/ScheduleModService.cs"] = """
                namespace Faithful.Vb6App.Application;
                using Faithful.Provenance;
                public sealed partial class ScheduleModService
                {
                    [SourceRoutine("Scheduling/Module/ScheduleMod.bas", "Get_FX_Record", 1200, 1290)]
                    public bool Get_FX_Record(string[,] a) => true;
                    public void Helper() { }
                }
                """,
            ["src/Domain/ScheduleMod/Rules.cs"] = """
                namespace Faithful.Vb6App.Domain;
                public static class Rules { [Faithful.Provenance.SourceRoutine("Scheduling/Module/ScheduleMod.bas", "FormatGrade", 10, 20)] public static string FormatGrade(int g) => ""; }
                """,
            ["src/ScheduleMod.cs"] = """
                namespace Faithful.Vb6App;
                public static partial class ScheduleMod { [SourceRoutine("Scheduling/Module/ScheduleMod.bas", "Get_FX_Record", 1200, 1290)] public static bool Get_FX_Record(string[,] a) => true; }
                """,
        };
        var map = CleanLayers.LayerMap(files);
        Assert.Equal(2, map.Count);   // the facade is not a layer; a helper without the attribute is not mapped
        var app = Assert.Single(map, r => r.Layer == "Application");
        Assert.Equal("ScheduleModService.Get_FX_Record", app.Member);
        Assert.Equal(("Get_FX_Record", 1200, 1290), (app.Routine, app.LineStart, app.LineEnd));
        Assert.Equal("Domain", Assert.Single(map, r => r.Routine == "FormatGrade").Layer);
        var md = CleanLayers.Describe("ScheduleMod", "src-id", CleanLayers.OwnParts(Package()), new HashSet<int> { 1, 3 }, map, ["note"]);
        Assert.Contains("Parts restructured: 2 of 3", md);
        Assert.Contains("`src/ScheduleMod.Part2.cs`", md);
        Assert.Contains("| Application | `ScheduleModService.Get_FX_Record`", md);
    }

    [Fact]
    public void The_outline_shows_types_and_signatures_without_bodies()
    {
        var o = CleanLayers.Outline([new("src/Application/ScheduleMod/S.cs", """
            namespace Faithful.Vb6App.Application;
            public sealed partial class ScheduleModService
            {
                private readonly IScheduleModFiles _files;
                public ScheduleModService(IScheduleModFiles files) { _files = files; }
                public int Total(int a, ref int b) { return a + b; }
            }
            public partial interface IScheduleModFiles { string Read(string path); }
            """)]);
        Assert.Contains("public sealed partial class ScheduleModService {", o);
        Assert.Contains("public int Total(int a, ref int b);", o);
        Assert.Contains("public ScheduleModService(IScheduleModFiles files);", o);
        Assert.Contains("public partial interface IScheduleModFiles {", o);
        Assert.DoesNotContain("return a + b", o);
    }

    [Fact]
    public async Task The_mock_writer_keeps_the_facade_and_adds_one_port()
    {
        var parts = CleanLayers.OwnParts(Package());
        var w = new MockLayeredWriter();
        var a1 = await w.WriteAsync(null!, new LayeredRequest("ScheduleMod", parts[0], 3, Package()[parts[0].Path], "", "", ""), default);
        var a2 = await w.WriteAsync(null!, new LayeredRequest("ScheduleMod", parts[1], 3, Package()[parts[1].Path], "", "", ""), default);
        Assert.Equal(2, a1.Files.Count);
        Assert.Contains(a1.Files, f => f.Path == "src/Application/ScheduleMod/IScheduleModService.cs");
        Assert.Single(a2.Files);
        Assert.Equal(Package()[parts[1].Path], a2.Files[0].Content);
    }

    [Fact]
    public void Only_a_1to1_package_can_be_restructured()
    {
        Assert.True(CleanLayers.CanRestructure("dotnet10-faithful"));
        Assert.False(CleanLayers.CanRestructure("dotnet10"));
        Assert.False(CleanLayers.CanRestructure(CleanLayers.TargetStack));
        Assert.True(Astra.Api.Llm.TargetStacks.IsKnown(CleanLayers.TargetStack));
    }

    [Fact]
    public void The_project_switch_is_validated_and_kept()
    {
        using var on = JsonDocument.Parse("""{"cleanArchitecture": true, "targetStack": "dotnet10-faithful"}""");
        var (s, errors) = ProjectSettings.Validate(on.RootElement);
        Assert.Empty(errors);
        Assert.True(s!.CleanArchitecture);
        Assert.True(ProjectSettings.Parse(s.ToJson()).CleanArchitecture);
        Assert.False(ProjectSettings.Parse("{}").CleanArchitecture);
        using var bad = JsonDocument.Parse("""{"cleanArchitecture": "yes"}""");
        Assert.Contains("cleanArchitecture must be true or false", ProjectSettings.Validate(bad.RootElement).Errors);
    }

    [Theory]
    [InlineData("Turn on clean architecture for this project", "set_clean_architecture")]
    [InlineData("Use clean architecture for this project", "set_clean_architecture")]
    [InlineData("Turn off clean architecture", "set_clean_architecture")]
    [InlineData("Restructure `ScheduleMod` into clean architecture", "restructure_clean_architecture")]
    [InlineData("Restructure ShowNHideTlbButtons into clean architecture", "restructure_clean_architecture")]
    [InlineData("Convert `X` 1:1 to .NET 10", null)]
    public void Sentences_route_to_the_clean_architecture_tools(string sentence, string? tool)
    {
        var routed = MockCopilotBrain.RouteOrNull(sentence);
        if (tool is null) { Assert.True(routed is null || !routed.Value.Tool.Contains("clean")); return; }
        Assert.Equal(tool, routed!.Value.Tool);
        var input = JsonSerializer.SerializeToElement(routed.Value.Input);
        if (tool == "set_clean_architecture")
            Assert.Equal(!sentence.Contains("off"), input.GetProperty("enabled").GetBoolean());
        else
            Assert.Equal(sentence.Contains('`') ? "ScheduleMod" : "ShowNHideTlbButtons", input.GetProperty("subroutineId").GetString());
    }
}
