using System.Text.Json;
using Astra.Api.Endpoints;
using Astra.Api.Llm;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>
/// Claude is reached either directly (Anthropic API key) or through Azure AI Foundry (managed identity, no key), and the
/// platform can switch between them at any time: one place decides the address, the credentials and the model id.
/// </summary>
[Collection(nameof(AnthropicRouteTests))]
public class AnthropicRouteTests : IDisposable
{
    public AnthropicRouteTests() => AnthropicRoute.TokenSourceOverride = () => "test-token";
    public void Dispose() => AnthropicRoute.TokenSourceOverride = null;

    private static AnthropicOptions Direct() => new() { ApiKey = "sk-ant-test-key-value-000000000000", BaseUrl = "https://api.anthropic.com" };
    private static AnthropicOptions Foundry(string? opus = null) => new()
    {
        ApiKey = "sk-ant-test-key-value-000000000000",
        Route = AnthropicRoute.Foundry,
        FoundryEndpoint = "https://astra-test.services.ai.azure.com/",
        FoundryOpusDeployment = opus,
    };

    private const string Body = """
        {"model":"claude-sonnet-4-5-20250929","max_tokens":10,
         "system":[{"type":"text","text":"rules","cache_control":{"type":"ephemeral"}}],
         "tools":[{"name":"t","input_schema":{"type":"object"}}],"tool_choice":{"type":"tool","name":"t"},
         "messages":[{"role":"user","content":"hi"}]}
        """;

    [Fact]
    public async Task The_direct_route_sends_the_key_to_anthropic_and_the_body_unchanged()
    {
        using var req = AnthropicRoute.Prepare(Direct(), Body);
        Assert.Equal("https://api.anthropic.com/v1/messages", req.RequestUri!.ToString());
        Assert.Equal("sk-ant-test-key-value-000000000000", req.Headers.GetValues("x-api-key").Single());
        Assert.Null(req.Headers.Authorization);
        Assert.Equal("2023-06-01", req.Headers.GetValues("anthropic-version").Single());
        Assert.Equal(Body, await req.Content!.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_foundry_route_signs_in_with_azure_sends_no_key_and_names_the_deployment()
    {
        using var req = AnthropicRoute.Prepare(Foundry(), Body);
        Assert.Equal("https://astra-test.services.ai.azure.com/anthropic/v1/messages", req.RequestUri!.ToString());
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Equal("test-token", req.Headers.Authorization.Parameter);
        Assert.False(req.Headers.Contains("x-api-key"));

        using var sent = JsonDocument.Parse(await req.Content!.ReadAsStringAsync());
        Assert.Equal("claude-sonnet-4-6", sent.RootElement.GetProperty("model").GetString());
        // Everything else (caching, forced tool use) is sent as written.
        Assert.Equal("ephemeral", sent.RootElement.GetProperty("system")[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("t", sent.RootElement.GetProperty("tool_choice").GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("claude-sonnet-4-5-20250929", null, "claude-sonnet-4-6")]
    [InlineData("claude-haiku-4-5-20251001", null, "claude-haiku-4-5")]
    [InlineData("claude-opus-4-1", null, "claude-sonnet-4-6")]
    [InlineData("claude-opus-4-1", "claude-opus-4-6", "claude-opus-4-6")]
    [InlineData(null, null, "claude-sonnet-4-6")]
    public void On_foundry_each_model_family_goes_to_its_deployment(string? asked, string? opusDeployment, string expected) =>
        Assert.Equal(expected, AnthropicRoute.ModelFor(Foundry(opusDeployment), asked));

    [Fact]
    public void On_the_direct_route_the_model_is_sent_as_asked() =>
        Assert.Equal("claude-haiku-4-5-20251001", AnthropicRoute.ModelFor(Direct(), "claude-haiku-4-5-20251001"));

    [Fact]
    public void A_route_is_ready_with_a_key_for_direct_and_an_endpoint_for_foundry()
    {
        Assert.True(AnthropicRoute.Ready(Direct()));
        Assert.False(AnthropicRoute.Ready(new AnthropicOptions()));
        Assert.True(AnthropicRoute.Ready(new AnthropicOptions { Route = "foundry", FoundryEndpoint = "https://x.services.ai.azure.com" }));
        Assert.False(AnthropicRoute.Ready(new AnthropicOptions { Route = "foundry" }));
    }

    [Theory]
    [InlineData("sk-ant-x", null, null, true)]
    [InlineData(null, "foundry", "https://x.services.ai.azure.com", true)]
    [InlineData(null, "foundry", null, false)]
    [InlineData(null, "direct", "https://x.services.ai.azure.com", false)]
    [InlineData(null, null, null, false)]
    public void At_start_up_either_a_key_or_a_foundry_endpoint_wires_the_real_providers(string? key, string? route, string? endpoint, bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:Anthropic:ApiKey"] = key,
            ["Llm:Anthropic:Route"] = route,
            ["Llm:Anthropic:FoundryEndpoint"] = endpoint,
        }).Build();
        Assert.Equal(expected, AnthropicRoute.Configured(config));
    }

    [Theory]
    [InlineData("direct", null, true)]
    [InlineData("foundry", "https://astra-foundry-x.services.ai.azure.com", true)]
    [InlineData("foundry", "https://astra-foundry-x.cognitiveservices.azure.com", true)]
    [InlineData("foundry", null, false)]
    [InlineData("foundry", "http://astra-foundry-x.services.ai.azure.com", false)]
    [InlineData("foundry", "https://evil.example.com", false)]
    [InlineData("foundry", "https://astra-foundry-x.services.ai.azure.com/anthropic", false)]
    [InlineData("openai", null, false)]
    public void Only_a_known_route_and_an_azure_foundry_address_are_accepted(string route, string? endpoint, bool ok) =>
        Assert.Equal(ok, LlmSettingsEndpoints.RouteRefusal(route, endpoint) is null);

    /// <summary>Nothing outside the route sets the address or the credentials, so switching covers every call.</summary>
    [Fact]
    public void Only_the_route_sets_the_anthropic_key_header()
    {
        var root = SourceTree.ApiRoot();
        var offenders = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Replace('\\', '/').Contains("/bin/") && !f.Replace('\\', '/').Contains("/obj/"))
            .Where(f => Path.GetFileName(f) is not ("AnthropicRoute.cs" or "LlmSettingsEndpoints.cs"))
            .Where(f => File.ReadAllText(f).Contains("\"x-api-key\"", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();
        Assert.True(offenders.Count == 0, "Build Anthropic requests with AnthropicRoute.Prepare / AnthropicHttp.BuildMessagesRequest: " + string.Join(", ", offenders));
    }
}

[CollectionDefinition(nameof(AnthropicRouteTests), DisableParallelization = true)]
public class AnthropicRouteTestsCollection;
