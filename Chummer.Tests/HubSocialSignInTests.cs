using System.Net;
using System.Security.Claims;
using System.Text;
using Chummer.Run.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Chummer.Tests;

public sealed class HubSocialSignInTests
{
    [Theory]
    [InlineData("discord")]
    [InlineData("facebook")]
    public void Configuration_requires_explicit_opt_in_and_all_credentials(string provider)
    {
        Dictionary<string, string?> settings = Settings(provider);
        Assert.True(HubSocialSignIn.IsConfigured(Configuration(settings), provider));
        string prefix = provider.ToUpperInvariant();
        foreach (string key in new[]
        {
            $"CHUMMER_{prefix}_OAUTH_ENABLED", $"{prefix}_OAUTH_CLIENT_ID",
            $"{prefix}_OAUTH_CLIENT_SECRET", "CHUMMER_SOCIAL_SUBJECT_KEY", "IDENTITY_ADMIN_KEY"
        })
        {
            var incomplete = new Dictionary<string, string?>(settings);
            incomplete.Remove(key);
            Assert.False(HubSocialSignIn.IsConfigured(Configuration(incomplete), provider));
        }

        settings[$"CHUMMER_{prefix}_OAUTH_ENABLED"] = "false";
        Assert.False(HubSocialSignIn.IsConfigured(Configuration(settings), provider));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v1.0")]
    [InlineData("v99.0")]
    [InlineData("v24.0/../me")]
    [InlineData("https://evil.example")]
    public void Facebook_requires_an_explicit_allowlisted_graph_version(string? version)
    {
        var settings = Settings("facebook");
        settings["FACEBOOK_GRAPH_VERSION"] = version;
        Assert.False(HubSocialSignIn.IsConfigured(Configuration(settings), "facebook"));
    }

    [Theory]
    [InlineData("not-base64")]
    [InlineData("YWJj")]
    public void Subject_key_must_be_a_persistent_256_bit_key(string key)
    {
        var settings = Settings("discord");
        settings["CHUMMER_SOCIAL_SUBJECT_KEY"] = key;
        Assert.False(HubSocialSignIn.IsConfigured(Configuration(settings), "discord"));
    }

    [Theory]
    [InlineData("google")]
    [InlineData("Discord")]
    [InlineData("../facebook")]
    [InlineData("")]
    public void Unknown_providers_are_disabled(string provider)
        => Assert.False(HubSocialSignIn.IsConfigured(Configuration(Settings("discord")), provider));

    [Theory]
    [InlineData("discord", "identify", "https://discord.com/api/oauth2/authorize", "https://discord.com/api/oauth2/token")]
    [InlineData("facebook", "public_profile", "https://www.facebook.com/v24.0/dialog/oauth", "https://graph.facebook.com/v24.0/oauth/access_token")]
    public async Task Registration_uses_fixed_endpoints_minimal_scope_and_secure_correlation(
        string provider, string scope, string authorize, string token)
    {
        var settings = Settings(provider);
        settings[$"{provider.ToUpperInvariant()}_OAUTH_AUTHORIZATION_ENDPOINT"] = "https://evil.example/authorize";
        settings[$"{provider.ToUpperInvariant()}_OAUTH_REDIRECT_URI"] = "https://evil.example/callback";
        await using var harness = new Harness(provider, settings);
        OAuthOptions options = harness.Options;

        Assert.Equal(authorize, options.AuthorizationEndpoint);
        Assert.Equal(token, options.TokenEndpoint);
        Assert.Equal(scope, Assert.Single(options.Scope));
        Assert.False(options.SaveTokens);
        Assert.Equal($"/auth/{provider}/callback", options.CallbackPath.Value);
        Assert.Equal(CookieSecurePolicy.Always, options.CorrelationCookie.SecurePolicy);
        Assert.Equal(SameSiteMode.Lax, options.CorrelationCookie.SameSite);
        Assert.True(options.CorrelationCookie.HttpOnly);
        Assert.Null(options.CorrelationCookie.Domain);
        Assert.Null(harness.App.Services.GetRequiredService<IOptions<AuthenticationOptions>>().Value.DefaultScheme);

        Challenge challenge = await harness.StartAsync("/account?tab=profile");
        var query = QueryHelpers.ParseQuery(new Uri(challenge.Redirect).Query);
        Assert.Equal($"https://chummer.run/auth/{provider}/callback", query["redirect_uri"].ToString());
        Assert.Equal(scope, query["scope"].ToString());
        Assert.Contains("secure", challenge.SetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", challenge.SetCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", challenge.SetCookie, StringComparison.OrdinalIgnoreCase);
        AuthenticationProperties state = Assert.IsType<AuthenticationProperties>(options.StateDataFormat.Unprotect(challenge.State));
        Assert.Equal("/account?tab=profile", state.RedirectUri);
        Assert.True(state.Items.ContainsKey(".xsrf"));
        Assert.Equal(TimeSpan.FromMinutes(10), state.ExpiresUtc!.Value - state.IssuedUtc!.Value);
        Assert.Empty(state.GetTokens());
        Assert.Empty(harness.Backchannel.Requests);
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("//evil.example")]
    [InlineData("/%255Cevil.example")]
    [InlineData("/home\r\nLocation: https://evil.example")]
    public async Task Start_stores_only_a_sanitized_local_return_path(string next)
    {
        await using var harness = new Harness("discord");
        Challenge challenge = await harness.StartAsync(next);
        AuthenticationProperties state = Assert.IsType<AuthenticationProperties>(harness.Options.StateDataFormat.Unprotect(challenge.State));
        Assert.Equal("/home", state.RedirectUri);
    }

    [Fact]
    public async Task Disabled_start_is_not_found_and_only_two_literal_start_routes_exist()
    {
        await using var harness = new Harness("discord", new Dictionary<string, string?>());
        using TestRequest request = harness.Request("/auth/discord/start");
        await harness.StartEndpoint().RequestDelegate!(request.Context);
        Assert.Equal(StatusCodes.Status404NotFound, request.Context.Response.StatusCode);
        Assert.False(request.Context.Response.Headers.ContainsKey("Location"));
        Assert.False(request.Context.Response.Headers.ContainsKey("Set-Cookie"));
        Assert.Equal(new[] { "/auth/discord/start", "/auth/facebook/start" }, harness.Endpoints()
            .Select(endpoint => endpoint.RoutePattern.RawText).OrderBy(path => path, StringComparer.Ordinal).ToArray());
    }

    [Theory]
    [InlineData("http", "chummer.run", "")]
    [InlineData("https", "evil.example", "")]
    [InlineData("https", "chummer.run.evil.example", "")]
    [InlineData("https", "chummer.run:443", "")]
    [InlineData("https", "chummer.run", "/prefix")]
    public async Task Both_start_and_callback_reject_any_noncanonical_origin_before_network(
        string scheme, string host, string pathBase)
    {
        await using var harness = new Harness("discord");
        using TestRequest start = harness.Request("/auth/discord/start");
        SetOrigin(start.Context, scheme, host, pathBase);
        await harness.StartEndpoint().RequestDelegate!(start.Context);
        AssertSafeFailure(start.Context);
        Assert.False(start.Context.Response.Headers.ContainsKey("Set-Cookie"));

        Challenge challenge = await harness.StartAsync("/home");
        using TestRequest callback = harness.Callback(challenge);
        SetOrigin(callback.Context, scheme, host, pathBase);
        Assert.True(await harness.HandleCallbackAsync(callback.Context));
        AssertSafeFailure(callback.Context);
        Assert.Empty(harness.Backchannel.Requests);
    }

    [Theory]
    [InlineData("cookie")]
    [InlineData("principal")]
    [InlineData("authorization")]
    public async Task An_existing_browser_credential_blocks_start_and_callback(string credential)
    {
        await using var harness = new Harness("discord");
        using TestRequest start = harness.Request("/auth/discord/start");
        AddCredential(start.Context, credential);
        await harness.StartEndpoint().RequestDelegate!(start.Context);
        Assert.Equal("/account", start.Context.Response.Headers.Location.ToString());
        Assert.False(start.Context.Response.Headers.ContainsKey("Set-Cookie"));

        Challenge challenge = await harness.StartAsync("/home");
        using TestRequest callback = harness.Callback(challenge);
        AddCredential(callback.Context, credential);
        Assert.True(await harness.HandleCallbackAsync(callback.Context));
        Assert.Equal("/account", callback.Context.Response.Headers.Location.ToString());
        Assert.Empty(harness.Backchannel.Requests);
    }

    [Theory]
    [InlineData("missing-state")]
    [InlineData("tampered-state")]
    [InlineData("expired-state")]
    [InlineData("missing-correlation")]
    [InlineData("mismatched-correlation")]
    [InlineData("post")]
    public async Task Invalid_handshakes_fail_without_contacting_the_provider(string failure)
    {
        await using var harness = new Harness("discord");
        Challenge challenge = await harness.StartAsync("/home");
        using TestRequest callback = harness.Callback(challenge);
        switch (failure)
        {
            case "missing-state":
                callback.Context.Request.QueryString = new QueryString("?code=private-code");
                break;
            case "tampered-state":
                callback.Context.Request.QueryString = QueryString.Create("state", "not-protected-state");
                break;
            case "expired-state":
                AuthenticationProperties properties = harness.Options.StateDataFormat.Unprotect(challenge.State)!;
                properties.IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-11);
                properties.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
                callback.Context.Request.QueryString = QueryString.Create("state", harness.Options.StateDataFormat.Protect(properties));
                break;
            case "missing-correlation":
                callback.Context.Request.Headers.Remove("Cookie");
                break;
            case "mismatched-correlation":
                callback.Context.Request.Headers.Cookie = "__Host-chummer-social-discord.unrelated=N";
                break;
            case "post":
                callback.Context.Request.Method = HttpMethods.Post;
                break;
        }

        Assert.True(await harness.HandleCallbackAsync(callback.Context));
        AssertSafeFailure(callback.Context);
        Assert.Empty(harness.Backchannel.Requests);
    }

