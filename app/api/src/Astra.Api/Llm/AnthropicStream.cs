using System.Text;
using System.Text.Json;

namespace Astra.Api.Llm;

/// <summary>The outcome of one streamed forced-tool call: the tool input, usage, stop reason, or why it failed.</summary>
public sealed record StreamedToolCall(string? ToolJson, AnthropicUsage Usage, string? StopReason, string? Error);

/// <summary>
/// A streamed Messages call with one forced tool, for answers that take minutes (a whole rewritten file): the response
/// keeps flowing, so neither the HTTP client's timeout nor an idle outbound connection cuts it, unlike one long
/// non-streamed request. The tool input is assembled from the <c>input_json_delta</c> chunks. Goes through the shared
/// rate limiter; transport errors, 429, 5xx and stream error events are retried up to <c>maxAttempts</c> times.
/// Never throws for a provider failure: the reason comes back in <see cref="StreamedToolCall.Error"/>.
/// </summary>
public static class AnthropicStream
{
    /// <summary>The client long calls use: a whole package can take over 10 minutes on a slower route.</summary>
    public static HttpClient LongClient(IHttpClientFactory factory)
    {
        var http = factory.CreateClient("anthropic-scaffold-generate");
        http.Timeout = TimeSpan.FromMinutes(20);
        return http;
    }

    /// <summary><paramref name="body"/> is the request without <c>stream</c>; it is added here.</summary>
    public static async Task<StreamedToolCall> ToolCallAsync(HttpClient http, AnthropicOptions opts, AnthropicRateLimiter limiter,
        Dictionary<string, object?> body, string cacheKey, ILogger log, CancellationToken ct, int maxAttempts = 3)
    {
        body["stream"] = true;
        var json = JsonSerializer.Serialize(body);
        StreamedToolCall last = new(null, new AnthropicUsage(0, 0, 0, 0, null), null, "not attempted");
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var (result, retryable) = await OnceAsync(http, opts, limiter, json, cacheKey, ct);
            if (result.Error is null || !retryable) return result;
            last = result;
            log.LogWarning("Streamed tool call ({Key}) attempt {Attempt}/{Max} failed: {Error}", cacheKey, attempt, maxAttempts, result.Error);
            if (attempt < maxAttempts) await Task.Delay(TimeSpan.FromSeconds(5 * attempt * attempt), ct);
        }
        return last;
    }

    private static async Task<(StreamedToolCall Result, bool Retryable)> OnceAsync(HttpClient http, AnthropicOptions opts,
        AnthropicRateLimiter limiter, string json, string cacheKey, CancellationToken ct)
    {
        var none = new AnthropicUsage(0, 0, 0, 0, null);
        HttpResponseMessage resp;
        using var lease = await limiter.AcquireAsync(cacheKey, ct);
        try
        {
            resp = await http.SendAsync(AnthropicHttp.BuildMessagesRequest(opts, json), HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (new(null, none, null, $"Could not reach Anthropic: {ex.Message}"), true);
        }
        using (resp)
        {
            limiter.Observe(resp);
            if (!resp.IsSuccessStatusCode)
            {
                var upstream = await resp.Content.ReadAsStringAsync(ct);
                var status = (int)resp.StatusCode;
                return (new(null, none, null, $"Anthropic returned {status}: {(upstream.Length > 400 ? upstream[..400] + "…" : upstream)}"),
                    status == 429 || status >= 500);
            }

            var buffer = new StringBuilder(64 * 1024);
            int inT = 0, outT = 0, cacheRead = 0, cacheCreate = 0;
            string? model = null, stop = null;
            try
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string? eventType = null;
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    if (line.Length == 0) { eventType = null; continue; }
                    if (line.StartsWith("event:", StringComparison.Ordinal)) { eventType = line[6..].Trim(); continue; }
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    var data = line[5..].Trim();
                    if (data.Length == 0) continue;
                    JsonElement ev;
                    try { using var doc = JsonDocument.Parse(data); ev = doc.RootElement.Clone(); }
                    catch (JsonException) { continue; }
                    switch (ev.TryGetProperty("type", out var t) ? t.GetString() : eventType)
                    {
                        case "message_start" when ev.TryGetProperty("message", out var msg):
                            var u0 = AnthropicHttp.ReadUsage(msg);
                            (inT, cacheRead, cacheCreate, model) = (u0.InputTokens, u0.CacheReadTokens, u0.CacheCreationTokens, u0.Model);
                            break;
                        case "content_block_delta" when ev.TryGetProperty("delta", out var delta):
                            if (AnthropicLlmProvider.DeltaText(delta) is { Length: > 0 } chunk) buffer.Append(chunk);
                            break;
                        case "message_delta":
                            if (ev.TryGetProperty("delta", out var md) && md.TryGetProperty("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String)
                                stop = sr.GetString();
                            if (ev.TryGetProperty("usage", out var u1) && u1.TryGetProperty("output_tokens", out var o)) outT = o.GetInt32();
                            break;
                        case "error":
                            var message = ev.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var em) ? em.GetString() : null;
                            return (new(null, new(inT, outT, cacheRead, cacheCreate, model), stop, message ?? "Anthropic emitted an error event."), true);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                return (new(null, new(inT, outT, cacheRead, cacheCreate, model), stop, $"The answer stream broke: {ex.Message}"), true);
            }
            return (new(buffer.Length > 0 ? buffer.ToString() : null, new(inT, outT, cacheRead, cacheCreate, model), stop, null), false);
        }
    }
}
