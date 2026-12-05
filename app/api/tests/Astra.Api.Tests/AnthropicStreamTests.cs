using System.Net;
using System.Text;
using Astra.Api.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>Long forced-tool calls stream: the tool input is assembled from the deltas, failures come back as reasons.</summary>
public class AnthropicStreamTests
{
    private sealed class Canned(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;
        public string? LastBody;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return answer(++Calls);
        }
    }

    private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };

    private const string Good = """
        event: message_start
        data: {"type":"message_start","message":{"model":"claude-sonnet-4-6","usage":{"input_tokens":1200,"output_tokens":1,"cache_read_input_tokens":800,"cache_creation_input_tokens":0}}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"edits\":[{\"path\""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":":\"src/a.cs\"}]}"}}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":42}}

        event: message_stop
        data: {"type":"message_stop"}

        """;

    private static AnthropicRateLimiter Limiter() => new(Options.Create(new AnthropicRateLimiterOptions()), NullLogger<AnthropicRateLimiter>.Instance);
    private static AnthropicOptions Opts() => new() { ApiKey = "test-key", Model = "claude-sonnet-4-6" };

    [Fact]
    public async Task The_tool_input_is_assembled_from_the_stream_with_its_usage()
    {
        var handler = new Canned(_ => Sse(Good));
        var result = await AnthropicStream.ToolCallAsync(new HttpClient(handler), Opts(), Limiter(),
            new Dictionary<string, object?> { ["model"] = "m" }, "k", NullLogger.Instance, CancellationToken.None);
        Assert.Null(result.Error);
        Assert.Equal("{\"edits\":[{\"path\":\"src/a.cs\"}]}", result.ToolJson);
        Assert.Equal("tool_use", result.StopReason);
        Assert.Equal((1200, 42, 800, "claude-sonnet-4-6"), (result.Usage.InputTokens, result.Usage.OutputTokens, result.Usage.CacheReadTokens, result.Usage.Model));
        Assert.Contains("\"stream\":true", handler.LastBody);
    }

    [Fact]
    public async Task A_retryable_failure_is_retried_and_a_rejection_is_not()
    {
        var flaky = new Canned(n => n == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") } : Sse(Good));
        var ok = await AnthropicStream.ToolCallAsync(new HttpClient(flaky), Opts(), Limiter(), new Dictionary<string, object?>(), "k", NullLogger.Instance, CancellationToken.None);
        Assert.Null(ok.Error);
        Assert.Equal(2, flaky.Calls);

        var bad = new Canned(_ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"max_tokens too large\"}") });
        var no = await AnthropicStream.ToolCallAsync(new HttpClient(bad), Opts(), Limiter(), new Dictionary<string, object?>(), "k", NullLogger.Instance, CancellationToken.None);
        Assert.Equal(1, bad.Calls);
        Assert.StartsWith("Anthropic returned 400", no.Error);
        Assert.Null(no.ToolJson);
    }
}
