using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Astra.Api.Runs;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Conversations;

/// <summary>
/// Threads + messages. Scoped (owns an AppDbContext). Every append also
/// publishes the rendered message on the <see cref="RunEventBus"/> under
/// the conversation id, which is what <c>GET /conversations/{id}/stream</c>
/// fans out to open tabs.
/// </summary>
public sealed class ConversationService
{
    public const string GlobalTitle = "Ask Astra";

    private readonly AppDbContext _db;
    private readonly RunEventBus _bus;
    private readonly ILogger<ConversationService> _logger;

    public ConversationService(AppDbContext db, RunEventBus bus, ILogger<ConversationService> logger)
    {
        _db = db;
        _bus = bus;
        _logger = logger;
    }

    // ── Threads ──────────────────────────────────────────────────────────

    public async Task<Conversation> EnsureGlobalAsync(CancellationToken ct)
    {
        var existing = await _db.Conversations.FirstOrDefaultAsync(c => c.Kind == "global", ct);
        if (existing is not null) return existing;

        var now = DateTimeOffset.UtcNow;
        var conv = new Conversation
        {
            Id = Guid.NewGuid(), CorpusId = null, Kind = "global", Title = GlobalTitle,
            CreatedAt = now, UpdatedAt = now,
        };
        _db.Conversations.Add(conv);
        await _db.SaveChangesAsync(ct);
        return conv;
    }

    /// <summary>The programme thread for a corpus, created (with a welcome
    /// post from the Discovery agent) on first touch so existing corpora
    /// get a thread without a migration.</summary>
    public async Task<Conversation> EnsureProgrammeAsync(Guid corpusId, CancellationToken ct)
    {
        // The moment an ingest ends, the Narrator's summary, the UI's thread
        // list and the copilot overview all touch this thread at once. Two
        // concurrent first touches used to create two programme threads and
        // two welcome posts. One gate per corpus in this process, plus the
        // partial unique index on (corpus_id) WHERE kind = 'programme' as
        // the backstop across processes.
        var gate = ProgrammeGates.GetOrAdd(corpusId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var existing = await _db.Conversations
                .FirstOrDefaultAsync(c => c.CorpusId == corpusId && c.Kind == "programme", ct);
            if (existing is not null)
            {
                // A thread created while ingest was still running has no welcome
                // yet (see below) — backfill it the first time routines exist.
                if (existing.MessageCount == 0) await TrySeedWelcomeAsync(existing, ct);
                return existing;
            }

            var corpus = await _db.Corpora.AsNoTracking().FirstOrDefaultAsync(c => c.Id == corpusId, ct)
                ?? throw new InvalidOperationException($"Corpus {corpusId} not found.");

            var now = DateTimeOffset.UtcNow;
            var conv = new Conversation
            {
                Id = Guid.NewGuid(), CorpusId = corpusId, Kind = "programme", Title = corpus.Name,
                CreatedAt = now, UpdatedAt = now,
            };
            _db.Conversations.Add(conv);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Another process won the race: use its thread.
                _db.Entry(conv).State = EntityState.Detached;
                var theirs = await _db.Conversations
                    .FirstOrDefaultAsync(c => c.CorpusId == corpusId && c.Kind == "programme", ct);
                if (theirs is not null) return theirs;
                throw;
            }
            await TrySeedWelcomeAsync(conv, ct);
            return conv;
        }
        finally
        {
            gate.Release();
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> ProgrammeGates = new();

    /// <summary>Post the Discovery agent's welcome once the corpus actually
    /// has routines — a thread touched mid-ingest would otherwise open with
    /// "0 routines (unknown language)" forever.</summary>
    private async Task TrySeedWelcomeAsync(Conversation conv, CancellationToken ct)
    {
        if (conv.CorpusId is not { } cid) return;
        try
        {
            var corpus = await _db.Corpora.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid, ct);
            if (corpus?.LatestVersionId is null) return;
            var (routines, _, _) = await ProgrammeStatsAsync(corpus, ct);
            if (routines == 0) return;
            var welcome = await BuildWelcomeAsync(corpus, ct);
            welcome.ConversationId = conv.Id;
            await AppendAsync(welcome, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not seed the welcome post for corpus {CorpusId}", cid);
        }
    }

    public async Task<IReadOnlyList<ConversationDto>> ListAsync(Guid? corpusId, CancellationToken ct)
    {
        var result = new List<ConversationDto>();
        if (corpusId is { } cid)
        {
            var conv = await EnsureProgrammeAsync(cid, ct);
            result.Add(await RenderAsync(conv, ct));
            return result;
        }

        var global = await EnsureGlobalAsync(ct);
        result.Add(await RenderAsync(global, ct));

        var corpora = await _db.Corpora.AsNoTracking()
            .Where(c => c.LatestVersionId != null)
            .OrderByDescending(c => c.UpdatedAt)
            .ToListAsync(ct);
        // QA / scratch projects (flagged Test, or named like one) stay out of the rail, as they do out of the
        // project list; their thread is still reachable by id or by corpusId.
        foreach (var c in corpora.Where(c => !Artefacts.ProjectSettings.IsTestProject(c.Name, c.SettingsJson)))
        {
            var conv = await EnsureProgrammeAsync(c.Id, ct);
            result.Add(await RenderAsync(conv, ct));
        }
        return result;
    }

    public async Task<Conversation?> FindAsync(Guid id, CancellationToken ct) =>
        await _db.Conversations.FirstOrDefaultAsync(c => c.Id == id, ct);

    public async Task<IReadOnlyList<MessageDto>> MessagesAsync(Guid conversationId, int take, CancellationToken ct)
    {
        var rows = await _db.ConversationMessages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.HiddenAt == null)
            .OrderByDescending(m => m.CreatedAt)
            .Take(take)
            .ToListAsync(ct);
        rows.Reverse();
        return rows.Select(MessageDto.From).ToList();
    }