    [Fact]
    public async Task Provider_denial_has_a_fixed_safe_destination_and_no_echoed_error()
    {
        await using var harness = new Harness("facebook");
        Challenge challenge = await harness.StartAsync("/account");
        using TestRequest callback = harness.Callback(challenge);
        callback.Context.Request.QueryString = QueryString.Create(new Dictionary<string, string?>
        {
            ["state"] = challenge.State, ["error"] = "access_denied",
            ["error_description"] = "private-provider-data https://evil.example", ["next"] = "//evil.example"
        });
        Assert.True(await harness.HandleCallbackAsync(callback.Context));
        AssertSafeFailure(callback.Context);
        Assert.Empty(harness.Backchannel.Requests);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("user-info")]
    public async Task Provider_http_failure_does_not_issue_a_session_or_echo_the_body(string failureStage)
    {
        await using var harness = new Harness("discord");
        harness.Backchannel.FailureStage = failureStage;
        Challenge challenge = await harness.StartAsync("/home");
        using TestRequest callback = harness.Callback(challenge);
        Assert.True(await harness.HandleCallbackAsync(callback.Context));
        AssertSafeFailure(callback.Context);
        Assert.Equal(failureStage == "token" ? 1 : 2, harness.Backchannel.Requests.Count);
    }

    [Theory]
    [InlineData("discord")]
    [InlineData("facebook")]
    public async Task Valid_provider_identity_uses_a_stable_scoped_subject_and_ignores_email_roles_and_query_ids(string provider)
    {
        await using var harness = new Harness(provider);
        ClaimsPrincipal? principal = null;
        harness.Options.Events.OnTicketReceived = context =>
        {
            principal = context.Principal;
            Assert.Empty(context.Properties!.GetTokens());
            context.HandleResponse();
            return Task.CompletedTask;
        };
        Challenge challenge = await harness.StartAsync("/home");
        using TestRequest callback = harness.Callback(challenge);
        callback.Context.Request.QueryString = new QueryString(callback.Context.Request.QueryString.Value
            + "&subjectId=subject.victim&providerSubject=999&email=victim%40example.invalid&roles=admin");
        Assert.True(await harness.HandleCallbackAsync(callback.Context));
        string subject = Assert.IsType<string>(principal?.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.StartsWith($"subject.oauth2.{provider}.", subject, StringComparison.Ordinal);
        Assert.Equal(64, subject.Split('.').Last().Length);
        Assert.Equal(2, principal!.Claims.Count());
        Assert.Null(principal.FindFirst(ClaimTypes.Email));
        Assert.Empty(principal.FindAll(ClaimTypes.Role));
        Assert.Equal(2, harness.Backchannel.Requests.Count);
        ObservedRequest token = harness.Backchannel.Requests[0];
        Assert.Equal(HttpMethod.Post, token.Method);
        var tokenForm = QueryHelpers.ParseQuery(token.Body!);
        Assert.Equal($"https://chummer.run/auth/{provider}/callback", tokenForm["redirect_uri"].ToString());
        ObservedRequest userInfo = harness.Backchannel.Requests[1];
        Assert.Equal("Bearer provider-access-token", userInfo.Authorization);
        Assert.DoesNotContain("provider-access-token", userInfo.Uri, StringComparison.Ordinal);
        if (provider == "facebook") Assert.Contains("appsecret_proof=", userInfo.Uri, StringComparison.Ordinal);
        Assert.DoesNotContain(callback.Context.Response.Headers.SetCookie,
            cookie => cookie?.StartsWith(HubBrowserAuthConstants.AccessTokenCookieName + "=", StringComparison.Ordinal) == true);

        principal = null;
        Challenge second = await harness.StartAsync("/home");
        using TestRequest repeat = harness.Callback(second);
        Assert.True(await harness.HandleCallbackAsync(repeat.Context));
        Assert.Equal(subject, principal?.FindFirstValue(ClaimTypes.NameIdentifier));
    }

    [Fact]
    public async Task Subject_is_separate_from_legacy_subjects_and_scoped_to_provider_and_application()
    {
        var subjects = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string provider, string clientId) in new[]
        {
            ("discord", "123456789012345678"), ("facebook", "123456789012345678"),
            ("facebook", "223456789012345678")
        })
        {
            var settings = Settings(provider);
            settings[$"{provider.ToUpperInvariant()}_OAUTH_CLIENT_ID"] = clientId;
            await using var harness = new Harness(provider, settings);
            harness.Options.Events.OnTicketReceived = context =>
            {
                string subject = context.Principal!.FindFirstValue(ClaimTypes.NameIdentifier)!;
                Assert.True(subjects.Add(subject));
                Assert.NotEqual("subject.victim", subject);
                context.HandleResponse();
                return Task.CompletedTask;
            };
            Challenge challenge = await harness.StartAsync("/home");
            using TestRequest callback = harness.Callback(challenge);
            Assert.True(await harness.HandleCallbackAsync(callback.Context));
        }
        Assert.Equal(3, subjects.Count);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"id\":123}")]
    [InlineData("{\"id\":\"0\"}")]
    [InlineData("{\"id\":\"0123\"}")]
    [InlineData("{\"id\":\"subject.victim\"}")]
    [InlineData("{\"id\":\" 123\"}")]
    [InlineData("{\"id\":\"18446744073709551616\"}")]
    [InlineData("{\"id\":\"123\",\"id\":\"456\"}")]
    [InlineData("{\"id\":\"123\",\"error\":\"private-provider-data\"}")]
    public async Task Malformed_provider_ids_cannot_produce_a_ticket(string userJson)
    {
        await using var harness = new Harness("discord");
        harness.Backchannel.UserJson = userJson;
        bool ticketReceived = false;
        harness.Options.Events.OnTicketReceived = context =>
        {
            ticketReceived = true;
            context.HandleResponse();
            return Task.CompletedTask;
        };
        Challenge challenge = await harness.StartAsync("/home");
        using TestRequest callback = harness.Callback(challenge);
        Assert.True(await harness.HandleCallbackAsync(callback.Context));
        Assert.False(ticketReceived);
        AssertSafeFailure(callback.Context);
    }

    [Fact]
    public async Task Session_completion_fails_closed_when_account_storage_is_unavailable()
    {
        // Keep the production OnTicketReceived event. No AccountService is registered:
        // a completed OAuth exchange must not fall through to an external cookie.
        await using var harness = new Harness("discord");
        Challenge challenge = await harness.StartAsync("/home");
        using TestRequest callback = harness.Callback(challenge);
        Assert.True(await harness.HandleCallbackAsync(callback.Context));
        Assert.Equal(2, harness.Backchannel.Requests.Count);
        AssertSafeFailure(callback.Context);
    }

    private static void AssertSafeFailure(HttpContext context)
    {
        Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
        Assert.Equal("/login?social=failed", context.Response.Headers.Location.ToString());
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-referrer", context.Response.Headers["Referrer-Policy"].ToString());
        Assert.DoesNotContain(context.Response.Headers.SetCookie,
            cookie => cookie?.StartsWith(HubBrowserAuthConstants.AccessTokenCookieName + "=", StringComparison.Ordinal) == true);
    }

    private static void SetOrigin(HttpContext context, string scheme, string host, string pathBase)
    {
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host);
        context.Request.PathBase = new PathString(pathBase);
    }

    private static void AddCredential(HttpContext context, string credential)
    {
        if (credential == "cookie")
            context.Request.Headers.Cookie = context.Request.Headers.Cookie.ToString()
                + $"; {HubBrowserAuthConstants.AccessTokenCookieName}=even-an-expired-session";
        else if (credential == "principal")
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "subject.existing")], "existing"));
        else
            context.Request.Headers.Authorization = "Bearer existing-session";
    }

    private static Dictionary<string, string?> Settings(string provider) => new()
    {
        [$"CHUMMER_{provider.ToUpperInvariant()}_OAUTH_ENABLED"] = "true",
        [$"{provider.ToUpperInvariant()}_OAUTH_CLIENT_ID"] = "123456789012345678",
        [$"{provider.ToUpperInvariant()}_OAUTH_CLIENT_SECRET"] = "test-client-secret",
        ["FACEBOOK_GRAPH_VERSION"] = "v24.0",
        ["CHUMMER_SOCIAL_SUBJECT_KEY"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(value => (byte)value).ToArray()),
        ["IDENTITY_ADMIN_KEY"] = "test-identity-key"
    };

    private static IConfiguration Configuration(Dictionary<string, string?> settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private sealed record Challenge(string Redirect, string State, string Cookie, string SetCookie);
    private sealed record ObservedRequest(HttpMethod Method, string Uri, string? Authorization, string? Body);

    private sealed class FakeBackchannel : HttpMessageHandler
    {
        public List<ObservedRequest> Requests { get; } = [];
        public string? FailureStage { get; set; }
        public string UserJson { get; set; } = """
            {"id":"987654321098765432","global_name":"Discord Runner","name":"Facebook Runner",
             "email":"victim@example.invalid","roles":["admin"],"subjectId":"subject.victim"}
            """;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new ObservedRequest(request.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.ToString(), request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (FailureStage == (request.Method == HttpMethod.Post ? "token" : "user-info"))
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"private-provider-data","error_description":"private-code private-token"}""", Encoding.UTF8, "application/json")
                };
            string json = request.Method == HttpMethod.Post
                ? """{"access_token":"provider-access-token","refresh_token":"provider-refresh-token","token_type":"Bearer","expires_in":3600}"""
                : UserJson;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    // No listener/TestServer and no network: invoke mapped delegates and the real
    // framework OAuth handler with an in-memory backchannel and ephemeral state keys.
    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _provider;
        private readonly HttpClient _client;
        public WebApplication App { get; }
        public FakeBackchannel Backchannel { get; } = new();
        public OAuthOptions Options => App.Services.GetRequiredService<IOptionsMonitor<OAuthOptions>>().Get($"HubSocial.{_provider}");

        public Harness(string provider, Dictionary<string, string?>? settings = null)
        {
            _provider = provider;
            _client = new HttpClient(Backchannel);
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing",
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(settings ?? Settings(provider));
            builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            HubSocialSignIn.Register(builder.Services, builder.Configuration);
            builder.Services.Configure<OAuthOptions>($"HubSocial.{provider}", options =>
            {
                options.Backchannel?.Dispose();
                options.Backchannel = _client;
            });
            App = builder.Build();
            HubSocialSignIn.Map(App);
        }

        public IEnumerable<RouteEndpoint> Endpoints()
            => ((IEndpointRouteBuilder)App).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();

        public RouteEndpoint StartEndpoint()
            => Endpoints().Single(endpoint => endpoint.RoutePattern.RawText == $"/auth/{_provider}/start");

        public TestRequest Request(string path) => new(App.Services, path);

        public async Task<Challenge> StartAsync(string next)
        {
            using TestRequest request = Request($"/auth/{_provider}/start");
            request.Context.Request.QueryString = QueryString.Create("next", next);
            await StartEndpoint().RequestDelegate!(request.Context);
            string redirect = request.Context.Response.Headers.Location.ToString();
            Assert.Equal(StatusCodes.Status302Found, request.Context.Response.StatusCode);
            string state = QueryHelpers.ParseQuery(new Uri(redirect).Query)["state"].ToString();
            string cookie = Assert.Single(request.Context.Response.Headers.SetCookie)!;
            return new Challenge(redirect, state, cookie.Split(';')[0], cookie);
        }

        public TestRequest Callback(Challenge challenge)
        {
            TestRequest request = Request($"/auth/{_provider}/callback");
            request.Context.Request.QueryString = QueryString.Create(new Dictionary<string, string?>
            {
                ["state"] = challenge.State, ["code"] = "private-code"
            });
            request.Context.Request.Headers.Cookie = challenge.Cookie;
            return request;
        }

        public async Task<bool> HandleCallbackAsync(HttpContext context)
        {
            IAuthenticationHandler? handler = await context.RequestServices.GetRequiredService<IAuthenticationHandlerProvider>()
                .GetHandlerAsync(context, $"HubSocial.{_provider}");
            return await Assert.IsAssignableFrom<IAuthenticationRequestHandler>(handler).HandleRequestAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            _client.Dispose();
        }
    }

    private sealed class TestRequest : IDisposable
    {
        private readonly IServiceScope _scope;
        public DefaultHttpContext Context { get; }

        public TestRequest(IServiceProvider services, string path)
        {
            _scope = services.CreateScope();
            Context = new DefaultHttpContext { RequestServices = _scope.ServiceProvider };
            Context.Request.Method = HttpMethods.Get;
            Context.Request.Scheme = "https";
            Context.Request.Host = new HostString("chummer.run");
            Context.Request.Path = path;
            Context.Response.Body = new MemoryStream();
        }

        public void Dispose()
        {
            Context.Response.Body.Dispose();
            _scope.Dispose();
        }
    }
}
