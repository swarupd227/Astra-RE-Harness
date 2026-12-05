using System.Diagnostics;
using System.Text.Json;
using Astra.Api.Llm.Prompts;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Microsoft.Extensions.Options;

namespace Astra.Api.Llm.CleanArchitecture;

/// <summary>What one restructure call is given: one part of the unit's class and what the rest of the package declares.</summary>
public sealed record LayeredRequest(
    string ClassName,
    CleanLayers.OwnPart Part,
    int PartCount,
    string FileContent,
    string OtherPartsOutline,
    string EarlierLayersOutline,
    string TestsExcerpt,
    string? RepairErrors = null,
    string? PreviousAnswer = null);

/// <summary>The files a restructure call returned (path, content), what it cost, and why it failed when it did.</summary>
public sealed record LayeredAnswer(IReadOnlyList<(string Path, string Content)> Files, decimal CostUsd, string? Error = null);

/// <summary>Writes one part of a unit's class as a facade plus layer files.</summary>
public interface ILayeredWriter
{
    string Name { get; }
    Task<LayeredAnswer> WriteAsync(AppDbContext db, LayeredRequest request, CancellationToken ct);
}

/// <summary>
/// Without a model (mock provider, e2e): the facade is the 1:1 file unchanged and the declarations part adds an empty
/// application port, so the stage runs end to end, compiles and passes the same tests. Deterministic.
/// </summary>
public sealed class MockLayeredWriter : ILayeredWriter
{
    public string Name => "mock";

    public Task<LayeredAnswer> WriteAsync(AppDbContext db, LayeredRequest r, CancellationToken ct)
    {
        var files = new List<(string, string)> { (r.Part.Path, r.FileContent) };
        if (r.Part.Number == 1)
            files.Add(($"src/Application/{r.ClassName}/I{r.ClassName}Service.cs",
                $"namespace Faithful.Vb6App.Application;\n\n/// <summary>The use cases of {r.ClassName} (mock restructure: no routine moved).</summary>\npublic partial interface I{r.ClassName}Service\n{{\n}}\n"));
        return Task.FromResult(new LayeredAnswer(files, 0m));
    }
}

/// <summary>
/// One forced tool call per part (Sonnet, temperature 0, system block cached) through the shared Anthropic send and
/// rate limiter, recorded as an <see cref="LlmCall"/> priced by <see cref="ModelPricing"/>.
/// </summary>
public sealed class AnthropicLayeredWriter : ILayeredWriter
{
    private const string ToolName = "emit_layered_files";
    private const int MaxTestsChars = 24_000;

    private readonly IHttpClientFactory _httpFactory;
    private readonly AnthropicOptions _anthropic;
    private readonly AnthropicRateLimiter _limiter;
    private readonly PromptLibrary _prompts;
    private readonly ILogger<AnthropicLayeredWriter> _log;

    public AnthropicLayeredWriter(IHttpClientFactory httpFactory, IOptions<AnthropicOptions> anthropic, AnthropicRateLimiter limiter,
        PromptLibrary prompts, ILogger<AnthropicLayeredWriter> log)
    {
        _httpFactory = httpFactory;
        _anthropic = anthropic.Value;
        _limiter = limiter;
        _prompts = prompts;
        _log = log;
    }

    public string Name => "anthropic";