    public async Task<IReadOnlyList<ConversationMessage>> RecentEntitiesAsync(Guid conversationId, int take, CancellationToken ct)
    {
        var rows = await _db.ConversationMessages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.HiddenAt == null)
            .OrderByDescending(m => m.CreatedAt)
            .Take(take)
            .ToListAsync(ct);
        rows.Reverse();
        return rows;
    }

    public async Task<ConversationDto> RenderAsync(Conversation conv, CancellationToken ct)
    {
        ProgrammeSummaryDto? programme = null;
        if (conv.CorpusId is { } cid)
        {
            var corpus = await _db.Corpora.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid, ct);
            if (corpus is not null)
            {
                var (routines, files, language) = await ProgrammeStatsAsync(corpus, ct);
                programme = new ProgrammeSummaryDto(corpus.Name, await DisplayLanguageAsync(corpus, language, ct), routines, files);
            }
        }
        return new ConversationDto(conv.Id, conv.CorpusId, conv.Kind, conv.RefId, conv.Title, conv.CreatedAt, conv.UpdatedAt,
            conv.LastMessageAt, conv.LastMessagePreview, conv.MessageCount, programme);
    }

    /// <summary>The review thread for one spec (kind "spec", RefId = specId),
    /// created lazily with a welcome from the Spec agent.</summary>
    public async Task<Conversation> EnsureSpecThreadAsync(Guid specId, CancellationToken ct)
    {
        var existing = await _db.Conversations
            .FirstOrDefaultAsync(c => c.Kind == "spec" && c.RefId == specId, ct);
        if (existing is not null) return existing;

        var spec = await _db.Specs.AsNoTracking()
            .Include(s => s.Subroutine).ThenInclude(s => s!.SourceFile)
            .FirstOrDefaultAsync(s => s.Id == specId, ct)
            ?? throw new InvalidOperationException($"Spec {specId} not found.");
        var version = await _db.SourceVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == spec.SourceVersionId, ct);
        // A unit can carry an empty name (a Java member read without one); the intro must still name something.
        var routineName = !string.IsNullOrWhiteSpace(spec.Subroutine?.Name) ? spec.Subroutine!.Name
            : !string.IsNullOrWhiteSpace(spec.Subroutine?.SourceFile?.RelativePath) ? $"the code unit in {spec.Subroutine!.SourceFile!.RelativePath}"
            : "this code unit";

        var now = DateTimeOffset.UtcNow;
        var conv = new Conversation
        {
            Id = Guid.NewGuid(), CorpusId = version?.CorpusId, Kind = "spec", RefId = specId, Title = routineName,
            CreatedAt = now, UpdatedAt = now,
        };
        _db.Conversations.Add(conv);
        await _db.SaveChangesAsync(ct);

        try
        {
            var claimCount = CountClaims(spec.SpecJson.RootElement);
            var state = spec.State switch
            {
                "DRAFT" => "It's a draft — route it for review when the claims look right.",
                "IN_REVIEW" => "It's in review — accept, reject or edit each claim, then sign.",
                "SIGNED" => "It's signed and authoritative.",
                _ => $"It's {spec.State}.",
            };
            await AppendAsync(new ConversationMessage
            {
                ConversationId = conv.Id,
                Role = "agent",
                Agent = "spec",
                AuthorDisplay = "Spec",
                Markdown = $"This is the review thread for `{routineName}` — {claimCount} claims drafted from `{spec.Subroutine?.SourceFile?.RelativePath}` " +
                           $"lines {spec.Subroutine?.LineStart}–{spec.Subroutine?.LineEnd}. {state}\n\n" +
                           "Ask me to explain any claim, or tell me what to accept, reject or change.",
                SuggestionsJson = ConversationJson.Serialize(new[]
                {
                    new SuggestionDto("Explain the claims", $"Explain the claims in the spec for {routineName} in plain language"),
                    new SuggestionDto("Which claims are risky?", $"Which claims in the spec for {routineName} are risky or uncertain, and why?"),
                    new SuggestionDto("Accept all except…", $"Accept every claim in the spec for {routineName} except "),
                    new SuggestionDto("Show the source", $"Show me the source of {routineName}"),
                }),
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not seed the spec thread welcome for {SpecId}", specId);
        }
        return conv;
    }

    /// <summary>The claims of a spec: every object with an id in its top-level lists (inputs and outputs are not claims).</summary>
    internal static int CountClaims(System.Text.Json.JsonElement root)
    {
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return 0;
        var n = 0;
        foreach (var p in root.EnumerateObject())
        {
            if (p.Value.ValueKind != System.Text.Json.JsonValueKind.Array || p.Name is "inputs" or "outputs") continue;
            foreach (var item in p.Value.EnumerateArray())
                if (item.ValueKind == System.Text.Json.JsonValueKind.Object && item.TryGetProperty("id", out _)) n++;
        }
        return n;
    }

    // ── Messages ─────────────────────────────────────────────────────────

    /// <summary>Persist a turn, bump the thread's preview, fan it out live.</summary>
    public async Task<MessageDto> AppendAsync(ConversationMessage message, CancellationToken ct)
    {
        if (message.Id == Guid.Empty) message.Id = Guid.NewGuid();
        if (message.CreatedAt == default) message.CreatedAt = DateTimeOffset.UtcNow;

        _db.ConversationMessages.Add(message);
        var conv = await _db.Conversations.FirstOrDefaultAsync(c => c.Id == message.ConversationId, ct);
        if (conv is not null)
        {
            conv.LastMessageAt = message.CreatedAt;
            conv.LastMessagePreview = Preview(message);
            conv.MessageCount += 1;
            conv.UpdatedAt = message.CreatedAt;
        }
        await _db.SaveChangesAsync(ct);

        var dto = MessageDto.From(message);
        PublishLive(dto);
        return dto;
    }

    /// <summary>Update an existing turn in place (used when a paused turn
    /// resolves: pending action → confirmed/declined, final markdown).</summary>
    public async Task<MessageDto> UpdateAsync(ConversationMessage message, CancellationToken ct)
    {
        _db.ConversationMessages.Update(message);
        var conv = await _db.Conversations.FirstOrDefaultAsync(c => c.Id == message.ConversationId, ct);
        if (conv is not null)
        {
            conv.LastMessagePreview = Preview(message);
            conv.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        var dto = MessageDto.From(message);
        PublishLive(dto);
        return dto;
    }

    public async Task<ConversationMessage?> FindMessageAsync(Guid id, CancellationToken ct) =>
        await _db.ConversationMessages.FirstOrDefaultAsync(m => m.Id == id, ct);

    private void PublishLive(MessageDto dto) =>
        _bus.Publish(dto.ConversationId, dto.Agent ?? dto.Role, "", "message", dto, Preview(dto.Markdown));

    private static string Preview(ConversationMessage m) => Preview(m.Markdown);

    private static string Preview(string markdown)
    {
        var flat = markdown.Replace("\r", "").Replace("\n", " ").Replace("**", "").Replace("`", "").Trim();
        return flat.Length <= 200 ? flat : flat[..200] + "…";
    }

    // ── Programme facts ──────────────────────────────────────────────────

    public async Task<(int Routines, int Files, string? Language)> ProgrammeStatsAsync(Corpus corpus, CancellationToken ct)
    {
        if (corpus.LatestVersionId is not { } vid) return (0, corpus.FileCount, null);
        var files = await _db.SourceFiles.AsNoTracking().CountAsync(f => f.SourceVersionId == vid && f.Kind == "code", ct);
        var byLanguage = await (
            from s in _db.Subroutines.AsNoTracking()
            join f in _db.SourceFiles.AsNoTracking() on s.SourceFileId equals f.Id
            where f.SourceVersionId == vid
            group s by s.SourceLanguage into g
            select new { Language = g.Key, Count = g.Count() }).ToListAsync(ct);
        var routines = byLanguage.Sum(x => x.Count);
        var language = byLanguage.OrderByDescending(x => x.Count).FirstOrDefault()?.Language;
        return (routines, files, language);
    }

    public async Task<FunnelCounts> FunnelAsync(Corpus corpus, CancellationToken ct)
    {
        if (corpus.LatestVersionId is not { } vid) return FunnelCounts.Empty;
        var rows = await (
            from s in _db.Subroutines.AsNoTracking()
            join f in _db.SourceFiles.AsNoTracking() on s.SourceFileId equals f.Id
            where f.SourceVersionId == vid
            group s by s.State into g
            select new { State = g.Key, Count = g.Count() }).ToListAsync(ct);
        return FunnelCounts.FromStates(rows.Select(r => (r.State, r.Count)));
    }

    private async Task<ConversationMessage> BuildWelcomeAsync(Corpus corpus, CancellationToken ct)
    {
        var (routines, files, language) = await ProgrammeStatsAsync(corpus, ct);
        var funnel = await FunnelAsync(corpus, ct);
        var lang = LanguageLabel(await DisplayLanguageAsync(corpus, language, ct));

        var lines = new List<string>
        {
            $"I've parsed **{corpus.Name}** — {routines:N0} code units across {files:N0} files ({lang}).",
        };
        if (funnel.Signed + funnel.Scaffolded + funnel.Committed > 0)
            lines.Add($"So far: {funnel.Signed:N0} signed, {funnel.Scaffolded:N0} built, {funnel.Committed:N0} committed; {funnel.Parsed:N0} code units haven't been looked at yet.");
        else
            lines.Add("Nothing has been specified yet.");
        lines.Add("Want me to survey the patterns first, or shall we start with the riskiest code units?");

        var suggestions = new List<SuggestionDto>
        {
            new("Survey the patterns", $"Survey the patterns in {corpus.Name}"),
            new("What's the status?", $"What's the status of {corpus.Name}?"),
            new("Riskiest code units", $"Which code units in {corpus.Name} are the riskiest to migrate and why?"),
            new("Search code units", "Find code units named "),
        };
        var artifact = new ArtifactDto("funnel", corpus.Id.ToString(), ConversationJson.ToElement(new
        {
            corpusName = corpus.Name,
            sourceLanguage = language,
            counts = funnel,
        }));

        return new ConversationMessage
        {
            Role = "agent",
            Agent = "discovery",
            AuthorDisplay = "Discovery",
            Markdown = string.Join("\n\n", lines),
            ArtifactsJson = ConversationJson.Serialize(new[] { artifact }),
            SuggestionsJson = ConversationJson.Serialize(suggestions),
        };
    }

    public static string LanguageLabel(string? schemaId) => schemaId switch
    {
        null or "" => "unknown language",
        "fortran-f77" => "Fortran 77",
        "cpp" => "C++",
        "delphi" => "Delphi",
        "cobol" => "COBOL",
        "vb6" => "VB6",
        "vbnet" => "VB.NET",
        "unibasic" => "UniBasic",
        "abl" => "Progress ABL",
        "java" => "Java",
        "csharp" => "C#",
        "vba" => "VBA",
        "php" => "PHP",
        _ => schemaId,
    };

    /// <summary>A file inside an Office document: "Rating.xlsm/Module1.bas", "Report.docm/ThisDocument.cls".</summary>
    internal static readonly System.Text.RegularExpressions.Regex OfficeMember = new(
        @"\.(xls[mbx]?|xlam|docm?|dotm|pptm?|accdb|mdb)/",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The language to <em>show</em> for a project: VBA is read with the VB6 grammar ("vb6"), and what tells it apart
    /// is that it lives inside an Office document — so "vb6" with a file under one reads "vba", as the project list
    /// says. Display only: stats, assessment targets and prompt routing keep the grammar id.
    /// </summary>
    public async Task<string?> DisplayLanguageAsync(Corpus corpus, string? language, CancellationToken ct)
    {
        if (language != "vb6" || corpus.LatestVersionId is not { } vid) return language;
        var candidates = await _db.SourceFiles.AsNoTracking()
            .Where(f => f.SourceVersionId == vid
                && (f.RelativePath.Contains(".xls") || f.RelativePath.Contains(".doc") || f.RelativePath.Contains(".dot")
                    || f.RelativePath.Contains(".ppt") || f.RelativePath.Contains(".accdb/") || f.RelativePath.Contains(".mdb/")))
            .Select(f => f.RelativePath).Take(50).ToListAsync(ct);
        return candidates.Any(p => OfficeMember.IsMatch(p)) ? "vba" : language;
    }
}
