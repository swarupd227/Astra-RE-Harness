using System.Text.Json;
using Astra.Api.Validation.WorkbookEquivalence;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>An outside request is claimed only by a routine that sends it, itself or through a routine it calls.</summary>
public class OutsideRequestGroundingTests
{
    private static readonly JsonElement Spec = JsonDocument.Parse("""
        {"outside_requests":[{"id":"OSR-1","method":"POST","url":"https://rater.example/rate","body":{"a":"{x}"}}],"invariants":[]}
        """).RootElement;

    private const string Builder = "Private Function BuildRequestJson() As String\n  BuildRequestJson = \"{\" & Q(x) & \"}\"\nEnd Function";
    private const string Sender = "Private Function PostJson(body As String) As String\n  http.Open \"POST\", url, False\n  http.Send body\nEnd Function";
    private const string Caller = "Public Sub CalculateApiPremium()\n  body = BuildRequestJson()\n  r = PostJson(body)\nEnd Sub";

    private static readonly Dictionary<string, string> Lines = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BuildRequestJson"] = Builder, ["PostJson"] = Sender, ["Q"] = "Function Q(v)\n Q = \"\"\"\" & v & \"\"\"\"\nEnd Function",
    };
    private static readonly Dictionary<string, string[]> Calls = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BuildRequestJson"] = new[] { "Q" }, ["PostJson"] = Array.Empty<string>(), ["Q"] = Array.Empty<string>(),
    };

    private static JsonElement? Ground(string lines, params string[] callees) =>
        OutsideRequestGrounding.Ground(Spec, lines, callees, n => Calls.GetValueOrDefault(n, Array.Empty<string>()), n => Lines.GetValueOrDefault(n));

    [Fact]
    public void A_body_builder_that_sends_nothing_loses_the_claim_and_keeps_the_rest()
    {
        var g = Ground(Builder, "Q");
        Assert.NotNull(g);
        Assert.Equal(0, g!.Value.GetProperty("outside_requests").GetArrayLength());
        Assert.True(g.Value.TryGetProperty("invariants", out _));
    }

    [Fact]
    public void The_routine_that_sends_and_the_one_that_calls_the_sender_keep_it()
    {
        Assert.Null(Ground(Sender));                                   // .Open / .Send in its own lines
        Assert.Null(Ground(Caller, "BuildRequestJson", "PostJson"));   // calls the sender
        Assert.True(OutsideRequestGrounding.SendsRequest("  http.Send body"));
        Assert.False(OutsideRequestGrounding.SendsRequest("s = \"Send it\""));
    }

    [Fact]
    public void A_callee_that_cannot_be_read_keeps_the_claim_and_a_spec_without_requests_is_untouched()
    {
        Assert.Null(Ground(Builder, "Unknown"));
        Assert.Null(OutsideRequestGrounding.Ground(JsonDocument.Parse("{\"outside_requests\":[]}").RootElement, Builder,
            Array.Empty<string>(), _ => Array.Empty<string>(), _ => null));
    }
}
