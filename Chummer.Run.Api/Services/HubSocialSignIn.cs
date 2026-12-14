using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Chummer.Run.Api.Services.Community;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Chummer.Run.Api.Services;

/// <summary>
/// Opt-in, sign-in-only OAuth. Call Register before Build, Map before
/// UseAuthentication, and UseAuthentication after trusted forwarded-header handling.
/// Configuration is snapshotted at registration; changes require a restart.
/// </summary>
public static class HubSocialSignIn
{
    private const string SessionScheme = "HubSocial.SessionHandled";
    private const string FailurePath = "/login?social=failed";
    private static readonly TimeSpan AttemptLifetime = TimeSpan.FromMinutes(10);
    private static readonly string[] Providers = ["discord", "facebook"];

    public static bool IsConfigured(IConfiguration configuration, string provider)
        => ReadSettings(configuration, provider) is not null;

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var settings = Providers.Select(provider => ReadSettings(configuration, provider))
            .OfType<ProviderSettings>().ToDictionary(setting => setting.Provider, StringComparer.Ordinal);
        services.AddSingleton(new Registration(settings));
        if (settings.Count == 0) return;

        // No default scheme and no external/session cookie. The sink fails closed
        // if a future change accidentally reaches the framework SignInAsync path.
        AuthenticationBuilder authentication = services.AddAuthentication();
        authentication.AddScheme<AuthenticationSchemeOptions, SessionSink>(SessionScheme, _ => { });
        foreach (ProviderSettings setting in settings.Values)
        {
            authentication.AddOAuth<OAuthOptions, SocialOAuthHandler>(Scheme(setting.Provider), options =>
            {
                options.SignInScheme = SessionScheme;
                options.ClientId = setting.ClientId;
                options.ClientSecret = setting.ClientSecret;
                options.CallbackPath = $"/auth/{setting.Provider}/callback";
                options.AuthorizationEndpoint = setting.Provider == "discord"
                    ? "https://discord.com/api/oauth2/authorize"
                    : $"https://www.facebook.com/{setting.GraphVersion}/dialog/oauth";
                options.TokenEndpoint = setting.Provider == "discord"
                    ? "https://discord.com/api/oauth2/token"
                    : $"https://graph.facebook.com/{setting.GraphVersion}/oauth/access_token";
                options.UserInformationEndpoint = setting.Provider == "discord"
                    ? "https://discord.com/api/v10/users/@me"
                    : $"https://graph.facebook.com/{setting.GraphVersion}/me?fields=id,name";
                options.Scope.Clear();
                options.Scope.Add(setting.Provider == "discord" ? "identify" : "public_profile");
                options.SaveTokens = false;
                options.RemoteAuthenticationTimeout = AttemptLifetime;
                // OAuth's random correlation identifier is the browser-bound nonce;
                // AddOAuth protects it and the return path using Data Protection state.
                options.CorrelationCookie.Name = $"__Host-chummer-social-{setting.Provider}.";
                options.CorrelationCookie.Path = "/";
                options.CorrelationCookie.Domain = null;
                options.CorrelationCookie.HttpOnly = true;
                options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
                options.CorrelationCookie.SameSite = SameSiteMode.Lax;
                options.CorrelationCookie.IsEssential = true;
                options.CorrelationCookie.Expiration = AttemptLifetime;
                options.Backchannel = new HttpClient(new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false
                })
                {
                    Timeout = TimeSpan.FromSeconds(15),
                    MaxResponseContentBufferSize = 64 * 1024
                };
                options.Events = new OAuthEvents
                {
                    OnCreatingTicket = context => ReadProviderIdentityAsync(context, setting),
                    OnTicketReceived = CompleteAsync,
                    OnRemoteFailure = context =>
                    {
                        // Never reflect/log provider errors, codes, state or tokens.
                        context.HandleResponse();
                        RedirectFailure(context.HttpContext);
                        return Task.CompletedTask;
                    }
                };
            });
        }
    }

    public static void Map(WebApplication app)
    {
        Registration registration = app.Services.GetRequiredService<Registration>();
        foreach (string provider in Providers)
        {
            app.MapGet($"/auth/{provider}/start", async (HttpContext context) =>
            {
                SetPrivateHeaders(context.Response);
                if (!registration.Settings.ContainsKey(provider))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                if (!AcceptBrowserRequest(context)) return;
                DateTimeOffset now = DateTimeOffset.UtcNow;
                await context.ChallengeAsync(Scheme(provider), new AuthenticationProperties
                {
                    RedirectUri = HubBrowserAuthService.SanitizeNextPath(context.Request.Query["next"]),
                    IssuedUtc = now,
                    ExpiresUtc = now.Add(AttemptLifetime)
                });
            }).AllowAnonymous();
        }
    }

    private static ProviderSettings? ReadSettings(IConfiguration configuration, string provider)
    {
        if (provider is not ("discord" or "facebook")) return null;
        string prefix = provider.ToUpperInvariant();
        if (!string.Equals(configuration[$"CHUMMER_{prefix}_OAUTH_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
            return null;

        string clientId = configuration[$"{prefix}_OAUTH_CLIENT_ID"]?.Trim() ?? "";
        string clientSecret = configuration[$"{prefix}_OAUTH_CLIENT_SECRET"]?.Trim() ?? "";
        string? version = configuration["FACEBOOK_GRAPH_VERSION"];
        // Deliberately reviewed versions, never "latest", a URL or an arbitrary path.
        // Reconfirm provider support when enabling/deploying or extending this list.
        if (!IsProviderId(provider, clientId) || clientSecret.Length is 0 or > 4096
            || string.IsNullOrWhiteSpace(configuration["IDENTITY_ADMIN_KEY"])
            || (provider == "facebook" && version is not ("v23.0" or "v24.0")))
            return null;

        // A separate persistent key prevents preclaiming predictable subjects through
        // legacy self-asserted identities. Do not rotate it with OAuth client secrets.
        string? encodedKey = configuration["CHUMMER_SOCIAL_SUBJECT_KEY"];
        byte[] key = new byte[32];
        if (encodedKey is null || encodedKey.Length != 44
            || !Convert.TryFromBase64String(encodedKey, key, out int bytesWritten)
            || bytesWritten != key.Length)
            return null;

        return new ProviderSettings(provider, clientId, clientSecret, version, key);
    }

    private static async Task ReadProviderIdentityAsync(OAuthCreatingTicketContext context, ProviderSettings setting)
    {
        if (!IsFresh(context.Properties) || !AcceptBrowserRequest(context.HttpContext))
            throw new InvalidOperationException("Social sign-in could not be completed.");
        if (string.IsNullOrWhiteSpace(context.AccessToken))
            throw new InvalidOperationException("Social sign-in could not be completed.");

        string endpoint = context.Options.UserInformationEndpoint;
        if (setting.Provider == "facebook")
        {
            string proof = Convert.ToHexString(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(setting.ClientSecret), Encoding.UTF8.GetBytes(context.AccessToken))).ToLowerInvariant();
            endpoint = QueryHelpers.AddQueryString(endpoint, "appsecret_proof", proof);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using HttpResponseMessage response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
        // Do not include an upstream body/status description in any exception.
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("Social sign-in could not be completed.");
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.HttpContext.RequestAborted));
        JsonElement user = document.RootElement;
        if (user.ValueKind != JsonValueKind.Object || user.TryGetProperty("error", out _)
            || user.EnumerateObject().Count(property => property.NameEquals("id")) != 1
            || !user.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.String
            || !IsProviderId(setting.Provider, id.GetString()))
            throw new InvalidOperationException("Social sign-in could not be completed.");

        string providerId = id.GetString()!;
        string subject = $"subject.oauth2.{setting.Provider}." + Convert.ToHexString(HMACSHA256.HashData(
            setting.SubjectKey,
            Encoding.UTF8.GetBytes($"chummer.hub.social.v1\0{setting.Provider}\0{setting.ClientId}\0{providerId}"))).ToLowerInvariant();
        string displayName = setting.Provider == "discord" ? "Discord player" : "Facebook player";
        string nameField = setting.Provider == "discord" ? "global_name" : "name";
        if (user.TryGetProperty(nameField, out JsonElement name) && name.ValueKind == JsonValueKind.String
            && name.GetString() is { Length: > 0 and <= 128 } candidate
            && !string.IsNullOrWhiteSpace(candidate) && !candidate.Any(char.IsControl))
            displayName = candidate.Trim();

        // Ignore email, claimed roles, IDs in start/callback queries and every legacy
        // link record. Only /users/@me or /me supplies identity after code redemption.
        context.Principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, subject), new Claim(ClaimTypes.Name, displayName)],
            Scheme(setting.Provider)));
    }

    private static async Task CompleteAsync(TicketReceivedContext context)
    {
        context.HandleResponse(); // HubBrowserAuthService owns the only session cookie.
        SetPrivateHeaders(context.Response);
        if (!AcceptBrowserRequest(context.HttpContext)) return;
        try
        {
            if (!IsFresh(context.Properties)) throw new InvalidOperationException();
            string subject = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? throw new InvalidOperationException();
            string? displayName = context.Principal?.FindFirstValue(ClaimTypes.Name);
            AccountService accounts = context.HttpContext.RequestServices.GetRequiredService<AccountService>();
            var existing = accounts.GetBySubject(subject);
            // An alias/linked-principal index is not proof of account ownership.
            // This flow never selects another account's primary subject from a link.
            if (existing is not null && !string.Equals(existing.SubjectId, subject, StringComparison.Ordinal))
                throw new InvalidOperationException();
            var user = accounts.EnsureUser(subject, displayName, email: null);
            if (!string.Equals(user.SubjectId, subject, StringComparison.Ordinal))
                throw new InvalidOperationException();

            HubBrowserAuthService browser = context.HttpContext.RequestServices.GetRequiredService<HubBrowserAuthService>();
            var session = await browser.IssueSessionAsync(subject, displayName, email: null,
                requestedRoles: ["player"], context.HttpContext.RequestAborted);
            if (!string.Equals(session.SubjectId, subject, StringComparison.Ordinal)
                || session.Roles.Count != 1 || session.Roles[0] != "player"
                || string.IsNullOrWhiteSpace(session.AccessToken) || session.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException();

            var priorCookies = context.Response.Headers.SetCookie;
            try
            {
                browser.WriteCookie(context.Request, context.Response, session);
            }
            catch
            {
                // A failed ancillary hint-cookie write must not leave a partial login.
                context.Response.Headers.SetCookie = priorCookies;
                throw;
            }
            context.Response.Redirect(HubBrowserAuthService.SanitizeNextPath(context.ReturnUri));
        }
        catch (Exception) when (!context.Response.HasStarted)
        {
            RedirectFailure(context.HttpContext);
        }
    }

    private static bool IsProviderId(string provider, string? value)
        => value is { Length: > 0 and <= 32 } && value[0] != '0'
            && value.All(character => character is >= '0' and <= '9')
            && (provider != "discord" || ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _));

    private static bool IsFresh(AuthenticationProperties? properties)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return properties?.IssuedUtc is { } issued && properties.ExpiresUtc is { } expires
            && issued <= now && expires > now && expires > issued && expires - issued <= AttemptLifetime;
    }

    private static bool AcceptBrowserRequest(HttpContext context)
    {
        SetPrivateHeaders(context.Response);
        // Enforce the exact callback origin before code exchange, including when
        // authentication middleware runs before an application's host policy.
        if (!HttpMethods.IsGet(context.Request.Method) || context.Request.Scheme != "https"
            || context.Request.Host.Value != "chummer.run" || context.Request.PathBase.HasValue)
        {
            RedirectFailure(context);
            return false;
        }

        // Fail closed on even a stale Hub cookie: sign out before switching accounts.
        // Also check at callback time, since another tab may have signed in meanwhile.
        if (context.User.Identities.Any(identity => identity.IsAuthenticated)
            || context.Request.Cookies.ContainsKey(HubBrowserAuthConstants.AccessTokenCookieName)
            || context.Request.Headers.ContainsKey("Authorization"))
        {
            context.Response.Redirect("/account");
            return false;
        }

        return true;
    }

    private static void RedirectFailure(HttpContext context)
    {
        SetPrivateHeaders(context.Response);
        context.Response.Redirect(FailurePath);
    }

    private static void SetPrivateHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static string Scheme(string provider) => $"HubSocial.{provider}";

    private sealed record Registration(IReadOnlyDictionary<string, ProviderSettings> Settings);

    // Not a record: its generated ToString must never expose configuration secrets.
    private sealed class ProviderSettings(string provider, string clientId, string clientSecret, string? graphVersion, byte[] subjectKey)
    {
        public string Provider { get; } = provider;
        public string ClientId { get; } = clientId;
        public string ClientSecret { get; } = clientSecret;
        public string? GraphVersion { get; } = graphVersion;
        public byte[] SubjectKey { get; } = subjectKey;
    }

    private sealed class SocialOAuthHandler(IOptionsMonitor<OAuthOptions> options, UrlEncoder encoder)
        // Framework OAuth failure diagnostics can contain untrusted error bodies.
        // Suppress them for these handlers; never log codes, tokens or secrets.
        : OAuthHandler<OAuthOptions>(options, NullLoggerFactory.Instance, encoder)
    {
        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
            => AcceptBrowserRequest(Context) ? base.HandleChallengeAsync(properties) : Task.CompletedTask;

        public override async Task<bool> HandleRequestAsync()
        {
            if (!await ShouldHandleRequestAsync()) return false;
            if (!AcceptBrowserRequest(Context)) return true;
            try
            {
                // OAuth correlation cookies expire in browsers; enforce the protected
                // state's lifetime server-side too, before any provider request.
                var state = Request.Query["state"];
                if (state.Count != 1 || !IsFresh(Options.StateDataFormat.Unprotect(state.ToString())))
                {
                    RedirectFailure(Context);
                    return true;
                }
                return await base.HandleRequestAsync();
            }
            catch (Exception) when (!Response.HasStarted)
            {
                RedirectFailure(Context);
                return true;
            }
        }
    }

    private sealed class SessionSink(IOptionsMonitor<AuthenticationSchemeOptions> options, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, NullLoggerFactory.Instance, encoder), IAuthenticationSignInHandler
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            => Task.FromResult(AuthenticateResult.NoResult());

        public Task SignInAsync(ClaimsPrincipal user, AuthenticationProperties? properties)
            => throw new InvalidOperationException("Social sign-in must use the Hub session service.");

        public Task SignOutAsync(AuthenticationProperties? properties)
            => throw new InvalidOperationException("Social sign-out must use the Hub session service.");
    }
}
