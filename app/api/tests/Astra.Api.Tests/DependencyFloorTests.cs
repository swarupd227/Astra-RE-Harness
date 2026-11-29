using System.Text.Json.Nodes;
using Astra.Api.Llm;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>A generated package never goes back below the archetype's dependency versions.</summary>
public class DependencyFloorTests
{
    private static readonly Dictionary<string, string> Reference = new()
    {
        [DependencyFloor.PackageJson] = """{"dependencies":{"react":"18.3.1"},"devDependencies":{"vite":"6.4.4","jest":"29.7.0"}}""",
        [DependencyFloor.Requirements] = "fastapi==0.115.5\npytest==9.0.3\n",
    };

    [Fact]
    public void Older_pins_are_raised_newer_and_unknown_ones_are_left_alone()
    {
        var files = new JsonArray
        {
            new JsonObject { ["path"] = DependencyFloor.PackageJson, ["content"] = """{"dependencies":{"react":"18.3.1","zod":"3.0.0"},"devDependencies":{"vite":"^5.4.11","jest":"30.0.0"}}""" },
            new JsonObject { ["path"] = DependencyFloor.Requirements, ["content"] = "fastapi==0.115.6\npytest==8.3.4  # tests\nhttpx==0.27.0\n" },
            new JsonObject { ["path"] = "backend/app/main.py", ["content"] = "pytest==1.0" },
        };
        var changed = DependencyFloor.Apply(files, Reference);

        Assert.Equal(new[] { "vite ^5.4.11 → 6.4.4", "pytest 8.3.4 → 9.0.3" }, changed);
        var pkg = JsonNode.Parse(files[0]!["content"]!.GetValue<string>())!;
        Assert.Equal("6.4.4", pkg["devDependencies"]!["vite"]!.GetValue<string>());
        Assert.Equal("30.0.0", pkg["devDependencies"]!["jest"]!.GetValue<string>());    // newer stays
        Assert.Equal("3.0.0", pkg["dependencies"]!["zod"]!.GetValue<string>());         // not in the archetype
        Assert.Equal("fastapi==0.115.6\npytest==9.0.3  # tests\nhttpx==0.27.0\n", files[1]!["content"]!.GetValue<string>());
        Assert.Equal("pytest==1.0", files[2]!["content"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("5.4.11", "6.4.4", true)]
    [InlineData("8.3.4", "9.0.3", true)]
    [InlineData("6.4.4", "6.4.4", false)]
    [InlineData("6.10.0", "6.4.4", false)]
    [InlineData("latest", "6.4.4", false)]
    public void Versions_compare_by_number(string a, string b, bool older) => Assert.Equal(older, DependencyFloor.Older(a, b));
}
