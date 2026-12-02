using Astra.Api.Artefacts;
using Astra.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Endpoints;

public static class CorpusEndpoints
{
    public static IEndpointRouteBuilder MapCorpusEndpoints(this IEndpointRouteBuilder app)
    {
        var grp = app.MapGroup("/api/v1/corpora");

        grp.MapGet("", async (AppDbContext db, CancellationToken ct) =>
        {
            // Phase 10.1.b.2 — surface the corpus's dominant source
            // language so the Projects list can colour-code without
            // regex-matching the corpus name. Aggregate is computed
            // over the LATEST SourceVersion only (a re-ingest that
            // dropped legacy Fortran files shouldn't keep the corpus
            // tagged Fortran). Most-common-language wins; null on
            // ties or when the corpus has no parsed subroutines yet.
            var corpora = await db.Corpora
                .OrderByDescending(c => c.UpdatedAt)
                .Select(c => new
                {
                    c.Id,
                    c.Name,
                    c.SourceType,
                    c.State,
                    c.FileCount,
                    c.TotalLoc,
                    c.UpdatedAt,
                    c.SettingsJson,
                    LatestVersionId = c.Versions
                        .OrderByDescending(v => v.IngestedAt)
                        .Select(v => (Guid?)v.Id)
                        .FirstOrDefault(),
                })
                .ToListAsync(ct);

            var latestVersionIds = corpora
                .Where(c => c.LatestVersionId.HasValue)
                .Select(c => c.LatestVersionId!.Value)
                .ToList();

            var langCounts = latestVersionIds.Count == 0
                ? new List<LangCount>()
                : await db.Subroutines
                    .Where(s => latestVersionIds.Contains(s.SourceFile!.SourceVersionId))
                    .GroupBy(s => new { Vid = s.SourceFile!.SourceVersionId, s.SourceLanguage })
                    .Select(g => new LangCount(g.Key.Vid, g.Key.SourceLanguage, g.Count()))
                    .ToListAsync(ct);

            // VBA is read with the VB6 grammar, so its language id is "vb6"; what tells them apart is that VBA lives
            // inside an Office document (paths like "Book.xlsm/Module1.bas"). The UI says "VBA" for those.
            var officeVersionIds = latestVersionIds.Count == 0
                ? new HashSet<Guid>()
                : (await db.SourceFiles.AsNoTracking()
                    .Where(f => latestVersionIds.Contains(f.SourceVersionId)
                        && (f.RelativePath.Contains(".xlsm/") || f.RelativePath.Contains(".xls/") || f.RelativePath.Contains(".xlsx/")
                            || f.RelativePath.Contains(".xlsb/") || f.RelativePath.Contains(".xlam/") || f.RelativePath.Contains(".docm/")
                            || f.RelativePath.Contains(".doc/") || f.RelativePath.Contains(".dotm/") || f.RelativePath.Contains(".pptm/")
                            || f.RelativePath.Contains(".ppt/") || f.RelativePath.Contains(".accdb/") || f.RelativePath.Contains(".mdb/")))
                    .Select(f => f.SourceVersionId).Distinct().ToListAsync(ct)).ToHashSet();
            // Per-version: pick the language with the strict-majority
            // count. Ties resolve to null so the UI can render a
            // neutral pill instead of arbitrarily picking one branch.
            var langByVersion = langCounts
                .GroupBy(x => x.VersionId)
                .ToDictionary(
                    g => g.Key,
                    g =>
                    {
                        var max = g.Max(x => x.Count);
                        var leaders = g.Where(x => x.Count == max).ToList();
                        return leaders.Count == 1 ? leaders[0].SourceLanguage : null;
                    });

            var rows = corpora.Select(c =>
            {
                string? lang = null;
                if (c.LatestVersionId.HasValue
                    && langByVersion.TryGetValue(c.LatestVersionId.Value, out var picked))
                {
                    lang = picked;
                }
                return new CorpusListItem(
                    c.Id,
                    c.Name,
                    c.SourceType,
                    c.State,
                    c.FileCount,
                    c.TotalLoc,
                    lang,
                    c.UpdatedAt,
                    c.LatestVersionId.HasValue && officeVersionIds.Contains(c.LatestVersionId.Value),
                    ProjectSettings.Parse(c.SettingsJson).Test);
            }).ToList();

            return Results.Ok(new { data = rows });
        });

        grp.MapGet("{id:guid}", async (Guid id, AppDbContext db, CancellationToken ct) =>
        {
            var corpus = await db.Corpora
                .Include(c => c.Versions)
                    .ThenInclude(v => v.Files)
                        .ThenInclude(f => f.Subroutines)
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id, ct);
            if (corpus is null) return Results.NotFound(new { error = new { code = "corpus.not_found" } });

            var latest = corpus.Versions.OrderByDescending(v => v.IngestedAt).FirstOrDefault();

            // Phase C UX polish: surface re-sync lineage on each subroutine.
            // A subroutine "carried forward" iff a Spec row exists with
            // SubroutineId pointing at it AND PreviousSpecId is non-null.
            var subroutineIds = latest?.Files.SelectMany(f => f.Subroutines).Select(s => s.Id).ToList()
                                ?? new List<Guid>();
            var carriedMap = subroutineIds.Count == 0
                ? new Dictionary<Guid, Guid>()
                : await db.Specs.AsNoTracking()
                    .Where(s => subroutineIds.Contains(s.SubroutineId) && s.PreviousSpecId != null)
                    .ToDictionaryAsync(s => s.SubroutineId, s => s.PreviousSpecId!.Value, ct);

            return Results.Ok(new
            {
                id = corpus.Id,
                name = corpus.Name,
                sourceType = corpus.SourceType,
                state = corpus.State,
                fileCount = corpus.FileCount,
                totalLoc = corpus.TotalLoc,
                createdAt = corpus.CreatedAt,
                updatedAt = corpus.UpdatedAt,
                settings = ProjectSettings.Parse(corpus.SettingsJson),
                latestVersion = latest is null ? null : new
                {
                    id = latest.Id,
                    ingestedAt = latest.IngestedAt,
                    files = latest.Files.OrderBy(f => f.RelativePath).Select(f => new
                    {
                        id = f.Id,
                        relativePath = f.RelativePath,
                        kind = f.Kind,
                        lineCount = f.LineCount,
                        fileHash = f.FileHash,
                        subroutines = f.Subroutines.OrderBy(s => s.LineStart).Select(s => new
                        {
                            id = s.Id,
                            name = s.Name,
                            // Signature and language let the page say what kind of code unit this is (method, page, macro …).
                            signature = s.Signature,
                            sourceLanguage = s.SourceLanguage,
                            // Java units of one file can share a name (an abstract `withdraw` in Account, its body in
                            // Bank): the type that declares them tells them apart (backlog E8).
                            enclosingType = EnclosingType(s),
                            lineStart = s.LineStart,
                            lineEnd = s.LineEnd,
                            state = s.State,
                            carriedForward = carriedMap.ContainsKey(s.Id),
                            previousSpecId = carriedMap.TryGetValue(s.Id, out var prev) ? prev : (Guid?)null,
                        }),
                    }),
                },
            });
        });

        return app;
    }

    /// <summary>
    /// The type a Java unit is declared in. The Java parser records it as the unit's first "common block" reference
    /// (that column holds COMMON blocks for Fortran, so only Java reads it this way). Null for anything else.
    /// </summary>
    internal static string? EnclosingType(Astra.Api.Persistence.Entities.Subroutine s)
    {
        if (!string.Equals(s.SourceLanguage, "java", StringComparison.OrdinalIgnoreCase)) return null;
        var root = s.CommonBlockRefs?.RootElement;
        if (root is not { ValueKind: System.Text.Json.JsonValueKind.Array } arr || arr.GetArrayLength() == 0) return null;
        var first = arr[0];
        return first.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(first.GetString())
            ? first.GetString()
            : null;
    }

    private sealed record CorpusListItem(
        Guid Id,
        string Name,
        string SourceType,
        string State,
        int FileCount,
        int TotalLoc,
        string? SourceLanguage,
        DateTimeOffset UpdatedAt,
        bool OfficeVba,
        bool IsTest);

    private sealed record LangCount(Guid VersionId, string SourceLanguage, int Count);
}
