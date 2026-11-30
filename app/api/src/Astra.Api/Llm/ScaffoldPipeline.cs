using System.Runtime.CompilerServices;
using System.Text.Json;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Llm.Archetypes;
using Astra.Api.Office;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Llm;

public sealed class ScaffoldPipeline
{
    // Fallback only — used to populate ScaffoldRequest (which no provider
    // actually consults for prompt lookup; each resolves its own prompt
    // via PromptLibrary keyed on the real target stack) and as a safety
    // net if a provider's __final__ payload omits promptTemplateId/
    // Version. The real, per-stack values a provider actually used come
    // back in that payload — see UnpackPayload — and that's what gets
    // persisted to the LlmCall row below, not these constants.
    public const string DefaultPromptTemplateId = "dotnet-scaffold";
    public const string DefaultPromptTemplateVersion = "v2.0";
    public const string TargetPlatform = "dotnet10";

    private readonly IScaffoldProvider _provider;
    private readonly AppDbContext _db;
    private readonly IBlobClient _blob;
    private readonly StorageOptions _storage;
    private readonly IAuditLogger _audit;
    private readonly DevPersonaContext _persona;
    private readonly ILogger<ScaffoldPipeline> _logger;
    private readonly ArchetypeRegistry? _archetypes;
    private readonly ProjectContextLoader? _projectContext;

    public ScaffoldPipeline(
        IScaffoldProvider provider,
        AppDbContext db,
        IBlobClient blob,
        StorageOptions storage,
        IAuditLogger audit,
        DevPersonaContext persona,
        ILogger<ScaffoldPipeline> logger,
        ArchetypeRegistry? archetypes = null,
        ProjectContextLoader? projectContext = null)
    {
        _archetypes = archetypes;
        _projectContext = projectContext;
        _provider = provider;
        _db = db;
        _blob = blob;
        _storage = storage;
        _audit = audit;
        _persona = persona;
        _logger = logger;
    }

    public IAsyncEnumerable<ExtractionEvent> RunAsync(
        Guid specId,
        CancellationToken ct) => RunAsync(specId, TargetPlatform, ct);

