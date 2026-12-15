using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Chummer.Run.Contracts.Identity;
using Chummer.Run.Identity.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chummer.Tests;

public sealed class IdentityEmailDeliveryServiceTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void DeliverMagicLinkFailsClosedWhenProviderOrderConfigValueIsBlank(string configuredOrder)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            HttpRequestMessage? capturedRequest = null;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["IDENTITY_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["IDENTITY_EMAIL_PROVIDER_ORDER"] = configuredOrder,
                    ["IDENTITY_EMAILIT_API_KEY"] = "secret-emailit-key",
                    ["IDENTITY_EMAILIT_FROM_EMAIL"] = "concierge@chummer.run",
                    ["IDENTITY_EMAILIT_FROM_NAME"] = "Chummer Concierge",
                    ["CHUMMER_IDENTITY_EMAIL_DELIVERY_STORE_PATH"] = Path.Combine(tempRoot, "identity-email-delivery.json")
                })
                .Build();

            var service = new IdentityEmailDeliveryService(
                configuration,
                NullLogger<IdentityEmailDeliveryService>.Instance,
                new HttpClient(new StubHttpMessageHandler(request =>
                {
                    capturedRequest = request;
                    return new HttpResponseMessage(HttpStatusCode.Accepted)
                    {
                        Content = new StringContent("{\"data\":{\"id\":\"email_123\"}}", Encoding.UTF8, "application/json")
                    };
                })));

            IdentityEmailDeliveryResult result = service.DeliverMagicLink(
                email: "runner@example.invalid",
                displayName: "Runner Demo",
                ticketId: "ticket-emailit-blank-order",
                nextPath: "/home",
                expiresAtUtc: DateTimeOffset.Parse("2026-03-20T10:00:00Z"));

            Assert.False(result.Delivered);
            Assert.Equal("email_delivery_unavailable", result.DeliveryMode);
            Assert.Null(capturedRequest);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void DeliverMagicLinkUsesEmailitCompliantIdempotencyKey()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            HttpRequestMessage? capturedRequest = null;
            string? capturedBody = null;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["IDENTITY_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["IDENTITY_EMAIL_PROVIDER_ORDER"] = "emailit_api",
                    ["IDENTITY_EMAILIT_API_KEY"] = "secret-emailit-key",
                    ["IDENTITY_EMAILIT_FROM_EMAIL"] = "concierge@chummer.run",
                    ["IDENTITY_EMAILIT_FROM_NAME"] = "Chummer Concierge",
                    ["CHUMMER_IDENTITY_EMAIL_DELIVERY_STORE_PATH"] = Path.Combine(tempRoot, "identity-email-delivery.json")
                })
                .Build();

            var service = new IdentityEmailDeliveryService(
                configuration,
                NullLogger<IdentityEmailDeliveryService>.Instance,
                new HttpClient(new StubHttpMessageHandler(request =>
                {
                    capturedRequest = request;
                    capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    return new HttpResponseMessage(HttpStatusCode.Accepted)
                    {
                        Content = new StringContent("{\"data\":{\"id\":\"email_123\"}}", Encoding.UTF8, "application/json")
                    };
                })));

            var delivered = service.DeliverMagicLink(
                email: "runner@example.invalid",
                displayName: "Runner Demo",
                ticketId: "ticket-emailit-123",
                nextPath: "/install/link?code=private-return-parameter",
                expiresAtUtc: DateTimeOffset.Parse("2026-03-20T10:00:00Z"));

            Assert.True(delivered.Delivered);
            Assert.NotNull(capturedRequest);
            Assert.True(capturedRequest!.Headers.TryGetValues("Idempotency-Key", out IEnumerable<string>? values));

            string idempotencyKey = Assert.Single(values!);
            Assert.StartsWith("email_magic_link_", idempotencyKey, StringComparison.Ordinal);
            Assert.DoesNotContain("ticket-emailit-123", idempotencyKey, StringComparison.Ordinal);
            Assert.DoesNotContain(":", idempotencyKey, StringComparison.Ordinal);
            Assert.Matches(new Regex("^[A-Za-z0-9_-]+$"), idempotencyKey);

            Assert.NotNull(capturedBody);
            using JsonDocument json = JsonDocument.Parse(capturedBody!);
            JsonElement meta = json.RootElement.GetProperty("meta");
            Assert.False(meta.TryGetProperty("ticket_id", out _));
            Assert.Equal("magic_link", meta.GetProperty("purpose").GetString());
            Assert.False(meta.TryGetProperty("next_path", out _));
            Assert.DoesNotContain("private-return-parameter", capturedBody);
            Assert.Contains("/auth/email/callback?ticket=ticket-emailit-123", capturedBody);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void DeliverMagicLinkUsesDedicatedRuntimeSecretWithoutInlineApiKey()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            const string secret = "dedicated-runtime-emailit-key";
            string? authorizationParameter = null;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["IDENTITY_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["IDENTITY_EMAIL_PROVIDER_ORDER"] = "emailit_api",
                    ["CHUMMER_IDENTITY_EMAILIT_API_KEY_SECRET"] = secret,
                    ["IDENTITY_EMAILIT_FROM_EMAIL"] = "concierge@chummer.run",
                    ["CHUMMER_IDENTITY_EMAIL_DELIVERY_STORE_PATH"] = Path.Combine(tempRoot, "identity-email-delivery.json")
                })
                .Build();

            var service = new IdentityEmailDeliveryService(
                configuration,
                NullLogger<IdentityEmailDeliveryService>.Instance,
                new HttpClient(new StubHttpMessageHandler(request =>
                {
                    authorizationParameter = request.Headers.Authorization?.Parameter;
                    return new HttpResponseMessage(HttpStatusCode.Accepted)
                    {
                        Content = new StringContent("{\"data\":{\"id\":\"email_secret_123\"}}", Encoding.UTF8, "application/json")
                    };
                })));

            IdentityEmailDeliveryResult result = service.DeliverMagicLink(
                email: "runner@example.invalid",
                displayName: "Runner Demo",
                ticketId: "ticket-dedicated-secret",
                nextPath: "/home",
                expiresAtUtc: DateTimeOffset.Parse("2026-03-20T10:00:00Z"));

            Assert.True(result.Delivered);
            Assert.Equal(secret, authorizationParameter);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void DeliverMagicLinkDoesNotPreviewInlineTicketWhenProductionFlagIsMisconfigured()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Production",
                    ["IDENTITY_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["IDENTITY_UNSAFE_ALLOW_INLINE_EMAIL_PREVIEW_LINKS"] = "true",
                    ["CHUMMER_IDENTITY_EMAIL_DELIVERY_STORE_PATH"] = Path.Combine(tempRoot, "identity-email-delivery.json")
                })
                .Build();

            var service = new IdentityEmailDeliveryService(
                configuration,
                NullLogger<IdentityEmailDeliveryService>.Instance,
                new HttpClient(new StubHttpMessageHandler(_ => throw new InvalidOperationException("No transport should be called."))));

            IdentityEmailDeliveryResult result = service.DeliverMagicLink(
                email: "runner@example.invalid",
                displayName: "Runner Demo",
                ticketId: "ticket-production-preview",
                nextPath: "/home",
                expiresAtUtc: DateTimeOffset.Parse("2026-03-20T10:00:00Z"));

            Assert.False(result.Delivered);
            Assert.Equal("email_delivery_unavailable", result.DeliveryMode);
            Assert.DoesNotContain("development preview callback link", result.PreviewNote, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void DeliverMagicLinkAllowsInlinePreviewOnlyForDevelopmentLoopback()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Development",
                    ["IDENTITY_PUBLIC_BASE_URL"] = "http://localhost:5101",
                    ["IDENTITY_UNSAFE_ALLOW_INLINE_EMAIL_PREVIEW_LINKS"] = "true",
                    ["CHUMMER_IDENTITY_EMAIL_DELIVERY_STORE_PATH"] = Path.Combine(tempRoot, "identity-email-delivery.json")
                })
                .Build();

            var service = new IdentityEmailDeliveryService(
                configuration,
                NullLogger<IdentityEmailDeliveryService>.Instance,
                new HttpClient(new StubHttpMessageHandler(_ => throw new InvalidOperationException("No transport should be called."))));

            IdentityEmailDeliveryResult result = service.DeliverMagicLink(
                email: "runner@example.invalid",
                displayName: "Runner Demo",
                ticketId: "ticket-development-preview",
                nextPath: "/home",
                expiresAtUtc: DateTimeOffset.Parse("2026-03-20T10:00:00Z"));

            Assert.False(result.Delivered);
            Assert.Equal("preview_inline_link", result.DeliveryMode);
            Assert.True(result.ExposeInlinePreviewTicket);
            Assert.Contains("development preview callback link", result.PreviewNote, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void StartEmailEntryRateLimitsImmediateRetryForSameRecipient()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Production",
                    ["IDENTITY_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["IDENTITY_EMAIL_START_ENABLED"] = "true",
                    ["IDENTITY_EMAIL_START_WINDOW_SECONDS"] = "900",
                    ["IDENTITY_EMAIL_START_MAX_ATTEMPTS_PER_WINDOW"] = "10",
                    ["IDENTITY_EMAIL_START_MAX_ATTEMPTS_PER_RECIPIENT_PER_WINDOW"] = "3",
                    ["IDENTITY_EMAIL_START_MIN_SECONDS_BETWEEN_RECIPIENT_ATTEMPTS"] = "120",
                    ["CHUMMER_IDENTITY_STORE_PATH"] = Path.Combine(tempRoot, "identity-store.json"),
                    ["CHUMMER_IDENTITY_EMAIL_DELIVERY_STORE_PATH"] = Path.Combine(tempRoot, "identity-email-delivery.json")
                })
                .Build();
            var delivery = new IdentityEmailDeliveryService(
                configuration,
                NullLogger<IdentityEmailDeliveryService>.Instance,
                new HttpClient(new StubHttpMessageHandler(_ => throw new InvalidOperationException("No transport should be called."))));
            var access = new IdentityAccessService(
                configuration,
                NullLogger<IdentityAccessService>.Instance,
                delivery);

            EmailAuthStartResponse first = access.StartEmailEntry(new EmailAuthStartRequest(
                Email: "runner@example.invalid",
                DisplayName: "Runner Demo",
                NextPath: "/home"));
            EmailAuthStartResponse second = access.StartEmailEntry(new EmailAuthStartRequest(
                Email: "runner@example.invalid",
                DisplayName: "Runner Demo",
                NextPath: "/home"));

            Assert.Equal("email_delivery_unavailable", first.DeliveryMode);
            Assert.Equal("email_start_rate_limited", second.DeliveryMode);
            Assert.Equal(string.Empty, second.TicketId);
            Assert.Contains("cooling down", second.PreviewNote, StringComparison.OrdinalIgnoreCase);

            IdentityEmailDeliveryStatusResponse status = delivery.GetStatus();
            Assert.Contains(
                status.RecentDeliveries,
                item => item.TransportKey == "guardrail"
                        && item.DeliveryMode == "email_start_rate_limited"
                        && item.RecipientEmail == "runner@example.invalid");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void StartEmailEntryCanBeDisabledBeforeDelivery()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Production",
                    ["IDENTITY_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["IDENTITY_EMAIL_START_ENABLED"] = "false",
                    ["CHUMMER_IDENTITY_STORE_PATH"] = Path.Combine(tempRoot, "identity-store.json")
                })
                .Build();
            var delivery = new CountingDelivery();
            var access = new IdentityAccessService(
                configuration,
                NullLogger<IdentityAccessService>.Instance,
                delivery);

            EmailAuthStartResponse response = access.StartEmailEntry(new EmailAuthStartRequest(
                Email: "runner@example.invalid",
                DisplayName: "Runner Demo",
                NextPath: "/home"));

            Assert.Equal("email_start_disabled", response.DeliveryMode);
            Assert.Equal(string.Empty, response.TicketId);
            Assert.Equal(0, delivery.CallCount);
            Assert.Equal(1, delivery.BlockedCallCount);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void StartEmailEntryPauseFlagBlocksDeliveryBeforeEmailStartToggle()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            string pauseFlagPath = Path.Combine(tempRoot, "auth_signin_automation_paused.flag");
            File.WriteAllText(
                pauseFlagPath,
                "paused by user request on 2026-07-08: do not send Chummer sign-in emails without explicit approval");

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Production",
                    ["IDENTITY_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["IDENTITY_EMAIL_START_ENABLED"] = "true",
                    ["CHUMMER_IDENTITY_STORE_PATH"] = Path.Combine(tempRoot, "identity-store.json"),
                    ["CHUMMER_AUTH_SIGNIN_AUTOMATION_PAUSE_FLAG"] = pauseFlagPath
                })
                .Build();
            var delivery = new CountingDelivery();
            var access = new IdentityAccessService(
                configuration,
                NullLogger<IdentityAccessService>.Instance,
                delivery);

            EmailAuthStartResponse response = access.StartEmailEntry(new EmailAuthStartRequest(
                Email: "runner@example.invalid",
                DisplayName: "Runner Demo",
                NextPath: "/home"));

            Assert.Equal("email_start_paused", response.DeliveryMode);
            Assert.Equal(string.Empty, response.TicketId);
            Assert.Contains("paused by user request", response.PreviewNote, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, delivery.CallCount);
            Assert.Equal(1, delivery.BlockedCallCount);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void StartEmailEntryDoesNotReturnBearerTicketWhenProductionEmailDeliveryIsUnavailable()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Production",
                    ["IDENTITY_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["IDENTITY_EMAIL_START_ENABLED"] = "true",
                    ["IDENTITY_UNSAFE_ALLOW_INLINE_EMAIL_PREVIEW_LINKS"] = "true",
                    ["CHUMMER_IDENTITY_STORE_PATH"] = Path.Combine(tempRoot, "identity-store.json"),
                    ["CHUMMER_IDENTITY_EMAIL_DELIVERY_STORE_PATH"] = Path.Combine(tempRoot, "identity-email-delivery.json")
                })
                .Build();
            var delivery = new IdentityEmailDeliveryService(
                configuration,
                NullLogger<IdentityEmailDeliveryService>.Instance,
                new HttpClient(new StubHttpMessageHandler(_ => throw new InvalidOperationException("No transport should be called."))));
            var access = new IdentityAccessService(
                configuration,
                NullLogger<IdentityAccessService>.Instance,
                delivery);

            EmailAuthStartResponse response = access.StartEmailEntry(new EmailAuthStartRequest(
                Email: "runner@example.invalid",
                DisplayName: "Runner Demo",
                NextPath: "/home"));

            Assert.Equal(string.Empty, response.TicketId);
            Assert.Equal("email_delivery_unavailable", response.DeliveryMode);
            Assert.Throws<ArgumentException>(() => access.CompleteEmailEntry(new EmailAuthCompleteRequest(response.TicketId)));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void StartEmailEntryDoesNotReturnBearerTicketWhenPreviewModeIsSpoofedWithoutExplicitExposure()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Production",
                    ["IDENTITY_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["IDENTITY_EMAIL_START_ENABLED"] = "true",
                    ["CHUMMER_IDENTITY_STORE_PATH"] = Path.Combine(tempRoot, "identity-store.json")
                })
                .Build();
            var access = new IdentityAccessService(
                configuration,
                NullLogger<IdentityAccessService>.Instance,
                new SpoofedInlinePreviewDelivery());

            EmailAuthStartResponse response = access.StartEmailEntry(new EmailAuthStartRequest(
                Email: "runner@example.invalid",
                DisplayName: "Runner Demo",
                NextPath: "/home"));

            Assert.Equal(string.Empty, response.TicketId);
            Assert.Equal("preview_inline_link", response.DeliveryMode);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void IdentityStorePersistsOnlyHashedEmailTicketsAndSessionTokens()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-run-identity-email-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            string storePath = Path.Combine(tempRoot, "identity-store.json");
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Development",
                    ["IDENTITY_PUBLIC_BASE_URL"] = "http://localhost:5101",
                    ["IDENTITY_EMAIL_START_ENABLED"] = "true",
                    ["CHUMMER_IDENTITY_STORE_PATH"] = storePath
                })
                .Build();
            var delivery = new InlinePreviewDelivery();
            var access = new IdentityAccessService(
                configuration,
                NullLogger<IdentityAccessService>.Instance,
                delivery);

            EmailAuthStartResponse emailStart = access.StartEmailEntry(new EmailAuthStartRequest(
                Email: "runner@example.invalid",
                DisplayName: "Runner Demo",
                NextPath: "/home"));

            Assert.StartsWith("eml_", emailStart.TicketId, StringComparison.Ordinal);
            string pendingTicketStore = File.ReadAllText(storePath);
            Assert.Contains("\"ticketHash\"", pendingTicketStore, StringComparison.Ordinal);
            Assert.DoesNotContain("\"ticketId\"", pendingTicketStore, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(emailStart.TicketId, pendingTicketStore, StringComparison.Ordinal);

            IdentitySessionIssueResponse session = access.CompleteEmailEntry(new EmailAuthCompleteRequest(emailStart.TicketId));
            string completedStore = File.ReadAllText(storePath);

            Assert.Contains("\"accessTokenHash\"", completedStore, StringComparison.Ordinal);
            Assert.Contains("\"refreshTokenHash\"", completedStore, StringComparison.Ordinal);
            Assert.DoesNotContain("\"accessToken\"", completedStore, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"refreshToken\"", completedStore, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(session.AccessToken, completedStore, StringComparison.Ordinal);
            Assert.DoesNotContain(session.RefreshToken, completedStore, StringComparison.Ordinal);
            Assert.DoesNotContain(emailStart.TicketId, completedStore, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("two@example.test,other@example.test", "Question", "Hello")]
    [InlineData("a@example.test\r\nBcc: other@example.test", "Help", "Hello")]
    [InlineData("a@example.test", "Subject\nBcc: other@example.test", "Hello")]
    [InlineData("a@example.test", " ", "Hello")]
    [InlineData("a@example.test", "Help", "   ")]
    public void RejectsMalformedContactMessages(string replyEmail, string title, string body)
        => Assert.NotNull(new ContactMessage(Guid.NewGuid(), replyEmail, title, body).ValidationError());

    [Fact]
    public void BoundsContactMessageFields()
    {
        var valid = new ContactMessage(Guid.NewGuid(), "visitor@example.test", new string('t', 120), new string('m', 5000));
        Assert.Null(valid.ValidationError());
        Assert.NotNull((valid with { SubmissionId = Guid.Empty }).ValidationError());
        Assert.NotNull((valid with { Title = valid.Title + "!" }).ValidationError());
        Assert.NotNull((valid with { Message = valid.Message + "!" }).ValidationError());
    }

    [Theory]
    [InlineData("inbox@example.test", 202, true)]
    [InlineData("inbox@example.test", 500, false)]
    [InlineData("inbox@example.test", 0, false)]
    [InlineData(null, 202, false)]
    public async Task ContactUsesOnlyOperatorInboxAndNeverFallsBack(string? recipient, int status, bool accepted)
    {
        var root = Directory.CreateTempSubdirectory("chummer-contact-");
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CHUMMER_CONTACT_RECIPIENT_EMAIL"] = recipient,
                ["IDENTITY_EMAIL_PROVIDER_ORDER"] = "emailit_api,smtp",
                ["IDENTITY_EMAILIT_API_KEY"] = "fixture",
                ["IDENTITY_EMAILIT_FROM_EMAIL"] = "team@example.test",
                ["CHUMMER_IDENTITY_EMAIL_DELIVERY_STORE_PATH"] = Path.Combine(root.FullName, "mail.json")
            }).Build();
            var sent = new List<(string Key, string Body)>();
            using var client = new HttpClient(new StubHttpMessageHandler(request =>
            {
                sent.Add((request.Headers.GetValues("Idempotency-Key").Single(),
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
                if (status == 0) throw new HttpRequestException("Unknown outcome");
                return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("{}") };
            }));
            var service = new IdentityEmailDeliveryService(configuration, NullLogger<IdentityEmailDeliveryService>.Instance, client);
            var input = new ContactMessage(Guid.NewGuid(), "visitor@example.test", "Grüße", "Hello\n<b>Leïla</b> 保護者");
            Assert.Equal(accepted, await service.SendContactAsync(input, CancellationToken.None));
            if (recipient is null)
            {
                Assert.Empty(sent);
                return;
            }
            var (key, body) = Assert.Single(sent);
            Assert.Equal($"contact_{input.SubmissionId:N}", key);
            using JsonDocument document = JsonDocument.Parse(body);
            var rootElement = document.RootElement;
            Assert.Equal(recipient, rootElement.GetProperty("to").GetString());
            Assert.Contains("team@example.test", rootElement.GetProperty("from").GetString());
            Assert.Equal(input.ReplyEmail, rootElement.GetProperty("reply_to").GetString());
            Assert.Equal("[Chummer] Grüße", rootElement.GetProperty("subject").GetString());
            Assert.Contains(input.Message, rootElement.GetProperty("text").GetString());
            Assert.Contains("&lt;b&gt;", rootElement.GetProperty("html").GetString());
            Assert.False(rootElement.GetProperty("tracking").GetBoolean());
        }
        finally
        {
            root.Delete(true);
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request));
    }

    private sealed class InlinePreviewDelivery : IIdentityEmailDeliveryService
    {
        public IdentityEmailDeliveryStatusResponse GetStatus() =>
            new(
                RecentDeliveries: Array.Empty<IdentityEmailDeliveryEventResponse>(),
                Recipients: Array.Empty<IdentityEmailRecipientStateResponse>(),
                GeneratedAtUtc: DateTimeOffset.UtcNow);

        public void RecordStartGuardrailBlock(string email, string deliveryMode, string previewNote)
        {
        }

        public IdentityEmailDeliveryResult DeliverMagicLink(
            string email,
            string displayName,
            string ticketId,
            string? nextPath,
            DateTimeOffset expiresAtUtc) =>
            new(
                DeliveryMode: "preview_inline_link",
                PreviewNote: "development preview callback link",
                Delivered: false,
                ExposeInlinePreviewTicket: true);

        public IdentityEmailWebhookAckResponse RecordEmailitWebhook(System.Text.Json.JsonElement payload) =>
            new(
                Provider: "test",
                Status: "accepted",
                RecordedEvents: 0,
                ReceivedAtUtc: DateTimeOffset.UtcNow);
    }

    private sealed class SpoofedInlinePreviewDelivery : IIdentityEmailDeliveryService
    {
        public IdentityEmailDeliveryStatusResponse GetStatus() =>
            new(
                RecentDeliveries: Array.Empty<IdentityEmailDeliveryEventResponse>(),
                Recipients: Array.Empty<IdentityEmailRecipientStateResponse>(),
                GeneratedAtUtc: DateTimeOffset.UtcNow);

        public void RecordStartGuardrailBlock(string email, string deliveryMode, string previewNote)
        {
        }

        public IdentityEmailDeliveryResult DeliverMagicLink(
            string email,
            string displayName,
            string ticketId,
            string? nextPath,
            DateTimeOffset expiresAtUtc) =>
            new(
                DeliveryMode: "preview_inline_link",
                PreviewNote: "spoofed preview mode without ticket exposure",
                Delivered: false);

        public IdentityEmailWebhookAckResponse RecordEmailitWebhook(System.Text.Json.JsonElement payload) =>
            new(
                Provider: "test",
                Status: "accepted",
                RecordedEvents: 0,
                ReceivedAtUtc: DateTimeOffset.UtcNow);
    }

    private sealed class CountingDelivery : IIdentityEmailDeliveryService
    {
        public int CallCount { get; private set; }
        public int BlockedCallCount { get; private set; }

        public IdentityEmailDeliveryStatusResponse GetStatus() =>
            new(
                RecentDeliveries: Array.Empty<IdentityEmailDeliveryEventResponse>(),
                Recipients: Array.Empty<IdentityEmailRecipientStateResponse>(),
                GeneratedAtUtc: DateTimeOffset.UtcNow);

        public void RecordStartGuardrailBlock(string email, string deliveryMode, string previewNote)
        {
            BlockedCallCount++;
        }

        public IdentityEmailDeliveryResult DeliverMagicLink(
            string email,
            string displayName,
            string ticketId,
            string? nextPath,
            DateTimeOffset expiresAtUtc)
        {
            CallCount++;
            return new IdentityEmailDeliveryResult(
                DeliveryMode: "test_delivery",
                PreviewNote: "test",
                Delivered: false);
        }

        public IdentityEmailWebhookAckResponse RecordEmailitWebhook(System.Text.Json.JsonElement payload) =>
            new(
                Provider: "test",
                Status: "accepted",
                RecordedEvents: 0,
                ReceivedAtUtc: DateTimeOffset.UtcNow);
    }
}
