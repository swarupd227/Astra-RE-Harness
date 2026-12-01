namespace Astra.Api.Persistence.Entities;

/// <summary>
/// A person who signs in to the platform (password mode). Only a salted PBKDF2 hash of the password is kept; the
/// personas list says which roles the user may act as (the persona switcher stays within it).
/// </summary>
public sealed class AppUser
{
    public Guid Id { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>Comma-separated personas the user may act as, e.g. "admin,engineer,sme,observer".</summary>
    public string Personas { get; set; } = "observer";
    public string PasswordHash { get; set; } = "";
    public int FailedAttempts { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// An automation token an Admin issues so a script or agent can call the API in password mode without a password.
/// Only the SHA-256 of the token is stored; its value is shown once, at creation. It acts only as the personas it was
/// given (never Admin), expires, and can be revoked (kept, never deleted).
/// </summary>
public sealed class ApiToken
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>The first characters of the token, so a person can tell tokens apart without the secret.</summary>
    public string Prefix { get; set; } = "";
    public string TokenHash { get; set; } = "";
    /// <summary>Comma-separated personas the token may act as, e.g. "engineer,sme".</summary>
    public string Personas { get; set; } = "observer";
    public Guid CreatedByUserId { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }
}

/// <summary>A signed-in session. Only the SHA-256 of the bearer token is stored.</summary>
public sealed class AppSession
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
