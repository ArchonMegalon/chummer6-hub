using Chummer.Run.Api.Services;
using Chummer.Run.Api.Services.Community;
using Chummer.Run.Api.ViewModels;
using Chummer.Run.Contracts.Community;
using Chummer.Run.Contracts.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Chummer.Run.Api.Controllers;

[ApiController]
[AutoValidateAntiforgeryToken]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AuthController : Controller
{
    private const int MaxRequestBodyBytes = 16 * 1024;

    private readonly HubBrowserAuthService _browserAuth;
    private readonly HubIdentityClient _identity;
    private readonly PublicLandingService _landing;
    private readonly PublicReleaseManifestService _releases;
    private readonly ReleaseSelectionService _releaseSelection;
    private readonly HubPageChromeService _chrome;
    private readonly HubGoogleAuthService _google;
    private readonly AccountService _accounts;
    private readonly ParticipationOperatorNotificationService _participationNotifications;
    private readonly IdentityLinkService _links;
    private readonly HubEmailLinkVerificationService _emailLinks;
    private readonly ILogger<AuthController> _logger;
    private readonly PlayReviewAccessService _playReviewAccess;

    public AuthController(
        HubBrowserAuthService browserAuth,
        HubIdentityClient identity,
        PublicLandingService landing,
        PublicReleaseManifestService releases,
        ReleaseSelectionService releaseSelection,
        HubPageChromeService chrome,
        HubGoogleAuthService google,
        AccountService accounts,
        ParticipationOperatorNotificationService participationNotifications,
        IdentityLinkService links,
        HubEmailLinkVerificationService emailLinks,
        ILogger<AuthController> logger,
        PlayReviewAccessService? playReviewAccess = null)
    {
        _browserAuth = browserAuth;
        _identity = identity;
        _landing = landing;
        _releases = releases;
        _releaseSelection = releaseSelection;
        _chrome = chrome;
        _google = google;
        _accounts = accounts;
        _participationNotifications = participationNotifications;
        _links = links;
        _emailLinks = emailLinks;
        _logger = logger;
        _playReviewAccess = playReviewAccess ?? new PlayReviewAccessService(new ConfigurationBuilder().Build());
    }

    [HttpPost("/auth/play-review")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ValidateAntiForgeryToken]
    [Consumes("application/x-www-form-urlencoded")]
    [Produces("text/html")]
    public async Task<IActionResult> CompletePlayReview(
        [FromForm] string? username,
        [FromForm] string? password,
        [FromForm] string? next,
        CancellationToken cancellationToken)
    {
        string nextPath = HubBrowserAuthService.SanitizeNextPath(next);
        PlayReviewAuthenticationResult authentication = _playReviewAccess.Authenticate(
            username,
            password,
            HubApiRateLimiterFactory.ResolveClientKey(HttpContext),
            DateTimeOffset.UtcNow);

        if (authentication.Status == PlayReviewAuthenticationStatus.Disabled)
        {
            return NotFound();
        }

        if (authentication.Status == PlayReviewAuthenticationStatus.Throttled)
        {
            int retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(authentication.RetryAfter?.TotalSeconds ?? 1));
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return View("~/Views/Auth/Entry.cshtml", BuildAuthModel(
                nextPath,
                createAccount: false,
                playReviewError: "Too many attempts. Wait a few minutes and try again."));
        }

        if (authentication.Status != PlayReviewAuthenticationStatus.Succeeded || authentication.Principal is null)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return View("~/Views/Auth/Entry.cshtml", BuildAuthModel(
                nextPath,
                createAccount: false,
                playReviewError: "Those review details did not match."));
        }

        try
        {
            PlayReviewAccessPrincipal principal = authentication.Principal;
            var session = await _browserAuth.IssueSessionAsync(
                principal.SubjectId,
                principal.DisplayName,
                email: null,
                requestedRoles: principal.Roles,
                cancellationToken);
            _browserAuth.WriteCookie(Request, Response, session);
            HubUserEnsureResult ensuredUser = _accounts.EnsureUserWithStatus(
                session.SubjectId,
                session.DisplayName,
                email: null);
            await _participationNotifications.NotifyAccountOpenedIfNeededAsync(
                ensuredUser.User,
                email: null,
                nextPath,
                authProviderFamily: "play_review",
                accountCreated: ensuredUser.Created,
                cancellationToken);
        }
        catch (HubBrowserAuthUnavailableException ex)
        {
            _logger.LogWarning(ex, "Play review access could not issue a browser session.");
            return BuildAuthMessage(
                chromeTitle: "Review sign-in unavailable",
                chromeDescription: "Chummer could not finish the Play review sign-in.",
                currentPath: "/login",
                heading: "Review sign-in is unavailable",
                supportLine: "Chummer could not finish this sign-in right now. Try again in a moment.",
                notice: null,
                primaryLabel: "Try again",
                primaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}",
                secondaryLabel: "Return home",
                secondaryHref: "/");
        }

        return LocalRedirect(nextPath);
    }

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        Response.OnStarting(static state =>
        {
            ApplyNoStoreHeaders(((HttpResponse)state).Headers);
            return Task.CompletedTask;
        }, Response);
        base.OnActionExecuting(context);
    }

    [HttpGet("/login")]
    [Produces("text/html")]
    public async Task<IActionResult> LoginPage([FromQuery] string? next, CancellationToken cancellationToken)
    {
        var nextPath = HubBrowserAuthService.SanitizeNextPath(next);
        var sessionState = await ResolveAuthEntrySessionStateAsync(cancellationToken);
        if (sessionState == AuthEntrySessionState.Authenticated)
        {
            return LocalRedirect(nextPath);
        }
        if (sessionState == AuthEntrySessionState.Unavailable)
        {
            return BuildAuthMessage(
                chromeTitle: "Sign-in unavailable",
                chromeDescription: "Hub could not confirm the current browser session right now.",
                currentPath: "/login",
                heading: "Sign-in is unavailable right now",
                supportLine: "Chummer could not confirm the current browser session. Try again in a moment.",
                notice: null,
                primaryLabel: "Return home",
                primaryHref: "/",
                secondaryLabel: "Try sign-in again",
                secondaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}");
        }

        if (!HasInteractiveAuthEntry() && !ShouldRenderScopedAuthEntryWithoutInteractiveMethods(nextPath))
        {
            return BuildNoAuthEntryMethodsMessage(currentPath: "/login", nextPath: nextPath, createAccount: false);
        }

        return View("~/Views/Auth/Entry.cshtml", BuildAuthModel(
            nextPath,
            createAccount: false));
    }

    [HttpGet("/signup")]
    [Produces("text/html")]
    public async Task<IActionResult> SignupPage([FromQuery] string? next, CancellationToken cancellationToken)
    {
        var nextPath = HubBrowserAuthService.SanitizeNextPath(next);
        var sessionState = await ResolveAuthEntrySessionStateAsync(cancellationToken);
        if (sessionState == AuthEntrySessionState.Authenticated)
        {
            return LocalRedirect(nextPath);
        }
        if (sessionState == AuthEntrySessionState.Unavailable)
        {
            return BuildAuthMessage(
                chromeTitle: "Account creation unavailable",
                chromeDescription: "Hub could not confirm the current browser session right now.",
                currentPath: "/signup",
                heading: "Account creation is unavailable right now",
                supportLine: "Chummer could not confirm the current browser session. Try again in a moment.",
                notice: null,
                primaryLabel: "Return home",
                primaryHref: "/",
                secondaryLabel: "Try account creation again",
                secondaryHref: $"/signup?next={Uri.EscapeDataString(nextPath)}");
        }

        if (!HasInteractiveAuthEntry() && !ShouldRenderScopedAuthEntryWithoutInteractiveMethods(nextPath))
        {
            return BuildNoAuthEntryMethodsMessage(currentPath: "/signup", nextPath: nextPath, createAccount: true);
        }

        return View("~/Views/Auth/Entry.cshtml", BuildAuthModel(
            nextPath,
            createAccount: true));
    }

    [HttpPost("/auth/email/start")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ValidateAntiForgeryToken]
    [Consumes("application/x-www-form-urlencoded")]
    [Produces("text/html")]
    public async Task<IActionResult> StartEmail([FromForm] string? email, [FromForm] string? displayName, [FromForm] string? next, CancellationToken cancellationToken)
    {
        if (!EmailAuthStartRequest.IsSingleMailbox(email))
        {
            return BadRequest("Enter a single email address.");
        }
        email = email!.Trim();

        var nextPath = HubBrowserAuthService.SanitizeNextPath(next);
        // Only the authenticated Account Links flow creates recovery tickets.
        if (nextPath.StartsWith("/auth/email/link/", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Start email verification from your account settings.");
        var nextTarget = DescribeNextTarget(nextPath);
        var emailEntryAvailability = ResolveEmailEntryAvailability();
        if (!emailEntryAvailability.Enabled)
        {
            return BuildAuthMessage(
                chromeTitle: "Email sign-in unavailable",
                chromeDescription: "Email sign-in is not sending messages from this host right now.",
                currentPath: "/login",
                heading: "Email sign-in is unavailable",
                supportLine: BuildEmailSignInUnavailableSupportLine(emailEntryAvailability.DeliveryMode, emailEntryAvailability.PreviewNote),
                notice: $"Requested return: {nextTarget}",
                primaryLabel: _google.IsConfigured() ? "Continue with Google" : "Return to sign in",
                primaryHref: _google.IsConfigured()
                    ? $"/auth/google/start?next={Uri.EscapeDataString(nextPath)}"
                    : $"/login?next={Uri.EscapeDataString(nextPath)}",
                secondaryLabel: "Use a different email",
                secondaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}",
                stateLabel: "Email unavailable",
                highlights:
                [
                    IsEmailStartStopped(emailEntryAvailability.DeliveryMode)
                        ? "Chummer is not sending sign-in emails on this host right now."
                        : "Chummer could not send the sign-in email on this host right now.",
                    $"After sign-in is restored, Chummer still returns to {nextTarget}.",
                    _google.IsConfigured()
                        ? "Google remains available as the non-email sign-in path on this host."
                        : "Try the email path again later if you still need it on this host."
                ]);
        }

        var started = default(Chummer.Run.Contracts.Identity.EmailAuthStartResponse)!;
        try
        {
            started = await _browserAuth.StartEmailEntryAsync(email, displayName, nextPath, cancellationToken);
        }
        catch (HubBrowserAuthUnavailableException ex)
        {
            _logger.LogWarning(ex, "Email sign-in could not be started for {Email}.", email);
            return BuildAuthMessage(
                chromeTitle: "Email sign-in unavailable",
                chromeDescription: "The email sign-in flow could not be started right now.",
                currentPath: "/login",
                heading: "Email sign-in is unavailable",
                supportLine: "Chummer could not start the email sign-in step right now. Try again in a moment or use Google if it is available on this host.",
                notice: null,
                primaryLabel: _google.IsConfigured() ? "Continue with Google" : "Return to sign in",
                primaryHref: _google.IsConfigured()
                    ? $"/auth/google/start?next={Uri.EscapeDataString(nextPath)}"
                    : $"/login?next={Uri.EscapeDataString(nextPath)}",
                secondaryLabel: "Use a different email",
                secondaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}");
        }

        if (started.DeliveryMode == "email_start_rate_limited")
        {
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return BuildAuthMessage(
                chromeTitle: "Please wait", chromeDescription: "Chummer limits sign-in emails.",
                currentPath: "/login", heading: "Please wait before requesting another link",
                supportLine: "Check your inbox and spam folder for the previous link. You can try again later.",
                notice: null, primaryLabel: "Return to sign in", primaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}",
                secondaryLabel: "Return home", secondaryHref: "/");
        }
        if (IsEmailDeliveryUnavailable(started.DeliveryMode))
        {
            return BuildAuthMessage(
                chromeTitle: "Email sign-in unavailable",
                chromeDescription: "Email sign-in is not sending messages from this host right now.",
                currentPath: "/login",
                heading: "Email sign-in is unavailable",
                supportLine: BuildEmailSignInUnavailableSupportLine(started.DeliveryMode, started.PreviewNote),
                notice: $"Requested return: {nextTarget}",
                primaryLabel: _google.IsConfigured() ? "Continue with Google" : "Return to sign in",
                primaryHref: _google.IsConfigured()
                    ? $"/auth/google/start?next={Uri.EscapeDataString(nextPath)}"
                    : $"/login?next={Uri.EscapeDataString(nextPath)}",
                secondaryLabel: "Use a different email",
                secondaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}",
                stateLabel: "Email unavailable",
                highlights:
                [
                    IsEmailStartStopped(started.DeliveryMode)
                        ? "Chummer is not sending sign-in emails on this host right now."
                        : "Chummer could not send the sign-in email on this host right now.",
                    $"After sign-in is restored, Chummer still returns to {nextTarget}.",
                    _google.IsConfigured()
                        ? "Google remains available as the non-email sign-in path on this host."
                        : "Try the email path again later if you still need it on this host."
                ]);
        }

        bool inlinePreviewAllowed = string.Equals(started.DeliveryMode, "preview_inline_link", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(started.TicketId)
            && HubBrowserAuthService.ShouldExposeInlinePreviewLink(Request);
        string supportLine = inlinePreviewAllowed
            ? $"{started.PreviewNote} After confirmation, Chummer returns to {nextTarget}."
            : string.Equals(started.DeliveryMode, "preview_inline_link", StringComparison.OrdinalIgnoreCase)
                ? $"Email delivery is not available on this host right now. Try again later or use Google. Chummer will still return to {nextTarget}."
                : $"{started.PreviewNote} After confirmation, Chummer returns to {nextTarget}.";
        var model = new AuthMessagePageViewModel(
            Chrome: _chrome.BuildPublicChrome("Open your email", "Finish the magic-link step and come back to your account.", "/login"),
            Heading: "Open your email",
            SupportLine: supportLine,
            Notice: started.Email,
            PrimaryLabel: inlinePreviewAllowed
                ? "Open confirmation link"
                : string.Equals(started.DeliveryMode, "preview_inline_link", StringComparison.OrdinalIgnoreCase) && _google.IsConfigured()
                    ? "Continue with Google"
                    : "Return to sign in",
            PrimaryHref: inlinePreviewAllowed
                ? $"/auth/email/callback?ticket={Uri.EscapeDataString(started.TicketId)}&next={Uri.EscapeDataString(nextPath)}"
                : string.Equals(started.DeliveryMode, "preview_inline_link", StringComparison.OrdinalIgnoreCase) && _google.IsConfigured()
                    ? $"/auth/google/start?next={Uri.EscapeDataString(nextPath)}"
                : $"/login?next={Uri.EscapeDataString(nextPath)}",
            SecondaryLabel: "Use a different email",
            SecondaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}",
            StateLabel: "Magic link sent",
            Highlights:
            [
                $"Link expires {started.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC.",
                inlinePreviewAllowed
                    ? "Open it in this browser when you can."
                    : "Open the link and confirm your email address. Check your spam folder if it doesn’t arrive.",
                $"After confirmation, Chummer returns to {nextTarget}."
            ]);
        return View("~/Views/Auth/Message.cshtml", model);
    }

    [HttpGet("/auth/email/callback")]
    public IActionResult ConfirmEmail([FromQuery] string? ticket)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 128) return BadRequest("Invalid email link.");
        // A mail scanner or link preview must never consume a ticket or sign in.
        return View("~/Views/Auth/ConfirmEmail.cshtml", ticket);
    }

    [HttpPost("/auth/email/callback")]
    [ValidateAntiForgeryToken]
    [Consumes("application/x-www-form-urlencoded")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    public async Task<IActionResult> CompleteEmail([FromForm] string? ticket, [FromForm] string? email, CancellationToken cancellationToken)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 128 || !EmailAuthStartRequest.IsSingleMailbox(email))
            return BadRequest("Enter the email address that received this link.");
        var entryState = await ResolveAuthEntrySessionStateAsync(cancellationToken);
        if (entryState == AuthEntrySessionState.Unavailable) return StatusCode(StatusCodes.Status503ServiceUnavailable);
        var nextPath = "/home";
        var session = default(Chummer.Run.Contracts.Identity.IdentitySessionIssueResponse)!;
        try
        {
            session = await _browserAuth.CompleteEmailEntryAsync(
                ticket, cancellationToken, email!.Trim(), recoveryOnly: entryState == AuthEntrySessionState.Authenticated);
        }
        catch (HubBrowserAuthRequestFailedException ex) when (ex.StatusCode == StatusCodes.Status400BadRequest
            && entryState == AuthEntrySessionState.Authenticated)
        {
            return Conflict("You’re signed in. To sign in with a different address, sign out and reopen the link.");
        }
        catch (HubBrowserAuthRequestFailedException ex) when (ex.StatusCode == StatusCodes.Status400BadRequest)
        {
            var nextTarget = DescribeNextTarget(nextPath);
            return BuildAuthMessage(
                chromeTitle: "Magic link expired",
                chromeDescription: "The Chummer email confirmation link is no longer valid.",
                currentPath: "/login",
                heading: "Magic link expired",
                supportLine: "That link is missing, invalid, or too old to finish the sign-in step. Start again and Chummer will issue a fresh one.",
                notice: $"Requested return: {nextTarget}",
                primaryLabel: "Send a fresh link",
                primaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}",
                secondaryLabel: "Create account instead",
                secondaryHref: $"/signup?next={Uri.EscapeDataString(nextPath)}",
                stateLabel: "Confirmation expired",
                highlights:
                [
                    "The old confirmation link cannot be reused.",
                    $"A fresh link will still return you to {nextTarget}.",
                    "If you switched devices, open the new link in the browser you want to keep signed in."
                ]);
        }
        catch (HubBrowserAuthUnavailableException ex)
        {
            _logger.LogWarning(ex, "Email sign-in callback could not be completed.");
            return BuildAuthMessage(
                chromeTitle: "Email sign-in unavailable",
                chromeDescription: "The email sign-in callback could not be completed right now.",
                currentPath: "/login",
                heading: "Email sign-in could not be completed",
                supportLine: "Chummer could not finish the email sign-in step right now. Start again from sign in and use a fresh link.",
                notice: null,
                primaryLabel: "Return to sign in",
                primaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}",
                secondaryLabel: "Create account",
                secondaryHref: $"/signup?next={Uri.EscapeDataString(nextPath)}");
        }

        nextPath = HubBrowserAuthService.SanitizeNextPath(session.EmailSignInNextPath);
        if (!string.Equals(session.Email, email!.Trim(), StringComparison.OrdinalIgnoreCase)
            || session.SubjectId != IdentitySubjectDerivation.FromEmail(email))
            return BadRequest("The sign-in email could not be verified.");

        var isRecoveryVerification = nextPath.StartsWith("/auth/email/link/callback?", StringComparison.OrdinalIgnoreCase);
        if (isRecoveryVerification)
        {
            const string prefix = "/auth/email/link/callback?token=";
            if (!nextPath.StartsWith(prefix, StringComparison.Ordinal))
                return BadRequest("Invalid email verification link.");
            try
            {
                var verification = _emailLinks.ReadVerificationToken(nextPath[prefix.Length..]);
                if (!_emailLinks.MatchesVerifiedEmailSubject(verification, session.SubjectId))
                    return BadRequest("This link does not match the email address.");
                if (!_links.IsCurrentRecoveryEmail(verification.AccountSubjectId, verification.Email, verification.IdentityLinkId))
                    return Conflict("This recovery email request changed. Start again from your account settings.");
                if (entryState == AuthEntrySessionState.Authenticated)
                {
                    var current = await _identity.RequireSubjectAsync(Request, cancellationToken);
                    if (current.SubjectId != verification.AccountSubjectId)
                        return Conflict("Return to the account that requested email verification.");
                }
            }
            catch (InvalidOperationException)
            {
                return BadRequest("Email verification expired. Start again from your account settings.");
            }
            catch (HubRequestAuthException)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }
        else
        {
            if (entryState != AuthEntrySessionState.Guest)
                return Conflict("You’re already signed in. Sign out before using an email link.");
            HubUserEnsureResult ensuredUser;
            try
            {
                ensuredUser = _links.AcceptVerifiedEmailSignIn(session.SubjectId, session.DisplayName, session.Email!);
            }
            catch (InvalidOperationException)
            {
                return Conflict("This email could not be linked. Start again using the account’s original sign-in method.");
            }

            await _participationNotifications.NotifyAccountOpenedIfNeededAsync(
                ensuredUser.User,
                session.Email,
                nextPath,
                authProviderFamily: "email",
                accountCreated: ensuredUser.Created,
                cancellationToken);
        }

        _browserAuth.WriteCookie(Request, Response, session);
        return LocalRedirect(nextPath);
    }

    [HttpGet("/auth/email/link/callback")]
    public async Task<IActionResult> CompleteRecoveryEmailLink([FromQuery] string? token, CancellationToken cancellationToken)
    {
        HubEmailLinkVerificationPayload payload;
        try
        {
            payload = _emailLinks.ReadVerificationToken(token ?? string.Empty);
        }
        catch (InvalidOperationException)
        {
            return View("~/Views/Auth/Message.cshtml", new AuthMessagePageViewModel(
                Chrome: _chrome.BuildPublicChrome("Recovery email confirmation expired", "The recovery-email confirmation token was missing, expired, or invalid.", "/account"),
                Heading: "Recovery email confirmation expired",
                SupportLine: "Start the recovery-email step again from your account settings.",
                Notice: null,
                PrimaryLabel: "Open account",
                PrimaryHref: "/account",
                SecondaryLabel: "Return home",
                SecondaryHref: "/home"));
        }

        AuthenticatedHubSubject verifiedEmailSubject;
        try
        {
            verifiedEmailSubject = await _identity.RequireSubjectAsync(Request, cancellationToken);
        }
        catch (HubRequestAuthException ex) when (ex.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
        {
            return View("~/Views/Auth/Message.cshtml", new AuthMessagePageViewModel(
                Chrome: _chrome.BuildPublicChrome("Recovery email confirmation failed", "The confirmation email was opened without an active confirmed-email session.", "/login"),
                Heading: "Recovery email confirmation failed",
                SupportLine: "Open the confirmation email again from the same browser so Chummer can finish linking the recovery address.",
                Notice: null,
                PrimaryLabel: "Open account",
                PrimaryHref: "/account",
                SecondaryLabel: "Sign in",
                SecondaryHref: "/login?next=/account"));
        }
        catch (HubRequestAuthException ex)
        {
            _logger.LogWarning(ex, "Recovery email confirmation could not confirm the active identity session.");
            return BuildAuthMessage(
                chromeTitle: "Recovery email unavailable",
                chromeDescription: "The recovery-email confirmation flow could not confirm the active identity session right now.",
                currentPath: "/account",
                heading: "Recovery email confirmation is unavailable",
                supportLine: "Chummer could not confirm the active sign-in session for recovery-email confirmation right now. Start again from Account.",
                notice: null,
                primaryLabel: "Open account",
                primaryHref: "/account",
                secondaryLabel: "Return home",
                secondaryHref: "/home");
        }

        if (!_emailLinks.MatchesVerifiedEmailSubject(payload, verifiedEmailSubject.SubjectId))
        {
            await TryClearBrowserSessionAsync(cancellationToken);
            return View("~/Views/Auth/Message.cshtml", new AuthMessagePageViewModel(
                Chrome: _chrome.BuildPublicChrome("Recovery email confirmation failed", "The browser session did not match the recovery email that was confirmed.", "/account"),
                Heading: "Recovery email confirmation failed",
                SupportLine: "That confirmation link was completed under a different email identity than the one Chummer expected.",
                Notice: null,
                PrimaryLabel: "Open account",
                PrimaryHref: "/account",
                SecondaryLabel: "Return home",
                SecondaryHref: "/home"));
        }

        var accountUser = _accounts.GetBySubject(payload.AccountSubjectId);
        if (accountUser is null)
        {
            await TryClearBrowserSessionAsync(cancellationToken);
            return Conflict("This recovery email could not be confirmed. Start again from your account settings.");
        }
        var existingEmailLink = _links.FindLinkedIdentity("email", payload.Email);
        if (existingEmailLink is not null
            && !string.Equals(existingEmailLink.UserId, accountUser.UserId, StringComparison.OrdinalIgnoreCase))
        {
            await TryClearBrowserSessionAsync(cancellationToken);
            return View("~/Views/Auth/Message.cshtml", new AuthMessagePageViewModel(
                Chrome: _chrome.BuildPublicChrome("Recovery email already linked", "That recovery email now belongs to a different Chummer account.", "/account"),
                Heading: "Recovery email already linked",
                SupportLine: "Chummer will not relink that confirmed email because it is already attached to another account.",
                Notice: null,
                PrimaryLabel: "Open account",
                PrimaryHref: "/account",
                SecondaryLabel: "Return home",
                SecondaryHref: "/home"));
        }

        try
        {
            _links.ConfirmEmailLink(payload.AccountSubjectId, payload.Email, payload.IdentityLinkId);
        }
        catch (InvalidOperationException)
        {
            await TryClearBrowserSessionAsync(cancellationToken);
            return Conflict("This recovery email could not be confirmed. Start again from your account settings.");
        }

        try
        {
            await _browserAuth.RevokeCookieSessionAsync(Request, cancellationToken);
            var restoredSession = await _browserAuth.IssueSessionAsync(
                payload.AccountSubjectId,
                displayName: accountUser.DisplayName,
                email: null,
                requestedRoles: null,
                cancellationToken);
            _browserAuth.WriteCookie(Request, Response, restoredSession);
        }
        catch (HubBrowserAuthUnavailableException ex)
        {
            _logger.LogWarning(ex, "Recovery email confirmation could not restore the primary Hub session for {SubjectId}.", payload.AccountSubjectId);
            return BuildAuthMessage(
                chromeTitle: "Recovery email unavailable",
                chromeDescription: "The recovery-email confirmation flow could not finish the signed-in browser session right now.",
                currentPath: "/account",
                heading: "Recovery email confirmation is unavailable",
                supportLine: "Chummer confirmed the recovery email but could not finish the signed-in browser session right now. Return to Account and try the final step again.",
                notice: null,
                primaryLabel: "Open account",
                primaryHref: "/account",
                secondaryLabel: "Return home",
                secondaryHref: "/home");
        }

        return LocalRedirect(HubBrowserAuthService.SanitizeNextPath(payload.NextPath));
    }

    [HttpGet("/auth/google/start")]
    public IActionResult GoogleStart([FromQuery] string? next)
    {
        var nextPath = HubBrowserAuthService.SanitizeNextPath(next);
        if (!_google.IsConfigured())
        {
            var fallbackAction = ResolveNonGoogleAuthAction(nextPath);
            var model = new AuthMessagePageViewModel(
                Chrome: _chrome.BuildPublicChrome("Google unavailable", _google.DisabledReason() ?? "Google sign-in is unavailable on this host.", "/login"),
                Heading: "Google sign-in is unavailable",
                SupportLine: _google.DisabledReason() ?? "Google sign-in is unavailable on this host.",
                Notice: null,
                PrimaryLabel: fallbackAction.PrimaryLabel,
                PrimaryHref: fallbackAction.PrimaryHref,
                SecondaryLabel: "Create account",
                SecondaryHref: $"/signup?next={Uri.EscapeDataString(nextPath)}");
            return View("~/Views/Auth/Message.cshtml", model);
        }

        _google.ClearStateCookie(Request, Response);
        var challenge = _google.CreateChallenge(Request, nextPath);
        Response.Cookies.Append(
            HubGoogleAuthConstants.StateCookieName,
            challenge.StateCookieValue,
            _google.BuildStateCookie(Request, DateTimeOffset.UtcNow.AddMinutes(10)));
        return Redirect(challenge.RedirectUrl);
    }

    [HttpGet("/auth/google/sign-in")]
    public IActionResult LegacyGoogleSignIn([FromQuery] string? next)
    {
        var nextPath = HubBrowserAuthService.SanitizeNextPath(next);
        return Redirect($"/auth/google/start?next={Uri.EscapeDataString(nextPath)}");
    }

    [HttpGet("/auth/google/link")]
    public async Task<IActionResult> GoogleLinkStart([FromQuery] string? next, CancellationToken cancellationToken)
    {
        var nextPath = HubBrowserAuthService.SanitizeNextPath(next, "/account");
        AuthenticatedHubSubject subject;
        try
        {
            subject = await _identity.RequireSubjectAsync(Request, cancellationToken);
        }
        catch (HubRequestAuthException ex) when (ex.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
        {
            return Redirect($"/login?next={Uri.EscapeDataString(nextPath)}");
        }
        catch (HubRequestAuthException ex)
        {
            _logger.LogWarning(ex, "Google account linking could not confirm the current Hub session.");
            return BuildAuthMessage(
                chromeTitle: "Google link unavailable",
                chromeDescription: "Hub could not confirm the current signed-in session for Google linking.",
                currentPath: "/account",
                heading: "Google account linking is unavailable",
                supportLine: "Chummer could not confirm the current signed-in session for Google linking right now. Open Account and try again in a moment.",
                notice: null,
                primaryLabel: "Open account",
                primaryHref: nextPath,
                secondaryLabel: "Return home",
                secondaryHref: "/home");
        }

        if (!_google.IsConfigured())
        {
            var fallbackAction = ResolveNonGoogleAuthAction(nextPath);
            return View("~/Views/Auth/Message.cshtml", new AuthMessagePageViewModel(
                Chrome: _chrome.BuildPublicChrome("Google unavailable", _google.DisabledReason() ?? "Google sign-in is unavailable on this host.", "/account"),
                Heading: "Google sign-in is unavailable",
                SupportLine: _google.DisabledReason() ?? "Google sign-in is unavailable on this host.",
                Notice: null,
                PrimaryLabel: "Open account",
                PrimaryHref: nextPath,
                SecondaryLabel: fallbackAction.PrimaryLabel,
                SecondaryHref: fallbackAction.PrimaryHref));
        }

        _google.ClearStateCookie(Request, Response);
        var challenge = _google.CreateLinkChallenge(Request, subject.SubjectId, nextPath);
        Response.Cookies.Append(
            HubGoogleAuthConstants.StateCookieName,
            challenge.StateCookieValue,
            _google.BuildStateCookie(Request, DateTimeOffset.UtcNow.AddMinutes(10)));
        return Redirect(challenge.RedirectUrl);
    }

    [HttpGet("/auth/google/callback")]
    public async Task<IActionResult> GoogleCallback(CancellationToken cancellationToken)
    {
        GoogleAuthCompletionResult result;
        try
        {
            result = await _google.CompleteAsync(Request, Request.Query, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Google sign-in callback failed.");
            result = new GoogleAuthCompletionResult(
                Session: null,
                NextPath: "/home",
                ErrorTitle: "Google sign-in failed",
                ErrorDetail: "Chummer could not complete your Google sign-in right now. Start the flow again in a moment.");
        }

        _google.ClearStateCookie(Request, Response);

        if (result.MergeCandidate is not null)
        {
            _logger.LogInformation(
                "Google sign-in callback produced a merge confirmation instead of a direct session.");
            var mergeModel = new GoogleMergePageViewModel(
                Chrome: _chrome.BuildPublicChrome("Confirm account link", "Google found a confirmed email that already belongs to a Chummer account.", "/login"),
                ExistingDisplayName: result.MergeCandidate.ExistingDisplayName,
                VerifiedEmail: result.MergeCandidate.VerifiedEmail,
                NextPath: result.MergeCandidate.NextPath,
                MergeToken: result.MergeCandidate.MergeToken);
            return View("~/Views/Auth/GoogleMerge.cshtml", mergeModel);
        }

        if (result.Session is not null)
        {
            _browserAuth.WriteCookie(Request, Response, result.Session);
            HubUserDto user = _accounts.GetBySubject(result.Session.SubjectId)
                ?? _accounts.EnsureUser(result.Session.SubjectId, result.Session.DisplayName, result.Session.Email);
            await _participationNotifications.NotifyAccountOpenedIfNeededAsync(
                user,
                result.Session.Email,
                result.NextPath,
                authProviderFamily: "google",
                accountCreated: result.AccountCreated,
                cancellationToken);
            return LocalRedirect(HubBrowserAuthService.SanitizeNextPath(result.NextPath));
        }

        _logger.LogInformation(
            "Google sign-in callback completed without a Hub session. ErrorTitle {ErrorTitle}.",
            result.ErrorTitle ?? "<none>");

        string continuationNextPath = HubBrowserAuthService.SanitizeNextPath(result.NextPath);
        var callbackAction = ResolveGoogleCallbackFailureAction(continuationNextPath);
        return View("~/Views/Auth/Message.cshtml", new AuthMessagePageViewModel(
            Chrome: _chrome.BuildPublicChrome(result.ErrorTitle ?? "Google sign-in", result.ErrorDetail ?? "Google sign-in did not complete.", "/login"),
            Heading: result.ErrorTitle ?? "Google sign-in failed",
            SupportLine: result.ErrorDetail ?? "Google sign-in did not complete.",
            Notice: null,
            PrimaryLabel: callbackAction.PrimaryLabel,
            PrimaryHref: callbackAction.PrimaryHref,
            SecondaryLabel: "Return to account creation",
            SecondaryHref: $"/signup?next={Uri.EscapeDataString(continuationNextPath)}"));
    }

    [HttpPost("/auth/google/merge")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ConfirmGoogleMerge([FromForm] string? mergeToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mergeToken))
        {
            return BadRequest("mergeToken is required.");
        }

        GoogleAuthCompletionResult result;
        try
        {
            result = await _google.ConfirmMergeAsync(Request, mergeToken, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Google account merge confirmation failed.");
            result = new GoogleAuthCompletionResult(
                Session: null,
                NextPath: "/login?next=/home",
                ErrorTitle: "Google account link failed",
                ErrorDetail: "Chummer could not complete the Google account link right now. Start the flow again in a moment.");
        }

        if (result.Session is not null)
        {
            _browserAuth.WriteCookie(Request, Response, result.Session);
            HubUserDto user = _accounts.GetBySubject(result.Session.SubjectId)
                ?? _accounts.EnsureUser(result.Session.SubjectId, result.Session.DisplayName, result.Session.Email);
            await _participationNotifications.NotifyAccountOpenedIfNeededAsync(
                user,
                result.Session.Email,
                result.NextPath,
                authProviderFamily: "google",
                accountCreated: result.AccountCreated,
                cancellationToken);
            return LocalRedirect(HubBrowserAuthService.SanitizeNextPath(result.NextPath));
        }

        return View("~/Views/Auth/Message.cshtml", new AuthMessagePageViewModel(
            Chrome: _chrome.BuildPublicChrome(result.ErrorTitle ?? "Google account link failed", result.ErrorDetail ?? "The Google account could not be linked.", "/login"),
            Heading: result.ErrorTitle ?? "Google account link failed",
            SupportLine: result.ErrorDetail ?? "The Google account could not be linked.",
            Notice: null,
            PrimaryLabel: "Start over",
            PrimaryHref: "/login?next=/home",
            SecondaryLabel: "Use email instead",
            SecondaryHref: "/login?next=/home"));
    }

    [HttpGet("/logout")]
    public IActionResult LogoutRedirect()
        => Redirect("/");

    [HttpPost("/logout")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        try
        {
            await _browserAuth.RevokeCookieSessionAsync(Request, cancellationToken);
        }
        catch (Exception ex) when (
            ex is HttpRequestException
            or TaskCanceledException
            or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Identity session revoke failed during logout. Clearing the browser cookie locally.");
        }

        _browserAuth.ClearCookie(Request, Response);
        return Redirect("/");
    }

    private async Task<AuthEntrySessionState> ResolveAuthEntrySessionStateAsync(CancellationToken cancellationToken)
    {
        var hasAccessCookie = Request.Cookies.ContainsKey(HubBrowserAuthConstants.AccessTokenCookieName);
        try
        {
            await _identity.RequireSubjectAsync(Request, cancellationToken);
            return AuthEntrySessionState.Authenticated;
        }
        catch (HubRequestAuthException ex) when (ex.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
        {
            if (hasAccessCookie)
            {
                _browserAuth.ClearCookie(Request, Response);
            }

            return AuthEntrySessionState.Guest;
        }
        catch (HubRequestAuthException ex)
        {
            _logger.LogWarning(ex, "Identity check failed while rendering the auth entry page.");
            return hasAccessCookie ? AuthEntrySessionState.Unavailable : AuthEntrySessionState.Guest;
        }
    }

    private ViewResult BuildAuthMessage(
        string chromeTitle,
        string chromeDescription,
        string currentPath,
        string heading,
        string supportLine,
        string? notice,
        string primaryLabel,
        string primaryHref,
        string secondaryLabel,
        string secondaryHref,
        string? stateLabel = null,
        IReadOnlyList<string>? highlights = null)
        => View("~/Views/Auth/Message.cshtml", new AuthMessagePageViewModel(
            Chrome: _chrome.BuildPublicChrome(chromeTitle, chromeDescription, currentPath),
            Heading: heading,
            SupportLine: supportLine,
            Notice: notice,
            PrimaryLabel: primaryLabel,
            PrimaryHref: primaryHref,
            SecondaryLabel: secondaryLabel,
            SecondaryHref: secondaryHref,
            StateLabel: stateLabel,
            Highlights: highlights));

    private async Task TryClearBrowserSessionAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _browserAuth.RevokeCookieSessionAsync(Request, cancellationToken);
        }
        catch (HubBrowserAuthUnavailableException ex)
        {
            _logger.LogWarning(ex, "Hub could not revoke the browser session while rendering an auth failure page. Clearing the cookie locally.");
        }

        _browserAuth.ClearCookie(Request, Response);
    }

    private AuthPageViewModel BuildAuthModel(string nextPath, bool createAccount, string? playReviewError = null)
    {
        _landing.LoadSurface();
        var manifest = _releaseSelection.ApplyAccessPolicy(_releases.LoadManifest());
        var accessPosture = _releaseSelection.BuildPublicAccessPosture(manifest, Request.Headers.UserAgent.ToString(), authenticated: false);
        bool emailEntryEnabled = ResolveEmailEntryAvailability().Enabled;
        bool googleAvailable = _google.IsConfigured();
        bool discord = SocialAvailable("discord");
        bool facebook = SocialAvailable("facebook");
        var presentation = ResolveEntryPresentation(nextPath, createAccount, emailEntryEnabled, googleAvailable);
        if (discord || facebook)
            presentation.SupportLine = "Choose how to sign in. Use the same method to return to your account.";
        var nextTarget = DescribeNextTarget(nextPath);
        var returnLine = $"After this step, Chummer returns to {nextTarget}.";
        return new AuthPageViewModel(
            Chrome: _chrome.BuildPublicChrome(presentation.Heading, presentation.SupportLine, createAccount ? "/signup" : "/login"),
            Eyebrow: presentation.Eyebrow,
            Heading: presentation.Heading,
            SupportLine: presentation.SupportLine,
            ReturnLine: returnLine,
            NextPath: nextPath,
            CreateAccount: createAccount,
            EmailEntryEnabled: emailEntryEnabled,
            GoogleAvailable: googleAvailable,
            GoogleUnavailableReason: _google.DisabledReason(),
            GoogleStartHref: $"/auth/google/start?next={Uri.EscapeDataString(nextPath)}",
            PlayReviewAccessAvailable: _playReviewAccess.Enabled,
            PlayReviewError: playReviewError,
            DiscordStartHref: discord ? $"/auth/discord/start?next={Uri.EscapeDataString(nextPath)}" : null,
            FacebookStartHref: facebook ? $"/auth/facebook/start?next={Uri.EscapeDataString(nextPath)}" : null,
            SocialSignInFailed: Request.Query["social"] == "failed",
            AccessPosture: accessPosture);
    }

    private IActionResult BuildNoAuthEntryMethodsMessage(string currentPath, string nextPath, bool createAccount)
    {
        if (ShouldRenderScopedAuthEntryWithoutInteractiveMethods(nextPath))
        {
            return View("~/Views/Auth/Entry.cshtml", BuildAuthModel(nextPath, createAccount));
        }

        string nextTarget = DescribeNextTarget(nextPath);
        return BuildAuthMessage(
            chromeTitle: createAccount ? "Account creation unavailable" : "Sign-in unavailable",
            chromeDescription: "No sign-in method is available on this host right now.",
            currentPath: currentPath,
            heading: createAccount ? "Account creation is unavailable right now" : "Sign-in is unavailable right now",
            supportLine: "Chummer is not offering email or Google sign-in on this host right now. Try again later.",
            notice: $"Requested return: {nextTarget}",
            primaryLabel: "Return home",
            primaryHref: "/",
            secondaryLabel: createAccount ? "Return to sign in" : "Try sign-in again",
            secondaryHref: $"/login?next={Uri.EscapeDataString(nextPath)}");
    }

    private static bool IsEmailDeliveryUnavailable(string? deliveryMode)
        => deliveryMode is not ("emailit_api_magic_link" or "smtp_magic_link" or "preview_inline_link");

    private static bool IsEmailStartStopped(string? deliveryMode)
        => string.Equals(deliveryMode, "email_start_disabled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(deliveryMode, "email_start_paused", StringComparison.OrdinalIgnoreCase);

    private static string BuildEmailSignInUnavailableSupportLine(string? deliveryMode, string? previewNote = null)
        => string.Equals(deliveryMode, "email_start_paused", StringComparison.OrdinalIgnoreCase)
            ? $"{previewNote ?? "Email sign-in is paused on this host."} Use Google if it is available on this host."
            : string.Equals(deliveryMode, "email_start_disabled", StringComparison.OrdinalIgnoreCase)
            ? "Chummer is not sending sign-in emails on this host right now. Use Google if it is available on this host."
            : "Chummer could not send the sign-in email on this host right now. Use Google if it is available on this host or try again later.";

    internal static (string Eyebrow, string Heading, string SupportLine) ResolveEntryPresentation(string nextPath, bool createAccount)
        => ResolveEntryPresentation(nextPath, createAccount, emailEntryEnabled: true, googleAvailable: true);

    internal static (string Eyebrow, string Heading, string SupportLine) ResolveEntryPresentation(
        string nextPath,
        bool createAccount,
        bool emailEntryEnabled,
        bool googleAvailable)
    {
        if (nextPath.StartsWith("/account/billing", StringComparison.OrdinalIgnoreCase))
        {
            if (!emailEntryEnabled && googleAvailable)
            {
                return ("Supporter", "Supporter", "Google first. Billing stays attached after that step.");
            }

            if (!emailEntryEnabled)
            {
                return ("Supporter", "Supporter", "Sign-in is unavailable on this host right now.");
            }

            return ("Supporter", "Supporter", "Email first. Billing stays attached after this step.");
        }

        if (createAccount)
        {
            if (!emailEntryEnabled && googleAvailable)
            {
                return ("Next", "Claim your copy", "Use Google to claim this copy when you want installs, support, and recovery together.");
            }

            if (!emailEntryEnabled)
            {
                return ("Next", "Claim your copy", "Account creation is unavailable on this host right now.");
            }

            return ("Next", "Claim your copy", "Claim this copy when you want installs, support, and recovery together.");
        }

        if (!emailEntryEnabled && googleAvailable)
        {
            return ("Next", "Open Chummer", "Email sign-in is unavailable on this host right now. Continue with Google instead.");
        }

        if (!emailEntryEnabled)
        {
            return ("Next", "Open Chummer", "Sign-in is unavailable on this host right now.");
        }

        return ("Next", "Open Chummer", "Email first. Google if you prefer.");
    }

    internal static string DescribeNextTarget(string nextPath)
        => nextPath.StartsWith("/downloads", StringComparison.OrdinalIgnoreCase)
            ? "downloads"
            : nextPath.StartsWith("/account/billing", StringComparison.OrdinalIgnoreCase)
                ? "billing"
            : nextPath.StartsWith("/account", StringComparison.OrdinalIgnoreCase)
                ? "account"
                : nextPath.StartsWith("/home", StringComparison.OrdinalIgnoreCase)
                    ? "home"
                    : "the signed-in product";

    private enum AuthEntrySessionState
    {
        Guest,
        Authenticated,
        Unavailable
    }

    private static bool ShouldRenderScopedAuthEntryWithoutInteractiveMethods(string nextPath)
        => nextPath.StartsWith("/account/billing", StringComparison.OrdinalIgnoreCase);

    private static void ApplyNoStoreHeaders(IHeaderDictionary headers)
    {
        headers["Cache-Control"] = "private, no-store, max-age=0";
        headers["CDN-Cache-Control"] = "no-store, max-age=0";
        headers["Cloudflare-CDN-Cache-Control"] = "no-store, max-age=0";
        headers["Surrogate-Control"] = "no-store";
        headers["Pragma"] = "no-cache";
        headers["Expires"] = "0";
    }

    private bool HasInteractiveAuthEntry()
        => ResolveEmailEntryAvailability().Enabled || _google.IsConfigured() || _playReviewAccess.Enabled
            || SocialAvailable("discord") || SocialAvailable("facebook");

    private bool SocialAvailable(string provider)
        => HttpContext?.RequestServices.GetService<IConfiguration>() is { } config
            && HubSocialSignIn.IsConfigured(config, provider);

    private HubEmailSignInAvailability ResolveEmailEntryAvailability()
        => HubEmailSignInPolicy.Resolve(HttpContext?.RequestServices.GetService<IConfiguration>());

    private (string PrimaryLabel, string PrimaryHref) ResolveNonGoogleAuthAction(string nextPath)
    {
        string escapedNext = Uri.EscapeDataString(nextPath);
        return ResolveEmailEntryAvailability().Enabled
            ? ("Continue with email", $"/login?next={escapedNext}")
            : ("Return to sign in", $"/login?next={escapedNext}");
    }

    private (string PrimaryLabel, string PrimaryHref) ResolveGoogleCallbackFailureAction(string nextPath)
    {
        string escapedNext = Uri.EscapeDataString(nextPath);
        return _google.IsConfigured()
            ? ("Try Google again", $"/auth/google/start?next={escapedNext}")
            : ("Return to sign in", $"/login?next={escapedNext}");
    }
}
