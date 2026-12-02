using Astra.Api.Llm;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// Extraction prompts show the source with line numbers and say which lines are the unit (backlog E15/E19: claims
/// were cited one line off; Main.java holds two units named `withdraw`). Without the unit's lines nothing changes.
/// </summary>
public class PromptUnitLocationTests
{
    private static ExtractionRequest Request(int? start, int? end) => new(
        Guid.NewGuid(), "withdraw", "Main.java", "class A {\n  void x() {}\n}", 3, "java-extract-java-spring", "v1.1",
        SourceLanguage: "java", TargetStack: "java-spring", UnitLineStart: start, UnitLineEnd: end);

    [Fact]
    public void Lines_are_numbered_right_aligned_with_a_bar()
    {
        var text = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"line{i}"));
        var numbered = AnthropicPromptTemplate.NumberLines(text).Split('\n');
        Assert.Equal(" 1| line1", numbered[0]);
        Assert.Equal("12| line12", numbered[11]);
    }

    [Fact]
    public void Windows_line_endings_number_the_same()
    {
        Assert.Equal("1| a\n2| b", AnthropicPromptTemplate.NumberLines("a\r\nb"));
    }

    [Fact]
    public void The_unit_note_names_its_lines_and_the_rules()
    {
        var note = AnthropicPromptTemplate.UnitLocation(Request(42, 53));
        Assert.Contains("`withdraw` is lines 42–53", note);
        Assert.Contains("cite", note);
        Assert.Contains("State each fact once", note);
    }

    [Fact]
    public void Without_unit_lines_there_is_no_note()
    {
        Assert.Equal("", AnthropicPromptTemplate.UnitLocation(Request(null, null)));
    }
}