    public async IAsyncEnumerable<ExtractionEvent> RunAsync(
        Guid specId,
        string targetStack,
        [EnumeratorCancellation] CancellationToken ct,
        string? repairHint = null)
    {
        // Phase #4 / value-add #3 — engineer-chosen target stack.
        // The pipeline currently delegates to a single scaffold provider, but
        // recording the requested stack on the LlmCall + Scaffold row gives
        // us provenance for the day Java-Spring (or any preview archetype)
        // gets its own provider wired in.
        var spec = await _db.Specs
            .Include(s => s.Subroutine).ThenInclude(s => s!.SourceFile)
            .FirstOrDefaultAsync(s => s.Id == specId, ct);
        if (spec is null)
        {
            yield return new("error", new { code = "spec.not_found", message = $"Spec {specId} not found", retryable = false });
            yield break;
        }
        if (spec.State != "SIGNED")
        {
            yield return new("error", new
            {
                code = "spec.not_signed",
                message = $"Scaffold requires SIGNED spec (was {spec.State}).",
                retryable = false,
            });
            yield break;
        }

        // Subroutine state → SCAFFOLDING for the duration.
        if (spec.Subroutine is not null)
        {
            spec.Subroutine.State = "SCAFFOLDING";
            await _db.SaveChangesAsync(ct);
        }

        // Which prompt actually runs is resolved inside the provider (each
        // picks its own per-target-stack prompt via PromptLibrary), so it
        // isn't known yet at this point — the provider emits its own
        // "provider_info" moments later with the real prompt kind, and the
        // __final__ payload carries the real id/version for persistence
        // below. Omitted here rather than guessed, to avoid ever showing a
        // wrong value (this event previously always claimed
        // DefaultPromptTemplateId/Version regardless of target stack).
        yield return new("provider_info", new
        {
            name = _provider.Info.Name,
            model = _provider.Info.Model,
            configVersion = _provider.Info.ConfigVersion,
            targetPlatform = targetStack,
        });

        // Phase 16.0 — in-place modernization schemas (see
        // AnthropicScaffoldProvider.GenerateInPlaceAsync) transform the
        // routine's own file instead of an archetype, so the pipeline
        // always has the original text on hand to pass through.
        var originalSourceText = spec.Subroutine?.SourceFile?.BlobUri is { Length: > 0 } sourceBlobUri
            ? await _blob.GetTextAsync(sourceBlobUri, ct)
            : "";

        // WS3 Mode A — a faithful 1:1 conversion works on the whole unit the
        // routine lives in: every sibling routine in line order, and the
        // signed specs among them as guardrails. The anchor spec is signed
        // (checked above); siblings without a signed spec are converted from
        // source and marked so in the output.
        FaithfulConversion.UnitContext? unit = null;
        if (FaithfulConversion.IsFaithful(targetStack) && spec.Subroutine is not null)
        {
            var fileId = spec.Subroutine.SourceFileId;
            var siblings = await _db.Subroutines.AsNoTracking()
                .Where(s => s.SourceFileId == fileId)
                .ToListAsync(ct);
            var siblingIds = siblings.Select(s => s.Id).ToList();
            var siblingSpecs = await _db.Specs.AsNoTracking()
                .Where(sp => siblingIds.Contains(sp.SubroutineId))
                .ToListAsync(ct);
            unit = FaithfulConversion.Build(spec.Subroutine.SourceFile?.RelativePath ?? "", siblings, siblingSpecs);
        }

        // A repair of a faithful package edits the previous one: hand the
        // provider the files the failed gate saw.
        string? previousFiles = null;
        if (unit is not null && !string.IsNullOrWhiteSpace(repairHint))
        {
            var previous = await _db.Scaffolds.AsNoTracking()
                .FirstOrDefaultAsync(s => s.SpecId == specId && s.TargetPlatform == targetStack, ct);
            if (previous?.PackageBlobUri is { Length: > 0 } previousUri)
            {
                try
                {
                    using var previousManifest = JsonDocument.Parse(await _blob.GetTextAsync(previousUri, ct));
                    if (previousManifest.RootElement.TryGetProperty("files", out var previousArray) && previousArray.ValueKind == JsonValueKind.Array)
                        previousFiles = previousArray.GetRawText();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Previous package for spec {Spec} could not be read; repairing without it", specId);
                }
            }
        }

        // A routine from an Office document looks values up on the workbook's own sheets. Those values are copied into
        // the package as data (never typed by the model, which used to invent a "small sample" of them).
        var dataTables = unit is null && string.Equals(targetStack, "react-python", StringComparison.OrdinalIgnoreCase)
            ? await LoadDataTablesAsync(spec.Subroutine, ct)
            : new List<DataTable>();
        // The canonical path writes a package from the spec; the code of the routine and of what it calls travels with
        // it so outside requests are reproduced key for key (faithful mode already converts the whole unit from source).
        var callTreeNote = unit is null && string.Equals(targetStack, "react-python", StringComparison.OrdinalIgnoreCase)
            ? await LoadCallTreeSourceAsync(spec.Subroutine, ct)
            : null;
        var workbookInputsNote = unit is null && string.Equals(targetStack, "react-python", StringComparison.OrdinalIgnoreCase)
            ? await LoadWorkbookInputsAsync(spec.Subroutine, ct)
            : null;

        // W4 — the project's module page and glossary as background (user turn only), and the pattern template: when
        // the decision uses templates and the unit's pattern has an approved one for this stack, the package is made
        // from it instead of the default pick. Both are recorded on the package (context_json, manifest notes).
        var projectContext = UnitProjectContext.Empty;
        TemplateChoice? template = null;
        if (_projectContext is not null && spec.Subroutine?.SourceFile is { } sf)
        {
            var corpusId = await _db.SourceVersions.AsNoTracking().Where(v => v.Id == sf.SourceVersionId)
                .Select(v => (Guid?)v.CorpusId).FirstOrDefaultAsync(ct);
            if (corpusId is { } cid)
            {
                // A faithful conversion works on the whole unit; a canonical package on the routine's own lines.
                var unitSource = unit is not null
                    ? originalSourceText
                    : ProjectContextRules.UnitSlice(originalSourceText, spec.Subroutine.LineStart, spec.Subroutine.LineEnd);
                projectContext = await _projectContext.ForUnitAsync(_db, cid, sf.SourceVersionId, sf.RelativePath, unitSource, ct);
                template = await _projectContext.ChooseTemplateAsync(_db, cid, spec.SubroutineId, spec.Subroutine.Name,
                    targetStack, spec.Subroutine.SourceLanguage ?? "", ct);
            }
        }
        var projectContextText = ProjectContextRules.Render(projectContext, unit is not null ? ProjectContextUse.Faithful : ProjectContextUse.Code);
        var contextJson = ProjectContextRules.ToMetadata(projectContext, projectContextText, template);
        var contextNote = ProjectContextRules.Note(contextJson);
        if (template is { Applied: true } || !projectContext.IsEmpty)
            yield return new("project_context_attached", new
            {
                modulePage = projectContext.ModuleDoc?.ModuleName,
                glossaryTerms = projectContext.Glossary.Count,
                template = template?.ArchetypeId,
                templateReason = template?.Reason,
                approxTokens = ProjectContextRules.ApproxTokens(projectContextText),
            });

        var req = new ScaffoldRequest(
            spec.Id,
            spec.Subroutine?.Name ?? "",
            spec.Subroutine?.SourceFile?.RelativePath ?? "",
            spec.SpecJson.RootElement.GetRawText(),
            targetStack,
            DefaultPromptTemplateId,
            DefaultPromptTemplateVersion,
            spec.Subroutine?.SourceLanguage ?? "",
            originalSourceText,
            repairHint,
            unit,
            previousFiles,
            dataTables.Count == 0 ? null : WorkbookTables.DescribeForPrompt(dataTables),
            callTreeNote,
            workbookInputsNote,
            unit is not null && string.Equals(spec.Subroutine?.SourceLanguage, "vb6", StringComparison.OrdinalIgnoreCase)
                ? await LoadVb6SymbolsAsync(spec.Subroutine!, originalSourceText, ct)
                : null,
            projectContextText.Length == 0 ? null : projectContextText,
            template is { Applied: true } && unit is null ? template.ArchetypeId : null);

        object? finalPayload = null;
        var providerReportedError = false;

        // A faithful conversion is of the whole unit: when a sibling routine's package was made from the same unit
        // text, with the same signed specs, for the same target, it is this routine's package too — copy it instead of
        // asking the model to convert the same unit again. A repair always regenerates.
        var unitKey = unit is null ? null : FaithfulConversion.UnitKey(originalSourceText, unit, targetStack);
        var reused = unit is not null && unitKey is not null && string.IsNullOrWhiteSpace(repairHint)
            ? await FindReusableUnitPackageAsync(unit, spec.Id, targetStack, unitKey, ct)
            : null;
        if (reused is { } r)
        {
            yield return new("stage", new { stage = "reusing", step = 2, of = 4,
                label = $"Reusing the conversion of {unit!.UnitName} already made for {r.Routine}: same unit source, same signed specs" });
            finalPayload = new Dictionary<string, object?>
            {
                ["files"] = JsonDocument.Parse(r.FilesJson).RootElement.Clone(),
                ["inputTokens"] = 0,
                ["outputTokens"] = 0,
                ["latencyMs"] = 0L,
                ["promptTemplateId"] = FaithfulConversion.PromptKind,
                ["promptTemplateVersion"] = "reused",
            };
        }
        else
        {
            await foreach (var evt in _provider.GenerateAsync(req, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (evt.Type == "__final__") { finalPayload = evt.Data; continue; }
                if (evt.Type == "error") providerReportedError = true;
                yield return evt;
            }
        }

        if (finalPayload is null)
        {
            // The provider's own error already said why; a second, generic
            // error would only replace it in the run's summary.
            if (!providerReportedError)
            {
                yield return new("error", new
                {
                    code = "provider.no_final_payload",
                    message = "Provider stream ended without producing a scaffold package.",
                    retryable = true,
                });
            }
            if (spec.Subroutine is not null)
                spec.Subroutine.State = await _db.Scaffolds.AnyAsync(s => s.SpecId == specId, ct) ? "SCAFFOLDED" : "SIGNED";
            await _db.SaveChangesAsync(ct);
            yield break;
        }

        var (filesJson, inputTokens, outputTokens, latencyMs, fileCount, totalLines, todoCount,
                promptTemplateId, promptTemplateVersion) = UnpackPayload(finalPayload);

        // The workbook's own values go into the package as files, byte for byte as read from the sheets.
        if (dataTables.Count > 0)
        {
            var array = System.Text.Json.Nodes.JsonNode.Parse(filesJson)!.AsArray();
            foreach (var t in dataTables)
            {
                var content = WorkbookTables.ToJson(t);
                var path = $"backend/data/{t.Slug}.json";
                foreach (var stale in array.Where(n => n?["path"]?.GetValue<string>() == path).ToList()) array.Remove(stale);
                array.Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["path"] = path,
                    ["language"] = "json",
                    ["content"] = content,
                    ["lineCount"] = 1,
                    ["todoCount"] = 0,
                    ["derivedFromClaimIds"] = new System.Text.Json.Nodes.JsonArray(),
                });
            }
            // The loader the generated code reads them through, so it never parses the data files itself.
            foreach (var stale in array.Where(n => n?["path"]?.GetValue<string>() == WorkbookTables.LoaderPath).ToList()) array.Remove(stale);
            array.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["path"] = WorkbookTables.LoaderPath,
                ["language"] = "python",
                ["content"] = WorkbookTables.LoaderSource,
                ["lineCount"] = WorkbookTables.LoaderSource.Count(c => c == '\n') + 1,
                ["todoCount"] = 0,
                ["derivedFromClaimIds"] = new System.Text.Json.Nodes.JsonArray(),
            });
            filesJson = array.ToJsonString();
            (fileCount, totalLines) = (array.Count, array.Sum(n => n?["lineCount"]?.GetValue<int>() ?? 0));
        }

        // The archetype's dependency pins are a floor: a regenerated package never goes back to an older, advisory-listed version.
        if (_archetypes is not null && string.Equals(targetStack, Validation.CompileValidator.ReactPythonStack, StringComparison.OrdinalIgnoreCase))
        {
            var reference = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var a in _archetypes.All().Where(a => string.Equals(a.Manifest.TargetStack, targetStack, StringComparison.OrdinalIgnoreCase)))
                foreach (var f in a.Files.Where(f => f.Path is DependencyFloor.PackageJson or DependencyFloor.Requirements))
                    reference.TryAdd(f.Path, f.Content);
            if (reference.Count > 0)
            {
                var array = System.Text.Json.Nodes.JsonNode.Parse(filesJson)!.AsArray();
                var raised = DependencyFloor.Apply(array, reference);
                if (raised.Count > 0)
                {
                    filesJson = array.ToJsonString();
                    _logger.LogInformation("Scaffold for spec {Spec}: raised to the archetype's pins: {Raised}", spec.Id, string.Join(", ", raised));
                }
            }
        }

        // Persist the LlmCall row — using the prompt id/version the
        // provider ACTUALLY resolved (from its __final__ payload), not
        // this class's own DefaultPromptTemplateId/Version. Those defaults
        // only apply when a provider's payload omits the fields entirely
        // (see UnpackPayload) — every current provider supplies them.
        var llmCall = new LlmCall
        {
            Id = Guid.NewGuid(),
            Provider = _provider.Info.Name,
            Model = _provider.Info.Model,
            PromptTemplateId = promptTemplateId,
            PromptTemplateVersion = promptTemplateVersion,
            ProviderConfigVersion = _provider.Info.ConfigVersion,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            LatencyMs = latencyMs,
            CostUsd = ModelPricing.Estimate(_provider.Info.Name, _provider.Info.Model, inputTokens, outputTokens),
            Status = reused is null ? "success" : "reused",
            CalledAt = DateTimeOffset.UtcNow,
        };
        await _db.LlmCalls.AddAsync(llmCall, ct);

        // Write the manifest to the scaffolds bucket. Keyed by (spec, target)
        // — a spec can carry an independent scaffold per target stack, so
        // generating a NEW target must not find (and overwrite) a scaffold
        // that was built for a DIFFERENT one.
        var existing = await _db.Scaffolds.FirstOrDefaultAsync(
            s => s.SpecId == specId && s.TargetPlatform == targetStack, ct);
        var scaffoldId = existing?.Id ?? Guid.NewGuid();
        var manifest = new
        {
            scaffoldId,
            specId = spec.Id,
            subroutineId = spec.SubroutineId,
            targetPlatform = targetStack,
            mode = unit is null ? "archetype" : FaithfulConversion.Mode,
            unit = unit is null ? null : new
            {
                name = unit.UnitName,
                path = unit.UnitPath,
                routineCount = unit.Routines.Count,
                signedSpecCount = unit.SignedCount,
                key = unitKey,
                reusedFrom = reused?.ScaffoldId,
            },
            generatedAt = DateTimeOffset.UtcNow,
            generatedBy = _persona.DisplayName,
            // W4: what the package was generated with (module page, glossary, pattern template and why), and the
            // same as one plain line for whoever opens the package.
            context = JsonDocument.Parse(contextJson).RootElement,
            notes = contextNote.Length == 0 ? Array.Empty<string>() : new[] { contextNote },
            files = JsonDocument.Parse(filesJson).RootElement,
        };
        var manifestText = JsonSerializer.Serialize(manifest);
        var blobUri = await _blob.PutTextAsync(
            _storage.Buckets.Scaffolds,
            $"{scaffoldId}/manifest.json",
            manifestText,
            "application/json",
            ct);

        var now = DateTimeOffset.UtcNow;
        Scaffold scaffold;
        if (existing is null)
        {
            scaffold = new Scaffold
            {
                Id = scaffoldId,
                SpecId = spec.Id,
                State = "SCAFFOLDED",
                LlmCallId = llmCall.Id,
                TargetPlatform = targetStack,
                PackageBlobUri = blobUri,
                FileCount = fileCount,
                TotalLines = totalLines,
                TodoCount = todoCount,
                GeneratedAt = now,
                ContextJson = contextJson,
            };
            await _db.Scaffolds.AddAsync(scaffold, ct);
        }
        else
        {
            existing.State = "SCAFFOLDED";
            existing.LlmCallId = llmCall.Id;
            existing.TargetPlatform = targetStack;
            existing.PackageBlobUri = blobUri;
            existing.FileCount = fileCount;
            existing.TotalLines = totalLines;
            existing.TodoCount = todoCount;
            existing.GeneratedAt = now;
            existing.ContextJson = contextJson;
            existing.GitBranch = null;
            existing.GitCommitHash = null;
            existing.GitCommitUrl = null;
            scaffold = existing;
        }

        if (spec.Subroutine is not null) spec.Subroutine.State = "SCAFFOLDED";
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(
            "scaffold.generated",
            "spec", spec.Id,
            _persona,
            new
            {
                scaffoldId = scaffold.Id,
                provider = _provider.Info.Name,
                model = _provider.Info.Model,
                targetPlatform = targetStack,
                mode = unit is null ? "archetype" : FaithfulConversion.Mode,
                unit = unit?.UnitPath,
                fileCount, totalLines, todoCount,
                inputTokens, outputTokens, latencyMs,
                blobUri,
                projectContext = JsonDocument.Parse(contextJson).RootElement,
            },
            ct: ct);

        yield return new("done", new
        {
            scaffoldId = scaffold.Id,
            specId = spec.Id,
            mode = unit is null ? "archetype" : FaithfulConversion.Mode,
            unitPath = unit?.UnitPath,
            unitRoutineCount = unit?.Routines.Count,
            fileCount, totalLines, todoCount,
            inputTokens, outputTokens, latencyMs,
            costUsd = llmCall.CostUsd,
            packageBlobUri = blobUri,
            template = template is { Applied: true } && unit is null ? template.ArchetypeId : null,
            notes = contextNote,
        });

        _logger.LogInformation(
            "Scaffold complete: spec={Spec} scaffold={Scaffold} {Files} files {TodoCount} TODOs in {Ms}ms",
            spec.Id, scaffold.Id, fileCount, todoCount, latencyMs);
    }

    /// <summary>A version's VB6 symbol table, built once per source version (a version's code never changes).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Lazy<Task<Vb6ProjectSymbols>>> Vb6Symbols = new();

    /// <summary>The project names a VB6 unit uses that other units declare (see <see cref="Vb6ProjectSymbols"/>); null on any read problem.</summary>
    private async Task<string?> LoadVb6SymbolsAsync(Subroutine sub, string unitText, CancellationToken ct)
    {
        if (sub.SourceFile is null) return null;
        var versionId = sub.SourceFile.SourceVersionId;
        try
        {
            var symbols = await Vb6Symbols.GetOrAdd(versionId, _ => new Lazy<Task<Vb6ProjectSymbols>>(async () =>
            {
                var files = await _db.SourceFiles.AsNoTracking()
                    .Where(f => f.SourceVersionId == versionId && f.Kind == "code")
                    .Select(f => new { f.RelativePath, f.BlobUri }).ToListAsync(CancellationToken.None);
                var vb = files.Where(f => Evidence.Vb6Facts.IsVb6(f.RelativePath)).ToList();
                var texts = new System.Collections.Concurrent.ConcurrentBag<(string, string)>();
                await Parallel.ForEachAsync(vb, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (f, token) =>
                    texts.Add((f.RelativePath, await _blob.GetTextAsync(f.BlobUri, token))));
                var routines = await _db.Subroutines.AsNoTracking()
                    .Where(s => s.SourceFile!.SourceVersionId == versionId)
                    .Select(s => new { s.Name, s.Signature, Path = s.SourceFile!.RelativePath }).ToListAsync(CancellationToken.None);
                return Vb6ProjectSymbols.Build(texts, routines.Select(r => (r.Name, r.Signature ?? "", r.Path)));
            })).Value;
            return symbols.RenderFor(unitText, FaithfulConversion.Vb6NameOf(unitText) ?? "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Vb6Symbols.TryRemove(versionId, out _);
            _logger.LogWarning(ex, "VB6 project symbols could not be built for version {Version}", versionId);
            return null;
        }
    }

    private sealed record ReusableUnit(Guid ScaffoldId, string Routine, string FilesJson);

    /// <summary>The newest package of a sibling routine (same unit, same target) whose unit key matches, if any.</summary>
    private async Task<ReusableUnit?> FindReusableUnitPackageAsync(
        FaithfulConversion.UnitContext unit, Guid specId, string targetStack, string unitKey, CancellationToken ct)
    {
        var siblingSpecIds = unit.Routines.Where(r => r.SpecId is { } id && id != specId).Select(r => r.SpecId!.Value).ToList();
        if (siblingSpecIds.Count == 0) return null;
        var candidates = await _db.Scaffolds.AsNoTracking()
            .Where(s => siblingSpecIds.Contains(s.SpecId) && s.TargetPlatform == targetStack && s.PackageBlobUri != "")
            .OrderByDescending(s => s.GeneratedAt)
            .Select(s => new { s.Id, s.PackageBlobUri, Routine = s.Spec!.Subroutine!.Name })
            .Take(5)
            .ToListAsync(ct);
        foreach (var c in candidates)
        {
            // A package whose latest build failed is not worth copying: this routine is converted afresh instead.
            var lastCompile = await _db.ValidationRuns.AsNoTracking()
                .Where(v => v.ScaffoldId == c.Id && v.Stage == "COMPILE")
                .OrderByDescending(v => v.StartedAt).Select(v => v.Status).FirstOrDefaultAsync(ct);
            if (lastCompile is "FAILED" or "ERRORED") continue;
            try
            {
                using var doc = JsonDocument.Parse(await _blob.GetTextAsync(c.PackageBlobUri, ct));
                if (doc.RootElement.TryGetProperty("unit", out var u) && u.ValueKind == JsonValueKind.Object
                    && u.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String && k.GetString() == unitKey
                    && doc.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                    return new ReusableUnit(c.Id, c.Routine, files.GetRawText());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Sibling package {Scaffold} could not be read for reuse", c.Id);
            }
        }
        return null;
    }

    /// <summary>The routine's code and that of the project routines it calls (see <see cref="CallTreeSource"/>); null on none or on any read problem.</summary>
    private async Task<string?> LoadCallTreeSourceAsync(Subroutine? sub, CancellationToken ct)
    {
        if (sub?.SourceFile is null) return null;
        try
        {
            var versionId = sub.SourceFile.SourceVersionId;
            var rows = await _db.Subroutines.AsNoTracking()
                .Where(s => s.SourceFile!.SourceVersionId == versionId)
                .Select(s => new { s.Name, Path = s.SourceFile!.RelativePath, s.SourceFile.BlobUri, s.LineStart, s.LineEnd, s.CalledSubroutines })
                .ToListAsync(ct);
            static IReadOnlyList<string> Calls(JsonDocument? doc) =>
                doc is { RootElement.ValueKind: JsonValueKind.Array }
                    ? doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                    : Array.Empty<string>();
            var project = rows.Select(r => new CallTreeSource.Routine(r.Name, r.Path, r.LineStart, r.LineEnd, Calls(r.CalledSubroutines))).ToList();
            var root = project.FirstOrDefault(r => r.Name == sub.Name && r.Path == sub.SourceFile.RelativePath);
            if (root is null) return null;
            var blobs = rows.GroupBy(r => r.Path).ToDictionary(g => g.Key, g => g.First().BlobUri);
            var texts = new Dictionary<string, string?>();
            foreach (var (path, uri) in blobs)
                texts[path] = string.IsNullOrEmpty(uri) ? null : await _blob.GetTextAsync(uri, ct);
            return CallTreeSource.Describe(root, project, p => texts.GetValueOrDefault(p));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the call tree of {Routine}; generating without it", sub.Name);
            return null;
        }
    }

    /// <summary>The host workbook's view of a routine plus the current and allowed values of the sheets its module reads; null for ordinary source or on any read problem.</summary>
    private async Task<string?> LoadWorkbookInputsAsync(Subroutine? sub, CancellationToken ct)
    {
        var path = sub?.SourceFile?.RelativePath;
        if (sub is null || path is null || OfficeHostContext.SplitPath(path) is not { } split) return null;
        try
        {
            var doc = await _db.SourceFiles.AsNoTracking()
                .Where(f => f.SourceVersionId == sub.SourceFile!.SourceVersionId && f.RelativePath == split.Document)
                .Select(f => new { f.BlobUri, f.Kind })
                .FirstOrDefaultAsync(ct);
            if (doc is null || doc.Kind != Artefacts.ArtefactKinds.Workbook) return null;
            var bytes = await _blob.GetBytesAsync(doc.BlobUri, ct);
            var surface = WorkbookSurface.Read(bytes, Path.GetFileName(split.Document));
            if (surface.Sheets.Count == 0) return null;
            var module = Path.GetFileNameWithoutExtension(split.ModuleFile);
            var sheets = WorkbookInputs.SheetsOf(surface, module);
            var host = OfficeHostContext.Build(surface, split.ModuleFile, sub.Name);
            var inputs = WorkbookInputs.Describe(bytes, surface, sheets);
            return inputs is null ? host : host + "\n\n" + inputs;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the inputs of {Document}; generating without them", split.Document);
            return null;
        }
    }

    /// <summary>The lookup sheets of the Office document a routine lives in; empty for ordinary source or on any read problem.</summary>
    private async Task<List<DataTable>> LoadDataTablesAsync(Subroutine? sub, CancellationToken ct)
    {
        var path = sub?.SourceFile?.RelativePath;
        if (sub is null || path is null || OfficeHostContext.SplitPath(path) is not { } split) return new();
        try
        {
            var doc = await _db.SourceFiles.AsNoTracking()
                .Where(f => f.SourceVersionId == sub.SourceFile!.SourceVersionId && f.RelativePath == split.Document)
                .Select(f => new { f.BlobUri, f.Kind })
                .FirstOrDefaultAsync(ct);
            if (doc is null || doc.Kind != Artefacts.ArtefactKinds.Workbook) return new();
            return WorkbookTables.Read(await _blob.GetBytesAsync(doc.BlobUri, ct)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the lookup sheets of {Document}; generating without them", split.Document);
            return new();
        }
    }

    private static (string filesJson, int inputTokens, int outputTokens, long latencyMs,
                    int fileCount, int totalLines, int todoCount,
                    string promptTemplateId, string promptTemplateVersion)
        UnpackPayload(object payload)
    {
        var el = JsonSerializer.SerializeToElement(payload);
        var files = el.GetProperty("files");
        var fileCount = files.GetArrayLength();
        var totalLines = 0;
        var todoCount = 0;
        foreach (var f in files.EnumerateArray())
        {
            if (f.TryGetProperty("lineCount", out var lc)) totalLines += lc.GetInt32();
            if (f.TryGetProperty("todoCount", out var tc)) todoCount += tc.GetInt32();
        }
        // Every current provider (Anthropic + Mock) supplies these — the
        // fallback only guards a future provider that forgets to.
        var promptTemplateId = el.TryGetProperty("promptTemplateId", out var pid) && pid.ValueKind == JsonValueKind.String
            ? pid.GetString()!
            : DefaultPromptTemplateId;
        var promptTemplateVersion = el.TryGetProperty("promptTemplateVersion", out var pver) && pver.ValueKind == JsonValueKind.String
            ? pver.GetString()!
            : DefaultPromptTemplateVersion;
        return (
            files.GetRawText(),
            el.GetProperty("inputTokens").GetInt32(),
            el.GetProperty("outputTokens").GetInt32(),
            el.GetProperty("latencyMs").GetInt64(),
            fileCount,
            totalLines,
            todoCount,
            promptTemplateId,
            promptTemplateVersion);
    }
}
