using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Auth;

/// <summary>
/// Automation tokens (password mode): an Admin who is signed in issues one so a script or agent can call the API
/// without a password. Rules, all enforced here:
/// <list type="bullet">
///   <item>The value (<c>astra_pat_…</c>) is shown once; only its SHA-256 and a short prefix are kept.</item>
///   <item>It acts only as the personas it was given, which must be ones the issuing Admin holds, and never Admin —
///   so a token cannot change the LLM route or key, add users or issue further tokens.</item>
///   <item>It expires (1–90 days) and can be revoked; a revoked token is kept, never deleted.</item>
///   <item>Its last use is recorded (at most once a minute); issuing and revoking are audited, and every action taken
///   with it is audited under the token's name like any signed-in user's.</item>
/// </list>
/// </summary>
public sealed class ApiTokenService
{
    public const string TokenPrefix = "astra_pat_";
    public const int MaxDays = 90;
    public const int MaxActive = 20;

    private readonly AppDbContext _db;

    public ApiTokenService(AppDbContext db) => _db = db;

    public static bool LooksLikeToken(string? token) => token?.StartsWith(TokenPrefix, StringComparison.Ordinal) == true;

    public sealed record Issued(ApiToken Token, string Value);

    /// <summary>Why a token may not be issued, or null when it may. <paramref name="issuerHeld"/> are the issuer's personas.</summary>
    public static string? Refusal(string? name, IReadOnlyList<Persona> requested, IReadOnlyList<Persona> issuerHeld, int days, bool issuerIsTokenOrAnonymous)
    {
        if (issuerIsTokenOrAnonymous) return "Only an Admin who is signed in with a password can issue tokens (a token cannot issue tokens).";
        if (!issuerHeld.Contains(Persona.Admin)) return "Only an Admin issues automation tokens.";
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100) return "Give the token a name of up to 100 characters, e.g. 'Travel VBA run'.";
        if (requested.Count == 0) return "Give the token at least one persona (engineer, sme or observer).";
        if (requested.Contains(Persona.Admin)) return "A token cannot act as Admin: automation does not change the platform's settings, users or tokens.";
        if (requested.Any(p => !issuerHeld.Contains(p))) return "A token can only have personas its issuer holds.";
        if (days is < 1 or > MaxDays) return $"A token lasts 1 to {MaxDays} days.";
        return null;
    }

    public async Task<(Issued? Issued, string? Error)> IssueAsync(SignedInUser? issuer, string? name, string? personas, int days, CancellationToken ct)
    {
        var requested = AuthService.ParsePersonas(personas);
        var isToken = issuer is null || issuer.Username.StartsWith("token:", StringComparison.Ordinal);
        if (Refusal(name, requested, issuer?.Personas ?? [], days, isToken) is { } refusal) return (null, refusal);
        var now = DateTimeOffset.UtcNow;
        if (await _db.ApiTokens.CountAsync(t => t.RevokedAt == null && t.ExpiresAt > now, ct) >= MaxActive)
            return (null, $"There are already {MaxActive} active tokens; revoke one first.");

        var value = TokenPrefix + SessionTokens.New();
        var token = new ApiToken
        {
            Id = Guid.NewGuid(),
            Name = name!.Trim(),
            Prefix = value[..(TokenPrefix.Length + 6)],
            TokenHash = SessionTokens.Hash(value),
            Personas = string.Join(',', requested.Select(p => p.ToString().ToLowerInvariant())),
            CreatedByUserId = issuer!.Id,
            CreatedBy = issuer.DisplayName,
            CreatedAt = now,
            ExpiresAt = now.AddDays(days),
        };
        _db.ApiTokens.Add(token);
        await _db.SaveChangesAsync(ct);
        return (new Issued(token, value), null);
    }

    public async Task<IReadOnlyList<ApiToken>> ListAsync(CancellationToken ct) =>
        await _db.ApiTokens.AsNoTracking().OrderByDescending(t => t.CreatedAt).ToListAsync(ct);

    public async Task<ApiToken?> RevokeAsync(Guid id, string by, CancellationToken ct)
    {
        var t = await _db.ApiTokens.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (t is null) return null;
        if (t.RevokedAt is null)
        {
            t.RevokedAt = DateTimeOffset.UtcNow;
            t.RevokedBy = by;
            await _db.SaveChangesAsync(ct);
        }
        return t;
    }

    /// <summary>The token's identity when it is valid (not expired, not revoked); null otherwise. Notes its use.</summary>
    public async Task<SignedInUser?> ValidateAsync(string token, CancellationToken ct)
    {
        var hash = SessionTokens.Hash(token);
        var now = DateTimeOffset.UtcNow;
        var t = await _db.ApiTokens.AsNoTracking()
            .FirstOrDefaultAsync(x => x.TokenHash == hash && x.RevokedAt == null && x.ExpiresAt > now, ct);
        if (t is null) return null;
        if (t.LastUsedAt is null || t.LastUsedAt < now.AddMinutes(-1))
            await _db.ApiTokens.Where(x => x.Id == t.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastUsedAt, now), ct);
        return ToUser(t);
    }

    /// <summary>The identity a token acts as: never Admin, whatever was stored.</summary>
    public static SignedInUser ToUser(ApiToken t) =>
        new(t.Id, $"token:{t.Name}", $"{t.Name} (automation token)",
            AuthService.ParsePersonas(t.Personas).Where(p => p != Persona.Admin).ToList());
}