    public async Task<LayeredAnswer> WriteAsync(AppDbContext db, LayeredRequest r, CancellationToken ct)
    {
        var prompt = _prompts.GetLatest("common", CleanLayers.TargetStack, "restructure")
                     ?? throw new InvalidOperationException("The restructure prompt (common/dotnet10-clean/restructure) is missing.");
        var rendered = _prompts.Render(prompt, new Dictionary<string, string?>
        {
            ["className"] = r.ClassName,
            ["path"] = r.Part.Path,
            ["partNumber"] = r.Part.Number.ToString(),
            ["partCount"] = r.PartCount.ToString(),
            ["file"] = r.FileContent,
            ["otherParts"] = r.OtherPartsOutline.Length == 0 ? "(none: this is the whole class)" : r.OtherPartsOutline,
            ["earlierLayers"] = r.EarlierLayersOutline.Length == 0 ? "(none yet: this part starts the layers)" : r.EarlierLayersOutline,
            ["tests"] = r.TestsExcerpt.Length <= MaxTestsChars ? r.TestsExcerpt : r.TestsExcerpt[..MaxTestsChars] + "\n… (truncated)",
        });
        var user = rendered.User;
        if (r.RepairErrors is { Length: > 0 })
            user += "\n\n## Your previous answer for this part did not compile\n\nErrors (file(line): code message):\n" + r.RepairErrors +
                    (r.PreviousAnswer is { Length: > 0 } ? "\n\nYour previous files:\n\n" + r.PreviousAnswer : "") +
                    "\n\nReturn the corrected files for this part (all of them, whole), keeping the same layering.";

        var body = new Dictionary<string, object?>
        {
            ["model"] = _anthropic.Model,
            ["max_tokens"] = FaithfulConversion.MaxOutputTokens,
            ["temperature"] = 0,
            ["system"] = new[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = rendered.System, ["cache_control"] = new { type = "ephemeral" } } },
            ["tools"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["name"] = ToolName,
                    ["description"] = "The part's facade file (same path, same public surface) and its new Domain / Application / Infrastructure files.",
                    ["input_schema"] = new Dictionary<string, object?>
                    {
                        ["type"] = "object",
                        ["required"] = new[] { "files" },
                        ["properties"] = new Dictionary<string, object?>
                        {
                            ["files"] = new Dictionary<string, object?>
                            {
                                ["type"] = "array",
                                ["items"] = new Dictionary<string, object?>
                                {
                                    ["type"] = "object",
                                    ["required"] = new[] { "path", "content" },
                                    ["properties"] = new Dictionary<string, object?>
                                    {
                                        ["path"] = new Dictionary<string, object?> { ["type"] = "string" },
                                        ["content"] = new Dictionary<string, object?> { ["type"] = "string" },
                                    },
                                },
                            },
                        },
                    },
                },
            },
            ["tool_choice"] = new Dictionary<string, object?> { ["type"] = "tool", ["name"] = ToolName },
            ["messages"] = new[] { new Dictionary<string, object?> { ["role"] = "user", ["content"] = user } },
        };

        var sw = Stopwatch.StartNew();
        string responseBody;
        try
        {
            var http = _httpFactory.CreateClient("anthropic-scaffold-generate");
            var response = await AnthropicHttp.SendWithRetryAsync(
                http, () => AnthropicHttp.BuildMessagesRequest(_anthropic, JsonSerializer.Serialize(body)),
                _limiter, cacheKey: $"restructure:{prompt.Version}", _log, ct, maxAttempts: 3);
            responseBody = response.Body;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Restructure call failed for {Class} part {Part}", r.ClassName, r.Part.Number);
            return new LayeredAnswer([], 0m, ex.Message);
        }
        sw.Stop();

        using var doc = JsonDocument.Parse(responseBody);
        var usage = AnthropicHttp.ReadUsage(doc.RootElement);
        var modelUsed = usage.Model ?? _anthropic.Model;
        var cost = ModelPricing.Estimate("anthropic", modelUsed, usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheCreationTokens);
        db.LlmCalls.Add(new LlmCall
        {
            Id = Guid.NewGuid(),
            Provider = "anthropic",
            Model = modelUsed,
            PromptTemplateId = prompt.PromptId,
            PromptTemplateVersion = prompt.Version,
            ProviderConfigVersion = "restructure",
            InputTokens = usage.InputTokens,
            OutputTokens = usage.OutputTokens,
            CacheReadTokens = usage.CacheReadTokens,
            CacheCreationTokens = usage.CacheCreationTokens,
            LatencyMs = sw.ElapsedMilliseconds,
            CostUsd = cost,
            Status = "success",
            CalledAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(CancellationToken.None);

        var stop = doc.RootElement.TryGetProperty("stop_reason", out var sr) ? sr.GetString() : null;
        if (stop == "max_tokens")
            return new LayeredAnswer([], cost, $"the answer ran out of output ({usage.OutputTokens:N0} tokens) before it was complete");
        return new LayeredAnswer(ParseFiles(AnthropicHttp.ReadToolInput(doc.RootElement) ?? "{}"), cost);
    }

    /// <summary>The tool input's files as (path, content); anything malformed is skipped.</summary>
    public static IReadOnlyList<(string Path, string Content)> ParseFiles(string toolInputJson)
    {
        var result = new List<(string, string)>();
        try
        {
            using var doc = JsonDocument.Parse(toolInputJson);
            if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return result;
            foreach (var f in files.EnumerateArray())
                if (f.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
                    && f.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                    result.Add((p.GetString()!, c.GetString()!));
        }
        catch (JsonException) { }
        return result;
    }
}
