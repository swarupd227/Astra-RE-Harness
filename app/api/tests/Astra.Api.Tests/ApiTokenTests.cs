using Astra.Api.Auth;
using Astra.Api.Persistence.Entities;
using Xunit;

namespace Astra.Api.Tests;

/// <summary>Automation tokens: an Admin issues them, they never act as Admin, they expire and are kept when revoked.</summary>
public class ApiTokenTests
{
    private static readonly IReadOnlyList<Persona> AdminHolds = AuthService.ParsePersonas("admin,engineer,sme,observer");

    [Fact]
    public void A_signed_in_admin_may_issue_a_token_for_the_roles_they_hold() =>
        Assert.Null(ApiTokenService.Refusal("Travel VBA run", AuthService.ParsePersonas("engineer,sme"), AdminHolds, 30, issuerIsTokenOrAnonymous: false));

    [Theory]
    [InlineData("run", "engineer", "engineer,sme", 30, false, "Only an Admin")]
    [InlineData("run", "engineer", "admin,engineer", 30, true, "a token cannot issue tokens")]
    [InlineData("run", "admin,engineer", "admin,engineer", 30, false, "cannot act as Admin")]
    [InlineData("run", "sme", "admin,engineer", 30, false, "personas its issuer holds")]
    [InlineData("", "engineer", "admin,engineer", 30, false, "Give the token a name")]
    [InlineData("run", "", "admin,engineer", 30, false, "at least one persona")]
    [InlineData("run", "engineer", "admin,engineer", 0, false, "1 to 90 days")]
    [InlineData("run", "engineer", "admin,engineer", 91, false, "1 to 90 days")]
    public void A_token_is_refused_when_it_would_widen_access(string name, string personas, string issuerHolds, int days, bool issuerIsToken, string expected) =>
        Assert.Contains(expected, ApiTokenService.Refusal(name, AuthService.ParsePersonas(personas), AuthService.ParsePersonas(issuerHolds), days, issuerIsToken));

    [Fact]
    public void A_token_never_acts_as_admin_even_if_admin_was_stored()
    {
        var user = ApiTokenService.ToUser(new ApiToken { Id = Guid.NewGuid(), Name = "run", Personas = "admin,engineer" });
        Assert.DoesNotContain(Persona.Admin, user.Personas);
        Assert.Equal(Persona.Engineer, AuthService.Resolve(user.Personas, "admin"));
        Assert.StartsWith("token:", user.Username);
        Assert.Contains("automation token", user.DisplayName);
    }

    [Fact]
    public void A_token_is_told_apart_from_a_session_by_its_prefix()
    {
        Assert.True(ApiTokenService.LooksLikeToken("astra_pat_abc"));
        Assert.False(ApiTokenService.LooksLikeToken(SessionTokens.New()));
        Assert.False(ApiTokenService.LooksLikeToken(null));
    }

    [Fact]
    public void Only_the_hash_of_a_token_is_kept()
    {
        var value = ApiTokenService.TokenPrefix + SessionTokens.New();
        var hash = SessionTokens.Hash(value);
        Assert.Equal(64, hash.Length);
        Assert.DoesNotContain(value[ApiTokenService.TokenPrefix.Length..], hash);
    }
}
