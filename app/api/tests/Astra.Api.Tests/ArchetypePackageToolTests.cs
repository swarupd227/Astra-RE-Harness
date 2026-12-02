using System.Text.Json;
using Astra.Api.Llm;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>The archetype package comes back through a forced tool whose input is the same files object the parser reads.</summary>
public class ArchetypePackageToolTests
{
    [Fact]
    public void The_forced_tool_asks_for_the_files_array_the_parser_reads()
    {
        var tool = AnthropicScaffoldProvider.EmitArchetypePackageTool();
        Assert.Equal("emit_package", tool["name"]);
        var schema = JsonSerializer.SerializeToElement(tool["input_schema"]);
        Assert.Equal("files", schema.GetProperty("required")[0].GetString());
        var item = schema.GetProperty("properties").GetProperty("files").GetProperty("items");
        Assert.Equal(new[] { "path", "content" }, item.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.True(item.GetProperty("properties").TryGetProperty("derivedFromClaimIds", out _));
    }
}
