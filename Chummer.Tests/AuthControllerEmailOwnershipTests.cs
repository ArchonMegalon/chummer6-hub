using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Chummer.Run.Api.Controllers;
using Chummer.Run.Api.Services;
using Chummer.Run.Api.Services.Community;
using Chummer.Run.Api.ViewModels;
using Chummer.Run.Contracts.Community;
using Chummer.Run.Contracts.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chummer.Tests;

public sealed class AuthControllerEmailOwnershipTests
{
    private const string Email = "runner@example.com";
    private const string AccountSubject = "subject.google.owner";

    [Theory]
    [InlineData("pending_verification")]
    [InlineData("revoked")]
    public async Task LoginIgnoresUnownedEmailWithoutLinkingItsAccount(string status)
    {
        using Fixture fixture = new();
        LinkedIdentityDto unowned = fixture.AddEmail(AccountSubject, status);

        IActionResult result = await fixture.Controller.CompleteEmail("ticket", Email, CancellationToken.None);

        Assert.Equal("/home", Assert.IsType<LocalRedirectResult>(result).Url);
        LinkedIdentityDto owner = Assert.IsType<LinkedIdentityDto>(fixture.Links.FindLinkedIdentity("email", Email));
        Assert.NotEqual(unowned.UserId, owner.UserId);
        Assert.Equal(IdentitySubjectDerivation.FromEmail(Email), fixture.Accounts.GetById(owner.UserId)?.SubjectId);
        Assert.Equal(status, fixture.Store.LinkedIdentities.Single(link => link.IdentityLinkId == unowned.IdentityLinkId).Status);
        Assert.Contains("email-access-token", fixture.Context.Response.Headers.SetCookie.ToString());
        Assert.Empty(fixture.IssuedSessions);
        Assert.Equal(Email, fixture.CompletedRequest?.ExpectedEmail);
        Assert.False(fixture.CompletedRequest!.RecoveryOnly);
    }

    [Fact]
    public async Task LoginStillRejectsVerifiedOwnerBehindAnEarlierPendingLink()
    {
        using Fixture fixture = new();
        fixture.AddEmail("subject.pending", "pending_verification");
        fixture.AddEmail(AccountSubject, "verified");

        Assert.IsType<ConflictObjectResult>(await fixture.Controller.CompleteEmail("ticket", Email, CancellationToken.None));

        fixture.AssertNoIssuedSession();
        Assert.Null(fixture.Accounts.GetBySubject(IdentitySubjectDerivation.FromEmail(Email)));
        Assert.Single(fixture.Store.LinkedIdentities, link => link.Status == "verified");
    }

