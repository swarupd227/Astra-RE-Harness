using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Identity;

namespace Astra.Api.Llm;

/// <summary>
/// The one place that decides how a Claude call leaves the platform. Two routes, switchable at run time from
/// Platform → LLM (both always available):
/// <list type="bullet">
///   <item><b>direct</b> — Anthropic's API at <see cref="AnthropicOptions.BaseUrl"/> with the API key
///   (<c>x-api-key</c>); the model id is sent as the caller wrote it.</item>
///   <item><b>foundry</b> — Claude deployed in Azure AI Foundry, at <c>{FoundryEndpoint}/anthropic/v1/messages</c>,
///   signed in with the API's own Azure identity (managed identity on App Service, the developer's <c>az</c> sign-in
///   locally) — there is no key. The request format is the same; only the model id changes, to the Foundry deployment
///   for that model family (<see cref="ModelFor"/>).</item>
/// </list>
/// Every request builder calls <see cref="Prepare"/>; nothing else sets the address, the credentials or the model.
/// </summary>
public static class AnthropicRoute
{
    public const string Direct = "direct";
    public const string Foundry = "foundry";
    public const string FoundryScope = "https://ai.azure.com/.default";

    public static bool IsFoundry(AnthropicOptions o) => string.Equals(o.Route, Foundry, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a real Claude call can be made on the current route (a key for direct, an endpoint for Foundry).</summary>
    public static bool Ready(AnthropicOptions o) =>
        IsFoundry(o) ? !string.IsNullOrWhiteSpace(o.FoundryEndpoint) : !string.IsNullOrWhiteSpace(o.ApiKey);

    /// <summary>The same question at start-up, from configuration (decides whether the real providers are wired).</summary>
    public static bool Configured(IConfiguration config) =>
        !string.IsNullOrWhiteSpace(config.GetValue<string>("Llm:Anthropic:ApiKey"))
        || (string.Equals(config.GetValue<string>("Llm:Anthropic:Route"), Foundry, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(config.GetValue<string>("Llm:Anthropic:FoundryEndpoint")));

    public static string MessagesUrl(AnthropicOptions o) =>
        IsFoundry(o)
            ? $"{o.FoundryEndpoint.TrimEnd('/')}/anthropic/v1/messages"
            : $"{(string.IsNullOrWhiteSpace(o.BaseUrl) ? "https://api.anthropic.com" : o.BaseUrl.TrimEnd('/'))}/v1/messages";

    /// <summary>Where the current route sends calls, for status screens.</summary>
    public static string Endpoint(AnthropicOptions o) =>
        IsFoundry(o) ? o.FoundryEndpoint.TrimEnd('/') : (string.IsNullOrWhiteSpace(o.BaseUrl) ? "https://api.anthropic.com" : o.BaseUrl.TrimEnd('/'));

    /// <summary>The model id to send: unchanged on the direct route; on Foundry, the deployment for the model's family
    /// (Haiku → the Haiku deployment, Opus → the Opus one if there is one, everything else → Sonnet).</summary>
    public static string ModelFor(AnthropicOptions o, string? model)
    {
        if (!IsFoundry(o)) return model ?? o.Model;
        var m = (model ?? o.Model).ToLowerInvariant();
        if (m.Contains("haiku", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(o.FoundryHaikuDeployment)) return o.FoundryHaikuDeployment;
        if (m.Contains("opus", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(o.FoundryOpusDeployment)) return o.FoundryOpusDeployment!;
        return o.FoundrySonnetDeployment;
    }

    /// <summary>The request body with the model id the current route needs (the body is otherwise sent untouched).</summary>
    public static string RewriteModel(AnthropicOptions o, string bodyJson)
    {
        if (!IsFoundry(o)) return bodyJson;
        var node = JsonNode.Parse(bodyJson);
        if (node is not JsonObject obj) return bodyJson;
        obj["model"] = ModelFor(o, obj["model"]?.GetValue<string>());
        return obj.ToJsonString();
    }

    /// <summary>Address, credentials and model for one Messages API request. Called per attempt (a request cannot be resent).</summary>
    public static HttpRequestMessage Prepare(AnthropicOptions o, string bodyJson, bool acceptJson = true)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, MessagesUrl(o))
        {
            Content = new StringContent(RewriteModel(o, bodyJson), System.Text.Encoding.UTF8, "application/json"),
        };
        Authorize(req, o);
        req.Headers.Add("anthropic-version", o.ApiVersion);
        if (acceptJson) req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    public static void Authorize(HttpRequestMessage req, AnthropicOptions o)
    {
        if (IsFoundry(o))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", FoundryToken());
        else
            req.Headers.Add("x-api-key", o.ApiKey);
    }

    // ── Foundry sign-in ──────────────────────────────────────────────
    private static readonly object TokenLock = new();
    private static AccessToken? _token;
    private static TokenCredential? _credential;

    /// <summary>Replaces how the Foundry token is obtained (tests); null restores the Azure identity.</summary>
    public static Func<string>? TokenSourceOverride { get; set; }

    /// <summary>A bearer token for Foundry from the API's Azure identity, reused until five minutes before it expires.</summary>
    public static string FoundryToken()
    {
        if (TokenSourceOverride is { } fake) return fake();
        lock (TokenLock)
        {
            if (_token is { } t && t.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5)) return t.Token;
            // Managed identity on App Service; the developer's az / Visual Studio sign-in locally. Never interactive.
            _credential ??= new DefaultAzureCredential(new DefaultAzureCredentialOptions
            {
                ExcludeInteractiveBrowserCredential = true,
                ExcludeSharedTokenCacheCredential = true,
            });
            _token = _credential.GetToken(new TokenRequestContext([FoundryScope]), CancellationToken.None);
            return _token.Value.Token;
        }
    }
}
