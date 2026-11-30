using System.Diagnostics;
using System.Text.Json;
using Astra.Api.Audit;
using Astra.Api.Auth;
using Astra.Api.Llm;
using Astra.Api.Persistence;
using Astra.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Serilog;

namespace Astra.Api.Endpoints;

/// <summary>
/// Task #178 — LLM key management from the UI.
///
///   GET    /api/v1/settings/llm        → provider status (key always masked)
///   PUT    /api/v1/settings/llm/key    (admin) → store key, apply live
///   DELETE /api/v1/settings/llm/key    (admin) → drop override, revert to env
///   POST   /api/v1/settings/llm/test   (admin) → live call on the current route
///   PUT    /api/v1/settings/llm/route  (admin) → direct Anthropic or Azure AI Foundry, applied live
///
/// Two routes to Claude (<see cref="AnthropicRoute"/>), both always available: <c>direct</c> (Anthropic's API with the
/// key) and <c>foundry</c> (Claude deployed in Azure AI Foundry, signed in with the API's managed identity — no key).
/// The chosen route is stored in platform_configs ("llm.anthropic.route") and applied to the same shared options, so
/// switching either way takes effect on the next call. The key stays stored while Foundry is in use.
///
/// The key set here is stored in platform_configs (key "llm.anthropic.apiKey")
/// and applied to the process-wide <see cref="AnthropicOptions"/> instance,
/// which every Anthropic consumer captured at construction — so a key change
/// takes effect immediately, without a restart, whenever the API booted with
/// the anthropic provider. If the API booted in mock fallback (no key at
/// startup), provider singletons are already bound to mock and a restart is
/// required; the status endpoint reports that honestly instead of pretending.
///
/// The key value itself is never returned by any endpoint and never logged.
/// </summary>
public static class LlmSettingsEndpoints
{
    private const string ConfigKey = "llm.anthropic.apiKey";
    private const string RouteConfigKey = "llm.anthropic.route";

    // ── startup: apply a previously stored key ───────────────────────
    public static async Task ApplyStoredLlmKeyAsync(WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!await db.Database.CanConnectAsync()) return;
        await ApplyStoredRouteAsync(app, db);