    [Fact]
    public async Task LoginCanReverifyItsOwnRevokedAddressWithANewLink()
    {
        using Fixture fixture = new();
        LinkedIdentityDto revoked = fixture.AddEmail(IdentitySubjectDerivation.FromEmail(Email), "revoked");

        Assert.IsType<LocalRedirectResult>(await fixture.Controller.CompleteEmail("ticket", Email, CancellationToken.None));

        LinkedIdentityDto owner = Assert.IsType<LinkedIdentityDto>(fixture.Links.FindLinkedIdentity("email", Email));
        Assert.NotEqual(revoked.IdentityLinkId, owner.IdentityLinkId);
        Assert.Equal(revoked.UserId, owner.UserId);
        Assert.Equal("revoked", fixture.Store.LinkedIdentities.Single(link => link.IdentityLinkId == revoked.IdentityLinkId).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoginRequiresBothConfirmedEmailAndDerivedSubject(bool wrongEmail)
    {
        using Fixture fixture = new();
        fixture.EmailSession = wrongEmail
            ? fixture.EmailSession with { Email = "different@example.com" }
            : fixture.EmailSession with { SubjectId = AccountSubject };

        Assert.IsType<BadRequestObjectResult>(await fixture.Controller.CompleteEmail("ticket", Email, CancellationToken.None));

        fixture.AssertNoIssuedSession();
        Assert.Empty(fixture.Store.LinkedIdentities);
    }

    [Fact]
    public async Task ExpiredOrConsumedSignInTicketCannotEstablishOwnership()
    {
        using Fixture fixture = new();
        fixture.RejectEmailTicket = true;
        LinkedIdentityDto pending = fixture.AddEmail(AccountSubject, "pending_verification");

        ViewResult result = Assert.IsType<ViewResult>(await fixture.Controller.CompleteEmail("expired-ticket", Email, CancellationToken.None));

        Assert.Equal("Magic link expired", Assert.IsType<AuthMessagePageViewModel>(result.Model).Heading);
        Assert.Equal(pending, Assert.Single(fixture.Store.LinkedIdentities));
        fixture.AssertNoIssuedSession();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryEmailTicketDoesNotCreatePrimaryEmailOwnership(bool authenticated)
    {
        using Fixture fixture = new();
        LinkedIdentityDto pending = fixture.AddEmail(AccountSubject, "pending_verification");
        string callback = fixture.EmailLinks.BuildVerificationCallbackPath(fixture.VerificationToken());
        fixture.EmailSession = fixture.EmailSession with { EmailSignInNextPath = callback };
        if (authenticated)
            fixture.AuthenticateAs(AccountSubject);

        Assert.Equal(callback, Assert.IsType<LocalRedirectResult>(
            await fixture.Controller.CompleteEmail("ticket", Email, CancellationToken.None)).Url);

        Assert.Equal(pending, Assert.Single(fixture.Store.LinkedIdentities));
        Assert.Null(fixture.Accounts.GetBySubject(IdentitySubjectDerivation.FromEmail(Email)));
        Assert.Empty(fixture.IssuedSessions);
        Assert.Equal(authenticated, fixture.CompletedRequest?.RecoveryOnly);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("different_email")]
    [InlineData("different_account")]
    public async Task RecoveryTicketRemainsBoundToExpiryEmailAndRequestingAccount(string mismatch)
    {
        using Fixture fixture = new();
        LinkedIdentityDto pending = fixture.AddEmail(AccountSubject, "pending_verification");
        string token = fixture.VerificationToken(
            email: mismatch == "different_email" ? "different@example.com" : Email,
            expired: mismatch == "expired");
        fixture.EmailSession = fixture.EmailSession with { EmailSignInNextPath = fixture.EmailLinks.BuildVerificationCallbackPath(token) };
        if (mismatch == "different_account")
            fixture.AuthenticateAs("subject.other");

        IActionResult result = await fixture.Controller.CompleteEmail("ticket", Email, CancellationToken.None);

        if (mismatch == "different_account")
        {
            Assert.IsType<ConflictObjectResult>(result);
            Assert.True(fixture.CompletedRequest!.RecoveryOnly);
        }
        else
        {
            Assert.IsType<BadRequestObjectResult>(result);
        }
        Assert.Equal(pending, Assert.Single(fixture.Store.LinkedIdentities));
        fixture.AssertNoIssuedSession();
    }

    [Theory]
    [InlineData("pending_verification")]
    [InlineData("verified")]
    public async Task RecoveryConfirmsItsAccountDespiteCompetingPendingRequestWithoutAddingRoles(string status)
    {
        using Fixture fixture = new();
        LinkedIdentityDto competitor = fixture.AddEmail("subject.competitor", "pending_verification");
        LinkedIdentityDto target = fixture.AddEmail(AccountSubject, status);
        fixture.AuthenticateAs(IdentitySubjectDerivation.FromEmail(Email));

        Assert.Equal("/account", Assert.IsType<LocalRedirectResult>(
            await fixture.Controller.CompleteRecoveryEmailLink(fixture.VerificationToken(), CancellationToken.None)).Url);

        Assert.Equal(target.IdentityLinkId, fixture.Links.FindLinkedIdentity("email", Email)?.IdentityLinkId);
        Assert.Equal(competitor, fixture.Store.LinkedIdentities.Single(link => link.IdentityLinkId == competitor.IdentityLinkId));
        IdentitySessionIssueRequest issued = Assert.Single(fixture.IssuedSessions);
        Assert.Equal(AccountSubject, issued.SubjectId);
        Assert.Null(issued.Email);
        Assert.Null(issued.RequestedRoles);
        Assert.Contains("restored-access-token", fixture.Context.Response.Headers.SetCookie.ToString());
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("missing")]
    public async Task RecoveryCallbackCannotRecreateMissingOrRevokedRequest(string state)
    {
        using Fixture fixture = new();
        if (state == "revoked")
            fixture.AddEmail(AccountSubject, state);
        LinkedIdentityDto[] before = fixture.Store.LinkedIdentities.ToArray();
        fixture.AuthenticateAs(IdentitySubjectDerivation.FromEmail(Email));

        Assert.IsType<ConflictObjectResult>(await fixture.Controller.CompleteRecoveryEmailLink(
            fixture.VerificationToken(), CancellationToken.None));

        Assert.Equal(before, fixture.Store.LinkedIdentities.ToArray());
        fixture.AssertNoIssuedSession();
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("different_email")]
    [InlineData("verified_competitor")]
    public async Task RecoveryCallbackRejectsExpiredMismatchedOrAlreadyOwnedEmail(string rejection)
    {
        using Fixture fixture = new();
        fixture.AddEmail(AccountSubject, "pending_verification");
        if (rejection == "verified_competitor")
            fixture.AddEmail("subject.competitor", "verified");
        fixture.AuthenticateAs(IdentitySubjectDerivation.FromEmail(
            rejection == "different_email" ? "different@example.com" : Email));
        LinkedIdentityDto[] before = fixture.Store.LinkedIdentities.ToArray();

        ViewResult result = Assert.IsType<ViewResult>(await fixture.Controller.CompleteRecoveryEmailLink(
            fixture.VerificationToken(expired: rejection == "expired"), CancellationToken.None));

        string heading = Assert.IsType<AuthMessagePageViewModel>(result.Model).Heading;
        Assert.Equal(rejection switch
        {
            "expired" => "Recovery email confirmation expired",
            "different_email" => "Recovery email confirmation failed",
            _ => "Recovery email already linked"
        }, heading);
        Assert.Equal(before, fixture.Store.LinkedIdentities.ToArray());
        fixture.AssertNoIssuedSession();
    }

    [Fact]
    public async Task SupersededRecoveryTicketDoesNotSetBrowserCookie()
    {
        using Fixture fixture = new();
        fixture.AddEmail(AccountSubject, "pending_verification");
        string callback = fixture.EmailLinks.BuildVerificationCallbackPath(fixture.VerificationToken());
        fixture.EmailSession = fixture.EmailSession with { EmailSignInNextPath = callback };
        var account = fixture.Accounts.GetBySubject(AccountSubject)!;
        var fresh = fixture.Links.RecordRecoveryEmail(fixture.Links.PrepareRecoveryEmail(account, Email));

        Assert.IsType<ConflictObjectResult>(await fixture.Controller.CompleteEmail("ticket", Email, CancellationToken.None));
        Assert.Equal(fresh, Assert.Single(fixture.Store.LinkedIdentities));
        fixture.AssertNoIssuedSession();
        Assert.Empty(fixture.Context.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task SupersededTokenCannotVerifyReplacementOrRestoreAccount()
    {
        using Fixture fixture = new();
        var account = fixture.Accounts.EnsureUser(AccountSubject);
        var first = fixture.Links.PrepareRecoveryEmail(account, Email);
        var delayed = fixture.Links.PrepareRecoveryEmail(account, Email);
        string staleToken = fixture.EmailLinks.CreateVerificationToken(AccountSubject, Email, "/account", first.LinkId);
        Assert.Empty(fixture.Store.LinkedIdentities);
        fixture.Links.RecordRecoveryEmail(first);
        Assert.Throws<InvalidOperationException>(() => fixture.Links.RecordRecoveryEmail(delayed));

        var next = fixture.Links.PrepareRecoveryEmail(account, Email);
        var pending = fixture.Links.RecordRecoveryEmail(next);
        Assert.NotEqual(first.LinkId, pending.IdentityLinkId);
        fixture.AuthenticateAs(IdentitySubjectDerivation.FromEmail(Email));
        Assert.IsType<ConflictObjectResult>(await fixture.Controller.CompleteRecoveryEmailLink(
            staleToken, CancellationToken.None));
        Assert.Equal(pending, Assert.Single(fixture.Store.LinkedIdentities));
        fixture.AssertNoIssuedSession();
    }

    [Fact]
    public async Task OldTokenCannotConfirmReissuedLinkAfterRevocation()
    {
        using Fixture fixture = new();
        fixture.AddEmail(AccountSubject, "pending_verification");
        string old = fixture.VerificationToken();
        fixture.AddEmail(AccountSubject, "revoked");
        var fresh = fixture.AddEmail(AccountSubject, "pending_verification");
        fixture.AuthenticateAs(IdentitySubjectDerivation.FromEmail(Email));
        Assert.IsType<ConflictObjectResult>(await fixture.Controller.CompleteRecoveryEmailLink(old, CancellationToken.None));
        Assert.Contains(fresh, fixture.Store.LinkedIdentities);
        fixture.AssertNoIssuedSession();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "auth-email-ownership-tests", Guid.NewGuid().ToString("N"));
        private readonly EphemeralDataProtectionProvider _protection = new();
        private readonly HttpClient _client;
        private string? _currentSubject;
        public DefaultHttpContext Context { get; } = new();
        public CommunityStore Store { get; }
        public AccountService Accounts { get; }
        public IdentityLinkService Links { get; }
        public HubEmailLinkVerificationService EmailLinks { get; }
        public AuthController Controller { get; }
        public IdentitySessionIssueResponse EmailSession { get; set; } = Session(IdentitySubjectDerivation.FromEmail(Email), "email-access-token") with { Email = Email, EmailSignInNextPath = "/home" };
        public EmailAuthCompleteRequest? CompletedRequest { get; private set; }
        public bool RejectEmailTicket { get; set; }
        public List<IdentitySessionIssueRequest> IssuedSessions { get; } = new();

        public Fixture()
        {
            Directory.CreateDirectory(_root);
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CHUMMER_COMMUNITY_STORE_PATH"] = Path.Combine(_root, "community.json"),
                ["CHUMMER_PUBLIC_CANON_ROOT"] = RepoPaths.Root,
                ["IDENTITY_SERVICE_BASE_URL"] = "https://identity.example.test",
                ["IDENTITY_ADMIN_KEY"] = "test-only-admin-key",
                ["CHUMMER_OPERATOR_PARTICIPATION_NOTIFY_ENABLED"] = "false"
            }).Build();
            Store = new(configuration, NullLogger<CommunityStore>.Instance);
            Accounts = new(Store);
            Links = new(Store, Accounts);
            _client = new HttpClient(new Handler(this));
            HubBrowserAuthService browser = new(_client, configuration);
            HubIdentityClient identity = new(_client, configuration);
            EmailLinks = new(_protection);
            PublicCanonFileLoader canon = new(configuration);
            PublicLandingService landing = new(canon, new PublicActionResolver());
            PublicNavigationService navigation = new(canon, new PublicRouteCatalogService(canon));
            PublicReleaseManifestService releases = new(configuration);
            ReleaseSelectionService selection = new(canon);
            HubPageChromeService chrome = new(landing, navigation, releases, selection, new HttpContextAccessor { HttpContext = Context });
            ParticipationOperatorNotificationService notifications = new(_client, Store, configuration);
            Context.Request.Scheme = "https";
            Context.Request.Host = new HostString("chummer.run");
            Controller = new(browser, identity, landing, releases, selection, chrome, google: null!, Accounts, notifications, Links, EmailLinks, NullLogger<AuthController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = Context },
                TempData = new TempDataDictionary(Context, new EmptyTempDataProvider())
            };
        }

        public LinkedIdentityDto AddEmail(string subject, string status)
        {
            LinkedIdentityDto link = Links.LinkEmail(new(subject, Email, MakePrimary: false));
            if (status == "verified")
                return Links.ConfirmIdentityLink(new(subject, link.IdentityLinkId));
            if (status == "revoked")
            {
                using (Store.Enter())
                {
                    int index = Store.LinkedIdentities.FindIndex(candidate => candidate.IdentityLinkId == link.IdentityLinkId);
                    link = link with { Status = "revoked", VerifiedAtUtc = DateTimeOffset.UtcNow };
                    Store.LinkedIdentities[index] = link;
                    Store.PersistLocked();
                }
            }
            return link;
        }

        public string VerificationToken(string email = Email, bool expired = false)
        {
            string? userId = Accounts.GetBySubject(AccountSubject)?.UserId;
            string linkId = Store.LinkedIdentities.LastOrDefault(link => link.UserId == userId &&
                link.ProviderSubject == email)?.IdentityLinkId ?? "missing-link";
            return expired
                ? _protection.CreateProtector("chummer.hub.email-link").Protect(JsonSerializer.Serialize(
                    new HubEmailLinkVerificationPayload(AccountSubject, email, "/account", DateTimeOffset.UtcNow.AddMinutes(-1), linkId)))
                : EmailLinks.CreateVerificationToken(AccountSubject, email, "/account", linkId);
        }

        public void AuthenticateAs(string subject)
        {
            _currentSubject = subject;
            Context.Request.Headers.Cookie = $"{HubBrowserAuthConstants.AccessTokenCookieName}=current-access-token";
        }

        public void AssertNoIssuedSession()
        {
            Assert.Empty(IssuedSessions);
            Assert.DoesNotContain("email-access-token", Context.Response.Headers.SetCookie.ToString());
            Assert.DoesNotContain("restored-access-token", Context.Response.Headers.SetCookie.ToString());
        }

        private static IdentitySessionIssueResponse Session(string subject, string accessToken)
            => new("session", subject, "Runner", null, ["player"], accessToken, "refresh", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

        private sealed class Handler(Fixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri!.AbsolutePath;
                if (path == "/api/v1/identity/email/complete")
                {
                    fixture.CompletedRequest = await request.Content!.ReadFromJsonAsync<EmailAuthCompleteRequest>(cancellationToken);
                    return fixture.RejectEmailTicket
                        ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(fixture.EmailSession) };
                }
                if (path == "/api/v1/identity/introspect")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(
                        new IdentityIntrospectionResponse(fixture._currentSubject is not null, "current", fixture._currentSubject, ["player"], DateTimeOffset.UtcNow.AddHours(1))) };
                if (path.StartsWith("/api/v1/identity/subjects/", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (path == "/api/v1/identity/sessions/revoke")
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                if (path == "/api/v1/identity/sessions")
                {
                    IdentitySessionIssueRequest issued = (await request.Content!.ReadFromJsonAsync<IdentitySessionIssueRequest>(cancellationToken))!;
                    fixture.IssuedSessions.Add(issued);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Session(issued.SubjectId, "restored-access-token")) };
                }
                throw new InvalidOperationException($"Unexpected HTTP request in email ownership test: {path}");
            }
        }

        private sealed class EmptyTempDataProvider : ITempDataProvider
        {
            public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
            public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
        }

        public void Dispose()
        {
            _client.Dispose();
            Store.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
