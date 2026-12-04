using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Astra.Api.Llm.Archetypes;
using Astra.Api.Llm.Prompts;
using Astra.Api.Llm.Schemas;
using Microsoft.Extensions.Options;

namespace Astra.Api.Llm;

/// <summary>
/// Phase 13.0 — real per-routine scaffold generation. Unlike
/// <see cref="MockScaffoldProvider"/> (which streams a matched archetype's
/// static files unchanged, ignoring which routine triggered it), this
/// provider sends the archetype's verified reference files PLUS the
/// specific routine's signed spec to Claude in one call, and asks for a
/// customized package — same file layout and class structure (so it still
/// compiles against the reference's pom.xml/tests), but reflecting the
/// real field names, literals, and specifics from the actual routine.
///
/// <see cref="ScaffoldRequest.SignedSpecJson"/> already carried the full
/// spec through the pipeline before this class existed — the interface
/// was built for this from the start (see the doc comment on
/// <see cref="IScaffoldProvider"/>); only the real implementation was
/// missing.
/// </summary>
public sealed class AnthropicScaffoldProvider : IScaffoldProvider
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly ArchetypeRegistry _archetypes;
    private readonly PromptLibrary _prompts;
    private readonly SpecSchemaProvider _schemas;
    private readonly AnthropicOptions _opts;
    private readonly HttpClient _http;
    private readonly AnthropicRateLimiter _limiter;
    private readonly ILogger<AnthropicScaffoldProvider> _logger;

    public AnthropicScaffoldProvider(
        ArchetypeRegistry archetypes,
        PromptLibrary prompts,
        SpecSchemaProvider schemas,
        IOptions<AnthropicOptions> opts,
        IHttpClientFactory httpFactory,
        AnthropicRateLimiter limiter,
        ILogger<AnthropicScaffoldProvider> logger)
    {
        _archetypes = archetypes;
        _prompts = prompts;
        _schemas = schemas;
        _opts = opts.Value;
        _http = httpFactory.CreateClient("anthropic-scaffold-generate");
        // A whole package can take longer than 10 minutes to stream on a slower route (24k+ tokens through Foundry). The
        // caller's token still cancels at once; the routes send keep-alives meanwhile (SseKeepAlive).
        _http.Timeout = TimeSpan.FromMinutes(20);
        _limiter = limiter;
        _logger = logger;
    }

    /// <summary>The prompt folder a target stack shares with its siblings:
    /// every <c>dotnet10-*</c> variant reads <c>common/dotnet10</c>; other
    /// stacks are their own family.</summary>
    public static string ScaffoldPromptFamily(string targetStack)
    {
        if (targetStack.StartsWith("dotnet10", StringComparison.OrdinalIgnoreCase)) return "dotnet10";
        if (targetStack.StartsWith("dotnet8", StringComparison.OrdinalIgnoreCase)) return "dotnet8";
        return targetStack;
    }

    /// <summary>
    /// The (system, user) pair of a canonical (archetype) generation. Everything per unit — the reference files, the
    /// signed spec, a repair's findings, workbook data, the call tree, the language mapping and W4's project background
    /// (module page, glossary) — goes into the user turn; the system block is the prompt's system text plus the
    /// target's coding standards, the same for every unit of a stack, so its cache holds.
    /// </summary>
    public static (string System, string User) BuildArchetypePrompt(
        PromptLibrary prompts, PromptLibrary.LoadedPrompt loaded, ScaffoldRequest request, ArchetypeRegistry.LoadedArchetype archetype)
    {
        var family = ScaffoldPromptFamily(request.TargetPlatform);
        var referenceFilesJson = JsonSerializer.Serialize(
            archetype.Files.Select(f => new { path = f.Path, language = f.Language, content = f.Content }),
            JsonOpts);

        var rendered = prompts.Render(loaded, new Dictionary<string, string?>
        {
            ["subroutineName"] = request.SubroutineName,
            ["sourcePath"] = request.SourcePath,
            ["archetypeId"] = archetype.Manifest.Id,
            ["archetypeDescription"] = archetype.Manifest.Description,
            ["referenceFilesJson"] = referenceFilesJson,
            ["signedSpecJson"] = request.SignedSpecJson,
        });

        // A regeneration after a failed gate carries the gate's findings; the
        // system block (and its cache) stay exactly as they are.
        var userPrompt = string.IsNullOrWhiteSpace(request.RepairHint)
            ? rendered.User
            : rendered.User + "\n\n## Previous attempt — fix these before anything else\n\n" + request.RepairHint.Trim() +
              "\n\nReturn the complete corrected package in the same JSON shape; every file, not only the changed ones.";
        // Real values from the workbook's lookup sheets: described here, supplied as files by the pipeline.
        if (!string.IsNullOrWhiteSpace(request.DataTablesNote))
            userPrompt += "\n\n## Data from the workbook\n\n" + request.DataTablesNote.Trim();
        if (!string.IsNullOrWhiteSpace(request.WorkbookInputsNote))
            userPrompt += "\n\n## The workbook's inputs as the user left them\n\n" + request.WorkbookInputsNote.Trim();
        if (!string.IsNullOrWhiteSpace(request.CallTreeSourceNote))
            userPrompt += "\n\n## Source of this routine and the routines it calls\n\n" + request.CallTreeSourceNote.Trim();
        // How the source language's constructs map onto this target (Prompts/<source>/scaffold-mapping.<family>.md):
        // data beside the shared scaffold prompt, so each language adds its mapping without a prompt of its own.
        if (ScaffoldMappingNote(prompts, request.SourceSchema, family) is { } mapping)
            userPrompt += $"\n\n## How {request.SourceSchema} maps onto {family}\n\n" + mapping.Trim();
        userPrompt = WithProjectContext(userPrompt, request.ProjectContext);

        return (CodingStandards.AppendTo(rendered.System, CodingStandards.SectionFor(request.TargetPlatform, prompts)), userPrompt);
    }

    /// <summary>W4: the project background appended to a user turn (nothing when there is none).</summary>
    public static string WithProjectContext(string userPrompt, string? projectContext) =>
        string.IsNullOrWhiteSpace(projectContext) ? userPrompt : userPrompt + "\n\n" + projectContext.Trim();

    public ProviderInfo Info => new(
        Name: "anthropic",
        Model: _opts.Model,
        ConfigVersion: _opts.ConfigVersion);

    public async IAsyncEnumerable<ExtractionEvent> GenerateAsync(
        ScaffoldRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Phase 16.0 — schemas flagged inPlaceModernization (same source
        // and target language, e.g. Java 11→21) transform the routine's
        // own file instead of substituting an unrelated archetype. Every
        // other schema keeps the existing archetype-based path untouched.
        if (UsesInPlace(_schemas.GetById(request.SourceSchema),
                _archetypes.PickFor(request.TargetPlatform, request.SubroutineName, request.SourceSchema, request.ArchetypeId)))
        {
            await foreach (var evt in GenerateInPlaceAsync(request, ct))
                yield return evt;
            yield break;
        }

        // WS3 Mode A — faithful 1:1: the whole unit becomes one file; the
        // archetype is only the build shell and the shape exemplar.
        if (FaithfulConversion.IsFaithful(request.TargetPlatform))
        {
            await foreach (var evt in GenerateFaithfulAsync(request, ct))
                yield return evt;
            yield break;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();

        yield return Stage("priming", 1, "Loading matched archetype");

        var archetype = _archetypes.PickFor(request.TargetPlatform, request.SubroutineName, request.SourceSchema, request.ArchetypeId)
            ?? throw new InvalidOperationException(
                $"No archetype compatible with source schema '{request.SourceSchema}' is registered for target stack '{request.TargetPlatform}'. " +
                $"Check Llm/Archetypes/{request.TargetPlatform}/.");

        yield return new("provider_info", new
        {
            name = Info.Name,
            model = Info.Model,
            configVersion = Info.ConfigVersion,
            promptTemplateId = "scaffold-generate",
            targetPlatform = request.TargetPlatform,
            archetypeId = archetype.Manifest.Id,
        });

        yield return Stage("streaming", 2,
            $"Customizing {request.TargetPlatform} package from {archetype.Manifest.Id} for {request.SubroutineName}");

        // The scaffold prompt is per target FAMILY: every dotnet10-* variant
        // (webapi, minimalapi, blazor, winforms…) shares common/dotnet10, and
        // dotnet8 remains the fallback for a family without its own prompt.
        // Before this, any dotnet10 target threw here and VB6/C# code could
        // never be generated with the real provider.
        var family = ScaffoldPromptFamily(request.TargetPlatform);
        var loaded = _prompts.GetLatest("common", request.TargetPlatform, "scaffold-generate")
            ?? _prompts.GetLatest("common", family, "scaffold-generate")
            ?? (family.StartsWith("dotnet", StringComparison.OrdinalIgnoreCase) ? _prompts.GetLatest("common", "dotnet8", "scaffold-generate") : null)
            ?? throw new InvalidOperationException(
                $"No scaffold-generate prompt registered (common/{request.TargetPlatform}/scaffold-generate, nor common/{family}).");

        var (systemPrompt, userPrompt) = BuildArchetypePrompt(_prompts, loaded, request, archetype);

        string? rawJson = null;
        int inputTokens = 0, outputTokens = 0;
        string? transportError = null;
        try
        {
            (rawJson, inputTokens, outputTokens) = await CallAnthropicAsync(systemPrompt, userPrompt, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scaffold generation failed for spec {Spec}", request.SpecId);
            transportError = ex.Message;
        }

        if (transportError is not null || rawJson is null)
        {
            yield return new("error", new
            {
                code = "provider.scaffold_generation_failed",
                message = transportError ?? "No response",
                retryable = true,
            });
            yield break;
        }

        yield return Stage("validating", 3, "Parsing generated package");

        var generatedFiles = ParseFiles(rawJson, archetype, ExtractValidClaimIds(request.SignedSpecJson));
        if (generatedFiles.Count == 0)
        {
            // Output that ran into the limit is unfinished JSON: say that, not just "not parseable".
            var cutOff = outputTokens >= ArchetypeMaxTokens - 16;
            // What the model was writing when it stopped: an endless file or a repeating block shows here.
            _logger.LogWarning("Scaffold package for spec {Spec} not parseable ({Out} output tokens, cut off: {CutOff}); last part: {Tail}",
                request.SpecId, outputTokens, cutOff, rawJson.Length > 1500 ? rawJson[^1500..] : rawJson);
            yield return new("error", new
            {
                code = cutOff ? "provider.output_truncated" : "provider.no_files_generated",
                message = cutOff
                    ? $"The model ran out of output ({ArchetypeMaxTokens:N0} tokens) before finishing the package. Try again, or raise Llm:Anthropic:MaxOutputTokens."
                    : "The model's response did not contain a parseable files array.",
                retryable = true,
            });
            yield break;
        }

        yield return Stage("committing", 4, "Persisting package + commit metadata");

        var totalChars = 0;
        foreach (var file in generatedFiles)
        {
            ct.ThrowIfCancellationRequested();
            yield return new("file_started", new
            {
                path = file.Path,
                language = file.Language,
                derivedFrom = file.DerivedFromClaimIds,
            });

            await foreach (var chunk in StreamFileChunks(file.Content, ct))
            {
                yield return new("file_chunk", new { path = file.Path, content = chunk });
            }

            yield return new("file_done", new
            {
                path = file.Path,
                lineCount = file.LineCount,
                todoCount = file.TodoCount,
                derivedFrom = file.DerivedFromClaimIds,
            });
            totalChars += file.Content.Length;
        }

        var fileObjects = generatedFiles.Select(f => (object?)new Dictionary<string, object?>
        {
            ["path"] = f.Path,
            ["language"] = f.Language,
            ["content"] = f.Content,
            ["lineCount"] = f.LineCount,
            ["todoCount"] = f.TodoCount,
            ["derivedFromClaimIds"] = f.DerivedFromClaimIds,
        }).ToList();

        sw.Stop();
        yield return new("__final__", new Dictionary<string, object?>
        {
            ["files"] = fileObjects,
            ["inputTokens"] = inputTokens,
            ["outputTokens"] = outputTokens,
            ["latencyMs"] = sw.ElapsedMilliseconds,
            ["archetypeId"] = archetype.Manifest.Id,
            ["promptTemplateId"] = loaded.PromptId,
            ["promptTemplateVersion"] = loaded.Version,
        });

        _logger.LogInformation(
            "Real scaffold generation for spec {Spec}: {Files} files, archetype {Archetype}, {In}/{Out} tokens",
            request.SpecId, generatedFiles.Count, archetype.Manifest.Id, inputTokens, outputTokens);
    }

    /// <summary>
    /// Phase 16.0 — in-place modernization. No archetype: the reference
    /// IS the routine's own file. Sends the original source text plus
    /// the signed spec's upgrade-action claims (jakarta renames, removed/
    /// deprecated API usages, Spring Boot upgrades, library bumps,
    /// modernization opportunities) and asks for a transformed version
    /// of the SAME file, changing only what a claim actually calls for.
    /// </summary>
    private async IAsyncEnumerable<ExtractionEvent> GenerateInPlaceAsync(
        ScaffoldRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        yield return Stage("priming", 1, "Loading original source file");

        if (string.IsNullOrWhiteSpace(request.OriginalSourceText))
        {
            yield return new("error", new
            {
                code = "provider.no_source_text",
                message = $"In-place modernization requires the original file's text, but none was available for '{request.SourcePath}'.",
                retryable = false,
            });
            yield break;
        }

        yield return new("provider_info", new
        {
            name = Info.Name,
            model = Info.Model,
            configVersion = Info.ConfigVersion,
            promptTemplateId = "inplace-transform",
            targetPlatform = request.TargetPlatform,
            mode = "in-place",
        });

        yield return Stage("streaming", 2,
            $"Modernizing {request.SourcePath} in place for {request.SubroutineName}");

        var loaded = _prompts.GetLatest(request.SourceSchema, request.TargetPlatform, "inplace-transform")
            ?? _prompts.GetLatest(request.SourceSchema, ScaffoldPromptFamily(request.TargetPlatform), "inplace-transform")
            ?? throw new InvalidOperationException(
                $"No inplace-transform prompt registered ({request.SourceSchema}/{request.TargetPlatform}/inplace-transform).");

        var rendered = _prompts.Render(loaded, new Dictionary<string, string?>
        {
            ["subroutineName"] = request.SubroutineName,
            ["sourcePath"] = request.SourcePath,
            ["originalSourceText"] = request.OriginalSourceText,
            ["signedSpecJson"] = request.SignedSpecJson,
        });

        string? rawJson = null;
        int inputTokens = 0, outputTokens = 0;
        string? transportError = null;
        try
        {
            (rawJson, inputTokens, outputTokens) = await CallAnthropicAsync(CodingStandards.AppendTo(rendered.System, CodingStandards.SectionFor(request.TargetPlatform, _prompts)), WithProjectContext(rendered.User, request.ProjectContext), ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "In-place scaffold generation failed for spec {Spec}", request.SpecId);
            transportError = ex.Message;
        }

        if (transportError is not null || rawJson is null)
        {
            yield return new("error", new
            {
                code = "provider.scaffold_generation_failed",
                message = transportError ?? "No response",
                retryable = true,
            });
            yield break;
        }

        yield return Stage("validating", 3, "Parsing modernized file");

        var generatedFiles = ParseInPlaceFiles(rawJson, ExtractValidClaimIds(request.SignedSpecJson));
        if (generatedFiles.Count == 0)
        {
            yield return new("error", new
            {
                code = "provider.no_files_generated",
                message = "The model's response did not contain a parseable files array.",
                retryable = true,
            });
            yield break;
        }

        yield return Stage("committing", 4, "Persisting modernized file + commit metadata");

        foreach (var file in generatedFiles)
        {
            ct.ThrowIfCancellationRequested();
            yield return new("file_started", new
            {
                path = file.Path,
                language = file.Language,
                derivedFrom = file.DerivedFromClaimIds,
            });

            await foreach (var chunk in StreamFileChunks(file.Content, ct))
            {
                yield return new("file_chunk", new { path = file.Path, content = chunk });
            }

            yield return new("file_done", new
            {
                path = file.Path,
                lineCount = file.LineCount,
                todoCount = file.TodoCount,
                derivedFrom = file.DerivedFromClaimIds,
            });
        }

        var fileObjects = generatedFiles.Select(f => (object?)new Dictionary<string, object?>
        {
            ["path"] = f.Path,
            ["language"] = f.Language,
            ["content"] = f.Content,
            ["lineCount"] = f.LineCount,
            ["todoCount"] = f.TodoCount,
            ["derivedFromClaimIds"] = f.DerivedFromClaimIds,
        }).ToList();

        sw.Stop();
        yield return new("__final__", new Dictionary<string, object?>
        {
            ["files"] = fileObjects,
            ["inputTokens"] = inputTokens,
            ["outputTokens"] = outputTokens,
            ["latencyMs"] = sw.ElapsedMilliseconds,
            ["archetypeId"] = $"in-place:{request.SourceSchema}",
            ["promptTemplateId"] = loaded.PromptId,
            ["promptTemplateVersion"] = loaded.Version,
        });

        _logger.LogInformation(
            "In-place scaffold generation for spec {Spec}: {Files} files, schema {Schema}, {In}/{Out} tokens",
            request.SpecId, generatedFiles.Count, request.SourceSchema, inputTokens, outputTokens);
    }

    /// <summary>
    /// Parse the in-place model's files array. Unlike <see cref="ParseFiles"/>
    /// there's no archetype to fall back on for claim provenance, so each
    /// file object carries its own <c>derivedFromClaimIds</c> directly —
    /// filtered against <paramref name="validClaimIds"/> for the same
    /// reason <see cref="ParseFiles"/> filters: the model doesn't always
    /// stick to the given spec's actual ids.
    /// </summary>
    private static List<GeneratedFile> ParseInPlaceFiles(string rawJson, HashSet<string> validClaimIds)
    {
        var result = new List<GeneratedFile>();

        var json = ExtractFirstJsonObject(rawJson);
        if (json is null) return result;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("files", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var path = ReadString(item, "path", "");
                if (string.IsNullOrWhiteSpace(path)) continue;
                var language = ReadString(item, "language", "java");
                var content = ReadString(item, "content", "");
                var claims = item.TryGetProperty("derivedFromClaimIds", out var c) && c.ValueKind == JsonValueKind.Array
                    ? c.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0 && validClaimIds.Contains(s)).ToArray()
                    : Array.Empty<string>();
                result.Add(new GeneratedFile(path, language, content, claims));
            }
        }
        catch
        {
            // Leave whatever parsed successfully before the failure.
        }
        return result;
    }

    /// <summary>A package for a large routine (20 inputs, 19 rules) needs about 16k output tokens, and one with an outside
    /// request and its error paths ran past 24k; one that is cut off is unfinished JSON. This path gets headroom (the
    /// call streams, so a long answer is not a stalled one), whatever the global default is.</summary>
    private int ArchetypeMaxTokens => Math.Max(_opts.MaxOutputTokens, 48000);

    /// <summary>How long a streamed answer may go without a single new line before the call counts as stalled.</summary>
    internal static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(2);
    internal const int StallRetries = 2;

    private sealed class StalledException(string message) : Exception(message);

    /// <summary>
    /// The archetype package call, streamed: the text arrives as it is written, so a call the provider holds without
    /// answering (seen on the Foundry route: no first byte for 20 minutes while other calls answered in a second) is told
    /// apart from a long answer. No new line for <see cref="StallAfter"/> cancels that attempt; it is sent again up to
    /// <see cref="StallRetries"/> times before the failure is reported with the reason.
    /// </summary>
    private async Task<(string RawJson, int InputTokens, int OutputTokens)> CallAnthropicAsync(
        string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var requestJson = JsonSerializer.Serialize(ArchetypeRequest(systemPrompt, userPrompt));
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await StreamArchetypeAnswerAsync(requestJson, ct);
            }
            catch (StalledException ex)
            {
                if (attempt >= StallRetries)
                    throw new InvalidOperationException($"The model service stopped answering ({ex.Message}); tried {attempt + 1} times.");
                _logger.LogWarning("Scaffold model call stalled ({Reason}); sending it again ({Attempt}/{Max})", ex.Message, attempt + 1, StallRetries);
            }
        }
    }

    private async Task<(string RawJson, int InputTokens, int OutputTokens)> StreamArchetypeAnswerAsync(string requestJson, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallAfter);
        using var req = AnthropicRoute.Prepare(_opts, requestJson, acceptJson: false);
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StalledException($"no answer within {StallAfter.TotalMinutes:0} minutes");
        }
        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var upstream = await resp.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException($"Anthropic returned {(int)resp.StatusCode}: {Truncate(upstream, 400)}");
            }
            var text = new StringBuilder(64 * 1024);
            int inT = 0, outT = 0;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? eventType = null;
            while (true)
            {
                stall.CancelAfter(StallAfter);                         // every line restarts the clock
                string? line;
                try { line = await reader.ReadLineAsync(stall.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new StalledException($"no new text for {StallAfter.TotalMinutes:0} minutes after {text.Length:N0} characters");
                }
                if (line is null) break;
                if (line.Length == 0) { eventType = null; continue; }
                if (line.StartsWith("event:", StringComparison.Ordinal)) { eventType = line[6..].Trim(); continue; }
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var json = line[5..].Trim();
                if (json.Length == 0) continue;
                JsonElement ev;
                try { using var doc = JsonDocument.Parse(json); ev = doc.RootElement.Clone(); }
                catch (JsonException) { continue; }
                switch (ev.TryGetProperty("type", out var tEl) ? tEl.GetString() : eventType)
                {
                    case "message_start":
                        if (ev.TryGetProperty("message", out var msg) && msg.TryGetProperty("usage", out var u0)
                            && u0.TryGetProperty("input_tokens", out var i0))
                            inT = i0.GetInt32();
                        break;
                    case "content_block_delta":
                        if (ev.TryGetProperty("delta", out var delta) && AnthropicLlmProvider.DeltaText(delta) is { Length: > 0 } chunk)
                            text.Append(chunk);
                        break;
                    case "message_delta":
                        if (ev.TryGetProperty("usage", out var u1) && u1.TryGetProperty("output_tokens", out var o1))
                            outT = o1.GetInt32();
                        break;
                    case "error":
                        throw new InvalidOperationException(ev.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var em)
                            ? $"Anthropic stream error: {em.GetString()}" : "Anthropic emitted an error event.");
                }
            }
            return (text.ToString(), inT, outT);
        }
    }

    /// <summary>The archetype package arrives through a forced tool, so the answer is the package and nothing else. As free
    /// text a model could spend its whole output reasoning about escaping before writing a single file (seen: 48k tokens
    /// of prose, no JSON). Same <c>files</c> shape the parser always read.</summary>
    internal static Dictionary<string, object?> EmitArchetypePackageTool() => new()
    {
        ["name"] = "emit_package",
        ["description"] = "Return the generated package: one entry per file, each with its full, customised content.",
        ["input_schema"] = FaithfulConversion.EmitPackageTool()["input_schema"],
    };

    private Dictionary<string, object?> ArchetypeRequest(string systemPrompt, string userPrompt)
    {
        var tool = EmitArchetypePackageTool();
        return new Dictionary<string, object?>
        {
            ["model"] = _opts.Model,
            ["max_tokens"] = ArchetypeMaxTokens,
            ["stream"] = true,
            ["tools"] = new[] { tool },
            ["tool_choice"] = new Dictionary<string, object?> { ["type"] = "tool", ["name"] = tool["name"] },
            ["system"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "text",
                    ["text"] = systemPrompt,
                    ["cache_control"] = new { type = "ephemeral" },
                },
            },
            ["messages"] = new[]
            {
                new Dictionary<string, object?> { ["role"] = "user", ["content"] = userPrompt },
            },
        };
    }

    /// <summary>
    /// WS3 Mode A — faithful 1:1 conversion of the routine's whole unit.
    /// The prompt gets the unit source, the routine inventory, the signed
    /// specs, the RTL table and the shape exemplar; the model answers
    /// through the forced <c>emit_package</c> tool with the unit file and
    /// any stubs, and the archetype's build shell is merged in so the
    /// compile and test-pack gates run exactly as for any other package.
    /// </summary>
    private async IAsyncEnumerable<ExtractionEvent> GenerateFaithfulAsync(
        ScaffoldRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var unit = request.Unit;

        yield return Stage("priming", 1, unit is null
            ? "Reading the unit"
            : $"Reading unit {unit.UnitName}: {unit.Routines.Count} routines, {unit.SignedCount} with a signed spec");

        if (unit is null || string.IsNullOrWhiteSpace(request.OriginalSourceText))
        {
            yield return new("error", new
            {
                code = "provider.no_source_text",
                message = $"A faithful conversion needs the unit's source text, but none was available for '{request.SourcePath}'.",
                retryable = false,
            });
            yield break;
        }

        // VB6 names a class by its VB_Name and shares one namespace across the project.
        unit = FaithfulConversion.ForLanguage(unit, request.SourceSchema, request.OriginalSourceText);
        var unitLines = request.OriginalSourceText.Count(c => c == '\n') + 1;
        var parts = FaithfulConversion.PlanParts(unit, request.OriginalSourceText);
        if (parts.Count > 1 && !FaithfulConversion.SupportsParts(request.SourceSchema))
        {
            yield return new("error", new
            {
                code = "provider.unit_too_large",
                message = $"{unit.UnitName} has {unitLines:N0} lines; a faithful conversion is capped at " +
                          $"{FaithfulConversion.MaxUnitLines:N0} lines per unit because the whole file must come back in one answer. " +
                          "Pick a routine in a smaller unit, or split the unit first.",
                retryable = false,
            });
            yield break;
        }

        var archetype = _archetypes.PickFor(request.TargetPlatform, request.SubroutineName, request.SourceSchema, request.ArchetypeId)
            ?? throw new InvalidOperationException(
                $"No archetype compatible with source schema '{request.SourceSchema}' is registered for target stack '{request.TargetPlatform}'. " +
                $"Check Llm/Archetypes/{request.TargetPlatform}/.");

        yield return new("provider_info", new
        {
            name = Info.Name,
            model = Info.Model,
            configVersion = Info.ConfigVersion,
            promptTemplateId = FaithfulConversion.PromptKind,
            targetPlatform = request.TargetPlatform,
            archetypeId = archetype.Manifest.Id,
            mode = FaithfulConversion.Mode,
        });

        var loaded = _prompts.GetLatest(request.SourceSchema, request.TargetPlatform, FaithfulConversion.PromptKind)
            ?? _prompts.GetLatest("common", request.TargetPlatform, FaithfulConversion.PromptKind)
            ?? throw new InvalidOperationException(
                $"No {FaithfulConversion.PromptKind} prompt registered ({request.SourceSchema}/{request.TargetPlatform}/{FaithfulConversion.PromptKind}).");

        var exemplar = FaithfulConversion.ExemplarSourceOf(archetype.Files.Select(f => (f.Path, f.Language, f.Content)));
        var provenance = archetype.Files.FirstOrDefault(f => f.Path.EndsWith("Provenance.cs", StringComparison.OrdinalIgnoreCase))?.Content ?? "";
        var mappingAsset = FaithfulConversion.MappingAssetFileName(request.SourceSchema);
        var mappingTable = mappingAsset is null ? null : _prompts.TryReadAsset(request.SourceSchema, mappingAsset);
        var system = CodingStandards.AppendTo(
            _prompts.Render(loaded, FaithfulConversion.PromptVariablesFor(request, unit, exemplar, provenance, mappingTable)).System,
            CodingStandards.SectionFor(request.TargetPlatform, _prompts));

        // The whole unit (or each part of one too large for a single answer) comes back in one streamed answer: the
        // run narrates progress while the model writes, and the output budget is raised above the routine-scale default.
        var maxOutput = Math.Max(_opts.MaxOutputTokens, FaithfulConversion.MaxOutputTokens);
        var cacheKey = $"scaffold:faithful:{request.SourceSchema}:{loaded.Version}";
        var claimIds = unit.ClaimIds();
        var written = new List<IReadOnlyList<FaithfulConversion.PackageFile>>();
        int inputTokens = 0, outputTokens = 0;

        foreach (var part in parts)
        {
            yield return Stage("streaming", 2, parts.Count == 1
                ? $"Converting {unit.UnitName} 1:1 to C# ({unit.Routines.Count} routines, {unitLines:N0} lines)"
                : $"Converting {unit.UnitName} 1:1 to C#, part {part.Number} of {parts.Count} " +
                  (part.Number == 1 ? "(declarations)" : $"({part.RoutineNames.Count} routines: {string.Join(", ", part.RoutineNames.Take(4))}{(part.RoutineNames.Count > 4 ? ", …" : "")})"));

            // A repair round only asks the model again for the parts whose files the gates complained about.
            FaithfulConversion.RoutineRepair? missingRepair = null;
            if (FaithfulConversion.KeepUntouchedPart(request.RepairHint, request.PreviousPackageFilesJson, part, unit.ClassName) is { } untouched)
            {
                // A part with no errors is kept — unless it lacks routines the plan gives it (another part's stray copy was
                // compiled instead, so the errors showed up there): then only those routines are written and spliced in.
                var lacking = FaithfulConversion.SupportsParts(request.SourceSchema) && part.RoutineNames.Count > 0
                    ? FaithfulParts.MissingRoutines(untouched, unit.ClassName, part.RoutineNames) : [];
                var mainFile = untouched.FirstOrDefault(f => string.Equals(f.Path, part.MainFile, StringComparison.OrdinalIgnoreCase));
                if (lacking.Count == 0 || mainFile is null)
                {
                    yield return Stage("streaming", 2, $"Part {part.Number} of {parts.Count} had no errors; keeping its {untouched.Count} file(s)");
                    written.Add(untouched);
                    continue;
                }
                missingRepair = new FaithfulConversion.RoutineRepair(lacking, "", mainFile);
            }

            var rendered =_prompts.Render(loaded, FaithfulConversion.PromptVariablesFor(request, unit, exemplar, provenance, mappingTable, part));
            var userPrompt = WithProjectContext(rendered.User, request.ProjectContext);
            if (part.Number > 1)
                userPrompt += FaithfulConversion.EarlierPartsSection(FaithfulParts.Dedupe(FaithfulConversion.MergeParts(written), unit.ClassName), parts[0].MainFile);
            // When every error of this part sits in a few routines, only those are rewritten and spliced back in, so a
            // large part that compiled is not regenerated (and re-broken) to fix one routine.
            var routineRepair = missingRepair ?? (FaithfulConversion.SupportsParts(request.SourceSchema)
                ? FaithfulConversion.RoutinesToRepair(request.RepairHint, request.PreviousPackageFilesJson, part, unit.ClassName)
                : null);
            if (routineRepair is { Names.Count: 0 } stubOnly)
            {
                // Every error of this part is in its stub files: only those are rewritten; the part's code (shown for
                // context, since the stubs exist to serve it) is kept byte for byte.
                yield return Stage("streaming", 2, $"Part {part.Number} of {parts.Count}: repairing only {string.Join(", ", stubOnly.Stubs!.Select(s => s.Path))}");
                userPrompt += "\n\n## Previous attempt — fix these before anything else\n\n" + request.RepairHint!.Trim() +
                              "\n\n## Repair only these stub files\n\nEvery error of this part is in its stub files; " + part.MainFile +
                              " compiled and is kept exactly as it is. For context, it is:\n\n```csharp\n" + stubOnly.Previous.Content.TrimEnd() + "\n```\n" +
                              string.Concat(stubOnly.Stubs!.Select(s => $"\nThe stub file `{s.Path}` (return it whole, corrected):\n\n```csharp\n{s.Content.TrimEnd()}\n```\n")) +
                              "\nReturn ONLY the corrected stub files (and any NEW stub file they need). Do not return " + part.MainFile + ".";
            }
            else if (routineRepair is not null)
            {
                var names = string.Join(", ", routineRepair.Names.Select(n => $"`{n}`"));
                yield return Stage("streaming", 2, routineRepair.CurrentCode.Length == 0
                    ? $"Part {part.Number} of {parts.Count}: writing only {string.Join(", ", routineRepair.Names)} (missing from its file)"
                    : $"Part {part.Number} of {parts.Count}: repairing only {string.Join(", ", routineRepair.Names)}");
                userPrompt += "\n\n## Previous attempt — fix these before anything else\n\n" + request.RepairHint!.Trim() +
                              (routineRepair.CurrentCode.Length == 0
                                  ? "\n\n## Write only these routines\n\n" + part.MainFile + " compiled, but it does not declare " + names +
                                    ", which this part owns (a copy written elsewhere was compiled instead). Convert them from the " +
                                    "original source above, line for line, with the source's parameter types and array ranks.\n"
                                  : "\n\n## Repair only these routines\n\nEvery error of this part is inside " + names + ". The rest of " +
                                    part.MainFile + " compiled and is kept exactly as it is. Here is their current C#:\n\n```csharp\n" +
                                    routineRepair.CurrentCode + "\n```\n") +
                              string.Concat((routineRepair.Stubs ?? []).Select(s => $"\nThe stub file `{s.Path}` also has errors; return it whole, corrected:\n\n```csharp\n{s.Content.TrimEnd()}\n```\n")) +
                              "\nReturn " + part.MainFile + " declaring the same partial class with ONLY these routines, corrected " +
                              "(overloads are allowed; keep every [SourceRoutine] and [SpecClaim]), plus any NEW stub files they need. " +
                              "Do not return any other routine. If a fix changes how a routine is called, its callers are repaired in the next round.";
            }
            else if (!string.IsNullOrWhiteSpace(request.RepairHint))
                userPrompt += "\n\n## Previous attempt — fix these before anything else\n\n" + request.RepairHint.Trim() +
                              FaithfulConversion.PreviousPackageSection(request.PreviousPackageFilesJson) +
                              (parts.Count == 1
                                  ? "\n\nReturn the complete corrected package through the tool; every file, not only the changed ones."
                                  : $"\n\nReturn the corrected files of THIS part ({part.MainFile} and its stub files) through the tool.");
            var body = JsonSerializer.Serialize(BuildToolRequest(system, userPrompt, FaithfulConversion.EmitPackageTool(), maxOutput));

            // Tokens are forwarded to the page while the call runs; the call itself runs off this iterator.
            var tokens = System.Threading.Channels.Channel.CreateUnbounded<string>();
            var call = Task.Run(async () =>
            {
                try { return await StreamToolCallAsync(body, cacheKey, chunk => tokens.Writer.TryWrite(chunk), request, unit, ct); }
                finally { tokens.Writer.TryComplete(); }
            }, ct);
            await foreach (var chunk in tokens.Reader.ReadAllAsync(ct))
                yield return new("token", new { path = part.MainFile, text = chunk });
            var result = await call;

            if (result.Error is { } err)
            {
                yield return new("error", new { code = err.Code, message = parts.Count == 1 ? err.Message : $"Part {part.Number} of {parts.Count}: {err.Message}", retryable = err.Retryable });
                yield break;
            }
            inputTokens += result.InputTokens;
            outputTokens += result.OutputTokens;
            if (string.Equals(result.StopReason, "max_tokens", StringComparison.OrdinalIgnoreCase))
            {
                yield return new("error", new
                {
                    code = "provider.output_truncated",
                    message = $"The model ran out of output ({maxOutput:N0} tokens, {result.OutputTokens:N0} written) before finishing {unit.UnitName}" +
                              (parts.Count == 1 ? $" ({unit.Routines.Count} routines, {unitLines:N0} lines)." : $", part {part.Number} of {parts.Count}.") +
                              " Convert a smaller unit, or raise Llm:Anthropic:MaxOutputTokens.",
                    retryable = false,
                });
                yield break;
            }
            var partFiles = FaithfulConversion.ParseToolFiles(result.ToolJson, claimIds);
            if (routineRepair is not null)
            {
                // Splice the rewritten routines into the part as it was; the answer's stub files replace or add to its own.
                var before = FaithfulConversion.PreviousPartFiles(request.PreviousPackageFilesJson, part, unit.ClassName);
                var answerMain = partFiles.FirstOrDefault(f => string.Equals(f.Path, part.MainFile, StringComparison.OrdinalIgnoreCase));
                var spliced = answerMain is null ? null
                    : FaithfulParts.SpliceRoutines(routineRepair.Previous.Content, answerMain.Content, unit.ClassName, routineRepair.Names);
                var merged = before.Select(f =>
                        string.Equals(f.Path, part.MainFile, StringComparison.OrdinalIgnoreCase)
                            ? (spliced is null ? f : f with { Content = spliced, DerivedFromClaimIds = f.DerivedFromClaimIds.Union(answerMain!.DerivedFromClaimIds).ToArray() })
                            : partFiles.FirstOrDefault(a => string.Equals(a.Path, f.Path, StringComparison.OrdinalIgnoreCase)) ?? f)
                    .Concat(partFiles.Where(a => !before.Any(f => string.Equals(f.Path, a.Path, StringComparison.OrdinalIgnoreCase))
                                                 && !string.Equals(a.Path, part.MainFile, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                yield return Stage("streaming", 2, routineRepair.Names.Count == 0
                    ? $"Part {part.Number} of {parts.Count}: replaced its stub files; the part's code is kept as it was"
                    : spliced is null
                    ? $"Part {part.Number} of {parts.Count}: the answer had no routines to splice; keeping the part as it was"
                    : $"Part {part.Number} of {parts.Count}: spliced {string.Join(", ", routineRepair.Names)} back into {part.MainFile}");
                partFiles = merged;
            }
            // A repair answer with no files for one part of several means "nothing to change here": keep that part's
            // files from the package that failed rather than losing the round.
            if (partFiles.Count == 0 && parts.Count > 1 && !string.IsNullOrWhiteSpace(request.RepairHint))
            {
                var kept = FaithfulConversion.PreviousPartFiles(request.PreviousPackageFilesJson, part, unit.ClassName);
                if (kept.Count > 0)
                {
                    yield return Stage("streaming", 2, $"Part {part.Number} of {parts.Count}: no changes returned; keeping its {kept.Count} file(s) from the previous attempt");
                    partFiles = kept;
                }
            }
            if (partFiles.Count == 0)
            {
                yield return new("error", new
                {
                    code = "provider.no_files_generated",
                    message = parts.Count == 1 ? "The model's answer did not contain a files array." : $"Part {part.Number} of {parts.Count}: the model's answer did not contain a files array.",
                    retryable = true,
                });
                yield break;
            }

            // Every routine this part was asked for must come back as a member of the unit's class. One that is missing
            // (answered with a stub, or skipped because an earlier part had stubbed it) is asked for once more by name.
            if (FaithfulConversion.SupportsParts(request.SourceSchema) && part.RoutineNames.Count > 0)
            {
                var missing = FaithfulParts.MissingRoutines(partFiles, unit.ClassName, part.RoutineNames);
                if (missing.Count > 0)
                {
                    yield return Stage("streaming", 2, $"Part {part.Number} of {parts.Count} left out {missing.Count} routine(s) ({string.Join(", ", missing.Take(4))}{(missing.Count > 4 ? ", …" : "")}); asking for them again");
                    var retryPrompt = userPrompt +
                        "\n\n## Your previous answer left out routines\n\nIt did not declare these routines as members of `" + unit.ClassName + "`: " +
                        string.Join(", ", missing.Select(m => $"`{m}`")) + ". A stub file is not a conversion. Return " + part.MainFile +
                        " again with EVERY routine this part lists, each converted line for line, plus its stub files.";
                    var retry = await StreamToolCallAsync(JsonSerializer.Serialize(BuildToolRequest(system, retryPrompt, FaithfulConversion.EmitPackageTool(), maxOutput)),
                        cacheKey, _ => { }, request, unit, ct);
                    if (retry.Error is null && !string.Equals(retry.StopReason, "max_tokens", StringComparison.OrdinalIgnoreCase))
                    {
                        inputTokens += retry.InputTokens;
                        outputTokens += retry.OutputTokens;
                        var retryFiles = FaithfulConversion.ParseToolFiles(retry.ToolJson, claimIds);
                        if (retryFiles.Count > 0 && FaithfulParts.MissingRoutines(retryFiles, unit.ClassName, part.RoutineNames).Count < missing.Count)
                            partFiles = retryFiles;
                    }
                }
            }
            // A repair answer changes only what the errors need: declarations and files it dropped are put back, since
            // the parts kept as they were still use them.
            if (FaithfulConversion.SupportsParts(request.SourceSchema) && !string.IsNullOrWhiteSpace(request.RepairHint))
            {
                var before = FaithfulConversion.PreviousPartFiles(request.PreviousPackageFilesJson, part, unit.ClassName);
                if (before.Count > 0) partFiles = FaithfulParts.RestoreDropped(partFiles, before, request.RepairHint);
            }
            written.Add(partFiles);
        }

        yield return Stage("validating", 3, "Parsing the converted unit");

        // Parts of one unit (and stubs several parts wrote) compile as one: a member or class attribute written twice is kept once.
        // Names the code uses that nothing declares but the symbol table (or the module's own declarations) knows get a
        // declaration — before the dedupe, so a stub class extended here becomes one partial type with the model's.
        var allParts = FaithfulConversion.DropMisplacedRoutines(FaithfulConversion.MergeParts(written), parts, unit.ClassName);
        if (FaithfulConversion.SupportsParts(request.SourceSchema))
            allParts = Vb6MissingDeclarations.Fill(allParts, request.ProjectSymbols, request.OriginalSourceText, unit.ClassName,
                isModule: unit.UnitPath.EndsWith(".bas", StringComparison.OrdinalIgnoreCase));
        var files = FaithfulParts.Dedupe(allParts, unit.ClassName);
        var package = FaithfulConversion.MergeWithArchetype(files, archetype)
            .Select(f => new GeneratedFile(f.Path, f.Language, f.Content, f.DerivedFromClaimIds))
            .ToList();

        yield return Stage("committing", 4, "Persisting package + commit metadata");

        foreach (var file in package)
        {
            ct.ThrowIfCancellationRequested();
            yield return new("file_started", new { path = file.Path, language = file.Language, derivedFrom = file.DerivedFromClaimIds });
            await foreach (var chunk in StreamFileChunks(file.Content, ct))
                yield return new("file_chunk", new { path = file.Path, content = chunk });
            yield return new("file_done", new
            {
                path = file.Path,
                lineCount = file.LineCount,
                todoCount = file.TodoCount,
                derivedFrom = file.DerivedFromClaimIds,
            });
        }

        var fileObjects = package.Select(f => (object?)new Dictionary<string, object?>
        {
            ["path"] = f.Path,
            ["language"] = f.Language,
            ["content"] = f.Content,
            ["lineCount"] = f.LineCount,
            ["todoCount"] = f.TodoCount,
            ["derivedFromClaimIds"] = f.DerivedFromClaimIds,
        }).ToList();

        sw.Stop();
        yield return new("__final__", new Dictionary<string, object?>
        {
            ["files"] = fileObjects,
            ["inputTokens"] = inputTokens,
            ["outputTokens"] = outputTokens,
            ["latencyMs"] = sw.ElapsedMilliseconds,
            ["archetypeId"] = archetype.Manifest.Id,
            ["promptTemplateId"] = loaded.PromptId,
            ["promptTemplateVersion"] = loaded.Version,
            ["mode"] = FaithfulConversion.Mode,
        });

        _logger.LogInformation(
            "Faithful conversion for spec {Spec}: unit {Unit} ({Routines} routines) → {Files} files, {In}/{Out} tokens",
            request.SpecId, unit.UnitPath, unit.Routines.Count, package.Count, inputTokens, outputTokens);
    }

    private sealed record CallError(string Code, string Message, bool Retryable);

    private sealed record ToolCallResult(string? ToolJson, int InputTokens, int OutputTokens, string? StopReason, CallError? Error);

    /// <summary>
    /// One streamed forced-tool call: sends <paramref name="body"/>, hands every chunk of the tool's input to
    /// <paramref name="onToken"/> as it arrives, and returns the assembled input, the token counts and the stop reason,
    /// or the provider's reason for failing (never thrown, so the caller can report it).
    /// </summary>
    private async Task<ToolCallResult> StreamToolCallAsync(
        string body, string cacheKey, Action<string> onToken, ScaffoldRequest request, FaithfulConversion.UnitContext unit, CancellationToken ct)
    {
        HttpResponseMessage resp;
        using var lease = await _limiter.AcquireAsync(cacheKey, ct);
        try
        {
            resp = await _http.SendAsync(AnthropicHttp.BuildMessagesRequest(_opts, body), HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Faithful conversion transport failure for spec {Spec} ({Unit})", request.SpecId, unit.UnitPath);
            return new(null, 0, 0, null, new("provider.transport", $"Could not reach Anthropic: {ex.Message}", true));
        }
        using (resp)
        {
            _limiter.Observe(resp);
            if (!resp.IsSuccessStatusCode)
            {
                var upstream = await resp.Content.ReadAsStringAsync(ct);
                var status = (int)resp.StatusCode;
                return new(null, 0, 0, null, new(
                    status == 429 ? "provider.rate_limited" : status >= 500 ? "provider.unavailable" : "provider.rejected",
                    $"Anthropic returned {status}: {Truncate(upstream, 400)}",
                    status == 429 || status >= 500));
            }

            var buffer = new StringBuilder(64 * 1024);
            int inputTokens = 0, outputTokens = 0;
            string? stopReason = null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? eventType = null;
            while (!reader.EndOfStream)
            {
                ct.ThrowIfCancellationRequested();
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                if (line.Length == 0) { eventType = null; continue; }
                if (line.StartsWith("event:", StringComparison.Ordinal)) { eventType = line[6..].Trim(); continue; }
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var json = line[5..].Trim();
                if (json.Length == 0) continue;
                JsonElement ev;
                try { using var doc = JsonDocument.Parse(json); ev = doc.RootElement.Clone(); }
                catch (JsonException) { continue; }
                var type = ev.TryGetProperty("type", out var tEl) ? tEl.GetString() : eventType;
                switch (type)
                {
                    case "message_start":
                        if (ev.TryGetProperty("message", out var msg) && msg.TryGetProperty("usage", out var u0)
                            && u0.TryGetProperty("input_tokens", out var inT))
                            inputTokens = inT.GetInt32();
                        break;
                    case "content_block_delta":
                        if (ev.TryGetProperty("delta", out var delta) && AnthropicLlmProvider.DeltaText(delta) is { Length: > 0 } chunk)
                        {
                            buffer.Append(chunk);
                            onToken(chunk);
                        }
                        break;
                    case "message_delta":
                        if (ev.TryGetProperty("delta", out var md) && md.TryGetProperty("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String)
                            stopReason = sr.GetString();
                        if (ev.TryGetProperty("usage", out var u1) && u1.TryGetProperty("output_tokens", out var outT))
                            outputTokens = outT.GetInt32();
                        break;
                    case "error":
                        var message = ev.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var em)
                            ? em.GetString() ?? "Anthropic emitted an error event."
                            : "Anthropic emitted an error event.";
                        return new(null, inputTokens, outputTokens, stopReason, new("provider.stream_error", message, true));
                }
            }
            return new(buffer.Length > 0 ? buffer.ToString() : null, inputTokens, outputTokens, stopReason, null);
        }
    }

    /// <summary>A streamed Messages request with one forced tool and a
    /// cached system block; the caller reads the SSE and assembles the
    /// tool input from the <c>input_json_delta</c> chunks.</summary>
    private Dictionary<string, object?> BuildToolRequest(
        string systemPrompt, string userPrompt, Dictionary<string, object?> tool, int maxTokens) => new()
    {
        ["model"] = _opts.Model,
        ["max_tokens"] = maxTokens,
        ["stream"] = true,
        ["tools"] = new[] { tool },
        ["tool_choice"] = new Dictionary<string, object?> { ["type"] = "tool", ["name"] = tool["name"] },
        ["system"] = new[]
        {
            new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = systemPrompt,
                ["cache_control"] = new { type = "ephemeral" },
            },
        },
        ["messages"] = new[]
        {
            new Dictionary<string, object?> { ["role"] = "user", ["content"] = userPrompt },
        },
    };

    private sealed record GeneratedFile(string Path, string Language, string Content, string[] DerivedFromClaimIds)
    {
        public int LineCount => Content.Count(c => c == '\n') + 1;
        public int TodoCount
        {
            get
            {
                int n = 0, idx = 0;
                while ((idx = Content.IndexOf("TODO", idx, StringComparison.Ordinal)) >= 0) { n++; idx += 4; }
                return n;
            }
        }
    }

    /// <summary>
    /// Parse the model's files array, defensively (markdown fences / prose
    /// wrapping tolerated via brace-depth scan, same pattern as
    /// HarmonisationPipeline / PatternAnalysisOrchestrator).
    ///
    /// <c>derivedFromClaimIds</c> comes from the model's own response for
    /// each file, filtered against <paramref name="validClaimIds"/> — the
    /// real id set from the signed spec the model was actually given.
    /// Grounding this in code rather than trusting the model's compliance
    /// with the prompt matters in practice: even with the prompt (v3+)
    /// telling it to cite the given spec's real ids, it sometimes invents
    /// its own finer-grained ids instead (observed live: "dau.locate_..."
    /// style ids that exist nowhere in the spec). Filtering means an
    /// invented id can never reach the UI, at the cost of a shorter
    /// citation list for files where the model didn't stick to the given
    /// vocabulary — better an honest gap than a fabricated citation.
    ///
    /// Only falls back to the reference archetype's per-path mapping when
    /// the model omits the field for a file entirely (empty/missing, not
    /// merely "filtered to nothing"); that mapping describes the REFERENCE
    /// routine's own example claims, not this routine's, so it's a last
    /// resort for older/malformed responses, not the primary source (a
    /// prior version of this method used it unconditionally, which meant
    /// every scaffolded file was mislabeled with whichever archetype's
    /// author happened to write for their own worked example).
    /// </summary>
    private static List<GeneratedFile> ParseFiles(
        string rawJson, ArchetypeRegistry.LoadedArchetype archetype, HashSet<string> validClaimIds)
    {
        var claimsByPath = archetype.Files.ToDictionary(f => f.Path, f => f.DerivedFromClaimIds);
        var result = new List<GeneratedFile>();

        var json = ExtractFirstJsonObject(rawJson);
        if (json is null) return result;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("files", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var path = ReadString(item, "path", "");
                if (string.IsNullOrWhiteSpace(path)) continue;
                var language = ReadString(item, "language", "java");
                var content = ReadString(item, "content", "");
                var modelClaims = item.TryGetProperty("derivedFromClaimIds", out var c) && c.ValueKind == JsonValueKind.Array
                    ? c.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToArray()
                    : Array.Empty<string>();
                var claims = modelClaims.Length > 0
                    ? modelClaims.Where(validClaimIds.Contains).ToArray()
                    : claimsByPath.TryGetValue(path, out var archetypeClaims) ? archetypeClaims : Array.Empty<string>();
                result.Add(new GeneratedFile(path, language, content, claims));
            }
        }
        catch
        {
            // Leave whatever parsed successfully before the failure.
        }
        return result;
    }

    /// <summary>
    /// The complete set of claim ids that actually exist in the signed
    /// spec the model was given — every <c>id</c> across invariants,
    /// side_effects, edge_cases, open_questions, inputs, and outputs. Used
    /// to filter <c>derivedFromClaimIds</c> so a hallucinated id can never
    /// reach the UI, regardless of how faithfully the model followed the
    /// prompt's instruction to cite only real ids.
    /// </summary>
    /// <summary>The file a source language's mapping onto a target family lives in, under that language's prompts.</summary>
    /// <summary>
    /// In-place modernization (the routine's own file, upgraded) applies to an in-place language unless the archetype
    /// picked for it generates a full package — e.g. a Java business method that becomes a Spring Boot REST service.
    /// </summary>
    public static bool UsesInPlace(SpecSchema? schema, ArchetypeRegistry.LoadedArchetype? picked) =>
        schema?.InPlaceModernization == true
        && !string.Equals(picked?.Manifest.Generation, "package", StringComparison.OrdinalIgnoreCase);

    public static string ScaffoldMappingAssetFileName(string family) => $"scaffold-mapping.{family}.md";

    /// <summary>The source language's mapping note for this target family, or null when it has none.</summary>
    public static string? ScaffoldMappingNote(PromptLibrary prompts, string? sourceSchema, string family) =>
        string.IsNullOrWhiteSpace(sourceSchema) ? null : prompts.TryReadAsset(sourceSchema, ScaffoldMappingAssetFileName(family));

    public static HashSet<string> ExtractValidClaimIds(string signedSpecJson)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(signedSpecJson);
            // Every claim section the spec has — the four every schema shares and a language's own (PHP's
            // http_contracts and data_accesses, COBOL's section_contracts …): each is an array of objects with an id.
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                var arr = property.Value;
                if (arr.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("id", out var idEl)
                        && idEl.ValueKind == JsonValueKind.String
                        && idEl.GetString() is { Length: > 0 } id)
                    {
                        ids.Add(id);
                    }
                }
            }
        }
        catch
        {
            // Malformed spec JSON: no known-valid ids, so every file falls
            // back to the archetype's own mapping below (same as if the
            // model had returned nothing) rather than trusting anything
            // unverifiable.
        }
        return ids;
    }

    private static string? ExtractFirstJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        int start = text.IndexOf('{');
        if (start < 0) return null;
        int depth = 0;
        bool inString = false;
        bool escape = false;
        for (int i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (escape) { escape = false; continue; }
            if (c == '\\' && inString) { escape = true; continue; }
            if (c == '"') { inString = !inString; continue; }
            if (inString) continue;
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return text.Substring(start, i - start + 1);
            }
        }
        return null;
    }

    private static string ReadString(JsonElement e, string prop, string fallback) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static ExtractionEvent Stage(string stage, int step, string label) =>
        new("stage", new { stage, step, of = 4, label });

    private static async IAsyncEnumerable<string> StreamFileChunks(
        string content, [EnumeratorCancellation] CancellationToken ct)
    {
        var lines = content.Split('\n');
        var buf = "";
        var rng = new Random(7);
        for (int i = 0; i < lines.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            buf += lines[i] + (i < lines.Length - 1 ? "\n" : "");
            if (buf.Length >= rng.Next(40, 110) || i == lines.Length - 1)
            {
                yield return buf;
                buf = "";
            }
        }
        if (buf.Length > 0) yield return buf;
        await Task.CompletedTask;
    }
}