        string? key = null;
        try
        {
            var row = await db.PlatformConfigs.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Key == ConfigKey);
            if (row is null) return;
            key = ParseKeyJson(row.ValueJson);
        }
        catch (Exception ex)
        {
            // Table missing on a pre-bootstrap DB, malformed JSON, … — the
            // env key still works, so warn and carry on.
            Log.Warning(ex, "Could not load stored LLM key override; using environment key.");
            return;
        }
        if (string.IsNullOrWhiteSpace(key)) return;

        var opts = app.Services.GetRequiredService<IOptions<AnthropicOptions>>().Value;
        opts.ApiKey = key;
        app.Services.GetRequiredService<LlmKeyState>().OverrideActive = true;
        Log.Information("LLM API key override loaded from platform config (source=database).");
    }

    /// <summary>The route chosen in Platform → LLM (direct or Foundry), applied over the configured one at start-up.</summary>
    private static async Task ApplyStoredRouteAsync(WebApplication app, AppDbContext db)
    {
        try
        {
            var row = await db.PlatformConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Key == RouteConfigKey);
            if (row is null) return;
            using var doc = JsonDocument.Parse(row.ValueJson);
            var opts = app.Services.GetRequiredService<IOptions<AnthropicOptions>>().Value;
            if (doc.RootElement.TryGetProperty("route", out var r) && r.GetString() is { } route
                && (route == AnthropicRoute.Direct || route == AnthropicRoute.Foundry))
                opts.Route = route;
            if (doc.RootElement.TryGetProperty("foundryEndpoint", out var e) && e.GetString() is { Length: > 0 } endpoint)
                opts.FoundryEndpoint = endpoint;
            Log.Information("LLM route loaded from platform config: {Route} ({Endpoint}).", opts.Route, AnthropicRoute.Endpoint(opts));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not load the stored LLM route; using the configured one.");
        }
    }

    /// <summary>Why a route change is refused, or null when it is valid.</summary>
    internal static string? RouteRefusal(string route, string? foundryEndpoint)
    {
        if (route != AnthropicRoute.Direct && route != AnthropicRoute.Foundry)
            return "The route must be direct (Anthropic API key) or foundry (Azure AI Foundry).";
        if (route == AnthropicRoute.Foundry)
        {
            if (string.IsNullOrWhiteSpace(foundryEndpoint))
                return "Give the Foundry resource's endpoint, e.g. https://my-resource.services.ai.azure.com.";
            if (!Uri.TryCreate(foundryEndpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || !(uri.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase)
                     || uri.Host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase)
                     || uri.Host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase))
                || uri.AbsolutePath.Trim('/').Length > 0)
                return "The Foundry endpoint must be the resource's https address with no path, e.g. https://my-resource.services.ai.azure.com.";
        }
        return null;
    }

    // ── endpoints ────────────────────────────────────────────────────
    public static IEndpointRouteBuilder MapLlmSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/settings/llm", (
            IOptions<AnthropicOptions> opts,
            LlmKeyState state,
            ILlmProvider provider,
            IConfiguration config,
            AnthropicRateLimiter limiter) =>
        {
            return Results.Ok(BuildStatus(opts.Value, state, provider, config, limiter));
        });

        // Every model in use and where: what each job is configured to call, and what was actually called (last N days,
        // from the llm_calls ledger — the same rows the cost figures come from).
        app.MapGet("/api/v1/settings/llm/models", async (int? days, AppDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var window = Math.Clamp(days ?? 30, 1, 365);
            var since = DateTimeOffset.UtcNow.AddDays(-window);
            var anthropic = config.GetSection("Llm:Anthropic").Get<AnthropicOptions>() ?? new AnthropicOptions();
            var docs = config.GetSection("Docs:Generator").Get<Astra.Api.Docs.DocsOptions>() ?? new Astra.Api.Docs.DocsOptions();
            var survey = config.GetSection("Llm:Survey").Get<Astra.Api.Llm.PatternAnalysis.SurveyOptions>()
                         ?? new Astra.Api.Llm.PatternAnalysis.SurveyOptions();
            var knowledge = config.GetSection("Knowledge").Get<Astra.Api.Knowledge.KnowledgeOptions>()
                            ?? new Astra.Api.Knowledge.KnowledgeOptions();
            var configured = new[]
            {
                new { purpose = "Conversation, spec extraction, code generation", model = anthropic.Model },
                new { purpose = "Pattern analysis survey", model = survey.Model },
                new { purpose = "Pattern analysis (trivial routines)", model = config.GetValue<string>("Llm:Anthropic:TrivialModel") ?? "claude-haiku-4-5-20251001" },
                new { purpose = "Documents (standard tier)", model = docs.SonnetModel },
                new { purpose = "Documents (headline tier)", model = docs.OpusModel },
                new { purpose = "Knowledge capture (writer)", model = string.IsNullOrWhiteSpace(knowledge.WriterModel) ? docs.SonnetModel : knowledge.WriterModel! },
                new { purpose = "Knowledge capture (evidence check)", model = knowledge.SupportModel },
            };

            var raw = await db.LlmCalls.AsNoTracking()
                .Where(c => c.CalledAt >= since && c.Provider != "mock")
                .GroupBy(c => new { c.Model, c.PromptTemplateId })
                .Select(g => new
                {
                    g.Key.Model,
                    g.Key.PromptTemplateId,
                    Calls = g.Count(),
                    Failures = g.Count(c => c.Status == "failure"),
                    Cost = g.Sum(c => c.CostUsd),
                    Last = g.Max(c => c.CalledAt),
                })
                .ToListAsync(ct);
            var used = raw
                .GroupBy(r => new { r.Model, Purpose = ModelUse.PurposeOf(r.PromptTemplateId) })
                .Select(g => new
                {
                    model = g.Key.Model,
                    purpose = g.Key.Purpose,
                    calls = g.Sum(r => r.Calls),
                    failures = g.Sum(r => r.Failures),
                    costUsd = Math.Round(g.Sum(r => r.Cost), 2),
                    lastUsedAt = g.Max(r => r.Last),
                    prompts = g.Select(r => r.PromptTemplateId).Distinct().OrderBy(x => x).Take(12).ToArray(),
                })
                .OrderByDescending(x => x.calls)
                .ToList();
            return Results.Ok(new { days = window, configured, used });
        });

        // Direct Anthropic (key) or Azure AI Foundry (managed identity): switchable either way, live.
        app.MapPut("/api/v1/settings/llm/route", async (
            LlmRouteRequest body,
            AppDbContext db,
            IOptions<AnthropicOptions> opts,
            LlmKeyState state,
            ILlmProvider provider,
            IConfiguration config,
            AnthropicRateLimiter limiter,
            DevPersonaContext actor,
            IAuditLogger audit,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (actor.Persona != Persona.Admin) return Forbid();
            var route = (body.Route ?? "").Trim().ToLowerInvariant();
            var endpoint = route == AnthropicRoute.Foundry
                ? (string.IsNullOrWhiteSpace(body.FoundryEndpoint) ? opts.Value.FoundryEndpoint : body.FoundryEndpoint.Trim().TrimEnd('/'))
                : opts.Value.FoundryEndpoint;
            if (RouteRefusal(route, endpoint) is { } refusal) return BadRequest("llm_route.invalid", refusal);

            var row = await db.PlatformConfigs.FirstOrDefaultAsync(c => c.Key == RouteConfigKey, ct);
            if (row is null)
            {
                row = new PlatformConfig { Key = RouteConfigKey };
                db.PlatformConfigs.Add(row);
            }
            row.ValueJson = JsonSerializer.Serialize(new { route, foundryEndpoint = endpoint });
            row.UpdatedAt = DateTimeOffset.UtcNow;
            row.UpdatedByDisplay = actor.DisplayName;
            await db.SaveChangesAsync(ct);

            var previous = opts.Value.Route;
            opts.Value.Route = route;
            opts.Value.FoundryEndpoint = endpoint ?? "";
            limiter.ClearAuthFailure();
            Log.Information("LLM route set to {Route} ({Endpoint}) by {Actor}.", route, AnthropicRoute.Endpoint(opts.Value), actor.DisplayName);
            await audit.LogAsync("llm.route_set", "platform_config", null, actor,
                new { from = previous, to = route, endpoint = AnthropicRoute.Endpoint(opts.Value) }, http, ct);
            return Results.Ok(BuildStatus(opts.Value, state, provider, config, limiter));
        });

        app.MapPut("/api/v1/settings/llm/key", async (
            LlmKeyRequest body,
            AppDbContext db,
            IOptions<AnthropicOptions> opts,
            LlmKeyState state,
            ILlmProvider provider,
            IConfiguration config,
            AnthropicRateLimiter limiter,
            DevPersonaContext actor,
            IAuditLogger audit,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (actor.Persona != Persona.Admin) return Forbid();

            var key = (body.ApiKey ?? "").Trim();
            if (key.Length == 0)
                return BadRequest("llm_key.empty", "API key is required.");
            if (key.Any(char.IsWhiteSpace))
                return BadRequest("llm_key.invalid", "API key must not contain whitespace.");
            if (!key.StartsWith("sk-ant-", StringComparison.Ordinal) || key.Length < 30)
                return BadRequest("llm_key.invalid",
                    "That does not look like an Anthropic API key (expected to start with sk-ant-).");
            // One key only: a value holding two keys (joined by a comma, say) reaches Anthropic as the x-api-key
            // header sent twice with different values, which it rejects with 401 on every call.
            if (!System.Text.RegularExpressions.Regex.IsMatch(key, "^sk-ant-[A-Za-z0-9_-]+$") || key.IndexOf("sk-ant-", 7, StringComparison.Ordinal) >= 0)
                return BadRequest("llm_key.invalid",
                    "Paste exactly one Anthropic API key: letters, digits, '-' and '_' only, with no comma or second key.");

            var row = await db.PlatformConfigs.FirstOrDefaultAsync(c => c.Key == ConfigKey, ct);
            if (row is null)
            {
                row = new PlatformConfig { Key = ConfigKey };
                db.PlatformConfigs.Add(row);
            }
            row.ValueJson = JsonSerializer.Serialize(new { apiKey = key });
            row.UpdatedAt = DateTimeOffset.UtcNow;
            row.UpdatedByDisplay = actor.DisplayName;
            await db.SaveChangesAsync(ct);

            // Apply live — every Anthropic consumer shares this instance.
            opts.Value.ApiKey = key;
            state.OverrideActive = true;
            limiter.ClearAuthFailure();
            Log.Information("LLM API key updated via settings UI by {Actor} (value not logged).", actor.DisplayName);
            // Who replaced the key, from where (the audit row carries IP and user agent): a shared live key that keeps
            // changing must be traceable from the app, not only from server logs. Only the last four characters are kept.
            await audit.LogAsync("llm.key_set", "platform_config", null, actor, new { keyEndsWith = key[^4..] }, http, ct);

            return Results.Ok(BuildStatus(opts.Value, state, provider, config, limiter));
        });

        app.MapDelete("/api/v1/settings/llm/key", async (
            AppDbContext db,
            IOptions<AnthropicOptions> opts,
            LlmKeyState state,
            ILlmProvider provider,
            IConfiguration config,
            AnthropicRateLimiter limiter,
            DevPersonaContext actor,
            IAuditLogger audit,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (actor.Persona != Persona.Admin) return Forbid();

            var row = await db.PlatformConfigs.FirstOrDefaultAsync(c => c.Key == ConfigKey, ct);
            if (row is not null)
            {
                db.PlatformConfigs.Remove(row);
                await db.SaveChangesAsync(ct);
            }
            opts.Value.ApiKey = state.BootKey;
            state.OverrideActive = false;
            limiter.ClearAuthFailure();
            Log.Warning("LLM API key override cleared by {Actor}; reverted to environment key.", actor.DisplayName);
            await audit.LogAsync("llm.key_cleared", "platform_config", null, actor, null, http, ct);

            return Results.Ok(BuildStatus(opts.Value, state, provider, config, limiter));
        });

        // Tests the route in use, or — with ?route=foundry[&endpoint=…] — Foundry before switching to it (nothing changes).
        app.MapPost("/api/v1/settings/llm/test", async (
            string? route,
            string? endpoint,
            IOptions<AnthropicOptions> opts,
            IHttpClientFactory httpFactory,
            DevPersonaContext actor,
            CancellationToken ct) =>
        {
            if (actor.Persona != Persona.Admin) return Forbid();
            if (string.Equals(route, AnthropicRoute.Foundry, StringComparison.OrdinalIgnoreCase) && !AnthropicRoute.IsFoundry(opts.Value))
            {
                var trialEndpoint = string.IsNullOrWhiteSpace(endpoint) ? opts.Value.FoundryEndpoint : endpoint.Trim().TrimEnd('/');
                if (RouteRefusal(AnthropicRoute.Foundry, trialEndpoint) is { } refusal) return BadRequest("llm_route.invalid", refusal);
                var trial = new AnthropicOptions
                {
                    Route = AnthropicRoute.Foundry, FoundryEndpoint = trialEndpoint!, Model = opts.Value.Model, ApiVersion = opts.Value.ApiVersion,
                    FoundrySonnetDeployment = opts.Value.FoundrySonnetDeployment, FoundryHaikuDeployment = opts.Value.FoundryHaikuDeployment,
                    FoundryOpusDeployment = opts.Value.FoundryOpusDeployment,
                };
                return Results.Ok(await TestFoundryAsync(trial, httpFactory, ct));
            }
            if (AnthropicRoute.IsFoundry(opts.Value))
                return Results.Ok(await TestFoundryAsync(opts.Value, httpFactory, ct));

            var key = opts.Value.ApiKey;
            if (string.IsNullOrWhiteSpace(key))
                return BadRequest("llm_test.no_key", "No API key is configured to test.");

            var baseUrl = string.IsNullOrWhiteSpace(opts.Value.BaseUrl)
                ? "https://api.anthropic.com"
                : opts.Value.BaseUrl.TrimEnd('/');

            var http = httpFactory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(20);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/models?limit=5");
            req.Headers.Add("x-api-key", key);
            req.Headers.Add("anthropic-version", "2023-06-01");

            var sw = Stopwatch.StartNew();
            try
            {
                using var resp = await http.SendAsync(req, ct);
                sw.Stop();
                var bodyText = await resp.Content.ReadAsStringAsync(ct);

                if (resp.IsSuccessStatusCode)
                {
                    var models = new List<string>();
                    try
                    {
                        using var doc = JsonDocument.Parse(bodyText);
                        if (doc.RootElement.TryGetProperty("data", out var data))
                            foreach (var m in data.EnumerateArray().Take(3))
                                if (m.TryGetProperty("id", out var id))
                                    models.Add(id.GetString() ?? "");
                    }
                    catch { /* body shape drift — connection still proven */ }

                    return Results.Ok(new
                    {
                        ok = true,
                        latencyMs = sw.ElapsedMilliseconds,
                        endpoint = baseUrl,
                        models,
                    });
                }

                var friendly = (int)resp.StatusCode switch
                {
                    401 => "Anthropic rejected the key (HTTP 401) — it is invalid or has been revoked.",
                    403 => "The key was recognised but is not permitted (HTTP 403).",
                    429 => "Rate limited (HTTP 429) — the key works but the account is throttled.",
                    _ => $"Anthropic returned HTTP {(int)resp.StatusCode}.",
                };
                return Results.Ok(new
                {
                    ok = false,
                    latencyMs = sw.ElapsedMilliseconds,
                    endpoint = baseUrl,
                    error = friendly,
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                sw.Stop();
                return Results.Ok(new
                {
                    ok = false,
                    latencyMs = sw.ElapsedMilliseconds,
                    endpoint = baseUrl,
                    error = $"Could not reach {baseUrl}: {ex.Message}",
                });
            }
        });

        return app;
    }

    /// <summary>The Foundry route has no model list to read, so the test is one tiny real call (one output token) to the
    /// Sonnet deployment: it proves the endpoint, the API's Azure identity and the deployment together.</summary>
    private static async Task<object> TestFoundryAsync(AnthropicOptions opts, IHttpClientFactory httpFactory, CancellationToken ct)
    {
        var endpoint = AnthropicRoute.Endpoint(opts);
        var http = httpFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(30);
        var body = JsonSerializer.Serialize(new
        {
            model = opts.Model,
            max_tokens = 1,
            messages = new[] { new { role = "user", content = "ping" } },
        });
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = AnthropicRoute.Prepare(opts, body);
            using var resp = await http.SendAsync(req, ct);
            sw.Stop();
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                string? model = null;
                try { using var doc = JsonDocument.Parse(text); model = doc.RootElement.GetProperty("model").GetString(); } catch { }
                return new { ok = true, latencyMs = sw.ElapsedMilliseconds, endpoint, route = AnthropicRoute.Foundry, models = new[] { model ?? opts.FoundrySonnetDeployment } };
            }
            var friendly = (int)resp.StatusCode switch
            {
                401 or 403 => $"Foundry refused the API's Azure identity (HTTP {(int)resp.StatusCode}): give the API's managed identity the 'Cognitive Services User' role on the Foundry resource.",
                404 => $"Foundry has no deployment named '{AnthropicRoute.ModelFor(opts, opts.Model)}' at this endpoint (HTTP 404).",
                429 => "Rate limited (HTTP 429): the deployment works but its capacity is used up.",
                _ => $"Foundry returned HTTP {(int)resp.StatusCode}.",
            };
            return new { ok = false, latencyMs = sw.ElapsedMilliseconds, endpoint, route = AnthropicRoute.Foundry, error = friendly };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or Azure.Identity.AuthenticationFailedException or Azure.Identity.CredentialUnavailableException)
        {
            sw.Stop();
            var why = ex is Azure.Identity.CredentialUnavailableException or Azure.Identity.AuthenticationFailedException
                ? $"The API has no Azure identity to sign in to Foundry with ({ex.GetType().Name}): turn on its managed identity."
                : $"Could not reach {endpoint}: {ex.Message}";
            return new { ok = false, latencyMs = sw.ElapsedMilliseconds, endpoint, route = AnthropicRoute.Foundry, error = why };
        }
    }

    // ── helpers ──────────────────────────────────────────────────────
    private static object BuildStatus(
        AnthropicOptions opts, LlmKeyState state, ILlmProvider provider, IConfiguration config, AnthropicRateLimiter limiter)
    {
        var configuredProvider = (config.GetValue("Llm:Provider", "mock") ?? "mock").ToLowerInvariant();
        var activeProvider = provider switch
        {
            AnthropicLlmProvider => "anthropic",
            FailMockLlmProvider => "fail-mock",
            _ => "mock",
        };
        var keyConfigured = !string.IsNullOrWhiteSpace(opts.ApiKey);
        var foundry = AnthropicRoute.IsFoundry(opts);
        var keySource = state.OverrideActive
            ? "database"
            : string.IsNullOrWhiteSpace(state.BootKey) ? "none" : "environment";

        return new
        {
            configuredProvider,
            activeProvider,
            model = opts.Model,
            // Where calls go now: direct (Anthropic, key) or foundry (Azure AI Foundry, managed identity).
            route = foundry ? AnthropicRoute.Foundry : AnthropicRoute.Direct,
            endpoint = AnthropicRoute.Endpoint(opts),
            foundry = new
            {
                endpoint = opts.FoundryEndpoint,
                configured = !string.IsNullOrWhiteSpace(opts.FoundryEndpoint),
                deployments = new { sonnet = opts.FoundrySonnetDeployment, haiku = opts.FoundryHaikuDeployment, opus = opts.FoundryOpusDeployment ?? opts.FoundrySonnetDeployment },
                sendsModel = foundry ? AnthropicRoute.ModelFor(opts, opts.Model) : null,
            },
            baseUrl = string.IsNullOrWhiteSpace(opts.BaseUrl) ? "https://api.anthropic.com" : opts.BaseUrl,
            keyConfigured,
            keySource,
            keyHint = Mask(opts.ApiKey),
            // Booted into mock fallback: singletons are bound to mock, so a
            // key set now only takes effect after an API restart.
            requiresRestart = AnthropicRoute.Ready(opts) && configuredProvider == "anthropic" && activeProvider != "anthropic",
            // Anthropic refused the key on the latest call that reached it (cleared by a success or a new key).
            keyRejected = limiter.LastAuthFailureAt is not null,
            keyRejectedAt = limiter.LastAuthFailureAt,
        };
    }

    private static string? ParseKeyJson(string valueJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(valueJson);
            return doc.RootElement.TryGetProperty("apiKey", out var k) ? k.GetString() : null;
        }
        catch { return null; }
    }

    private static string Mask(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        if (key.Length < 14) return "configured";
        return $"{key[..7]}…{key[^4..]}";
    }

    private static IResult Forbid() =>
        Results.Json(new { error = new { code = "auth.admin_required" } }, statusCode: 403);

    private static IResult BadRequest(string code, string message) =>
        Results.BadRequest(new { error = new { code, message } });
}

/// <summary>
/// Remembers the API key the process booted with (from env/config) so the
/// DELETE endpoint can revert a database override without a restart.
/// </summary>
public sealed class LlmKeyState
{
    public LlmKeyState(string bootKey) => BootKey = bootKey;
    public string BootKey { get; }
    public bool OverrideActive { get; set; }
}

public sealed record LlmKeyRequest(string? ApiKey);

public sealed record LlmRouteRequest(string? Route, string? FoundryEndpoint);
