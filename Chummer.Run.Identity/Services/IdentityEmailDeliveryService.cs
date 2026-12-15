using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Chummer.Run.Contracts.Identity;
using Chummer.Storage.Teable;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Chummer.Run.Identity.Services;

public interface IIdentityEmailDeliveryService
{
    IdentityEmailDeliveryResult DeliverMagicLink(string email, string displayName, string ticketId, string? nextPath, DateTimeOffset expiresAtUtc);
    Task<bool> SendContactAsync(ContactMessage message, CancellationToken cancellationToken) => Task.FromResult(false);
    IdentityEmailDeliveryStatusResponse GetStatus();
    void RecordStartGuardrailBlock(string email, string deliveryMode, string previewNote);
    IdentityEmailWebhookAckResponse RecordEmailitWebhook(JsonElement payload);
}

public sealed record IdentityEmailDeliveryResult(
    string DeliveryMode,
    string PreviewNote,
    bool Delivered,
    string? ProviderMessageId = null,
    bool ExposeInlinePreviewTicket = false);

public sealed class IdentityEmailDeliveryService : IIdentityEmailDeliveryService
{
    private sealed record IdentityEmailMessage(
        string EmailKind,
        string RecipientEmail,
        string RecipientName,
        string FromEmail,
        string? FromName,
        string? ReplyTo,
        string Subject,
        string TextBody,
        string HtmlBody,
        string IdempotencyKey,
        IReadOnlyDictionary<string, string> Meta);

    private sealed record IdentityEmailTransportResult(
        string TransportKey,
        string DeliveryMode,
        bool Delivered,
        string PreviewNote,
        string Status,
        string? ProviderMessageId = null,
        string? FailureReason = null,
        bool Configured = false);

    private interface IIdentityEmailTransport
    {
        string TransportKey { get; }
        IdentityEmailTransportResult Send(IdentityEmailMessage message);
    }

    private sealed class EmailitApiIdentityEmailTransport : IIdentityEmailTransport
    {
        private readonly IConfiguration _configuration;
        private readonly ILogger _logger;
        private readonly HttpClient _httpClient;

        public EmailitApiIdentityEmailTransport(IConfiguration configuration, ILogger logger, HttpClient httpClient)
        {
            _configuration = configuration;
            _logger = logger;
            _httpClient = httpClient;
        }

        public string TransportKey => "emailit_api";

        public IdentityEmailTransportResult Send(IdentityEmailMessage message)
            => SendAsync(message, CancellationToken.None).GetAwaiter().GetResult();

        public async Task<IdentityEmailTransportResult> SendAsync(IdentityEmailMessage message, CancellationToken cancellationToken)
        {
            var apiKey = ResolveEmailitApiKey(_configuration);
            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(message.FromEmail))
            {
                return new IdentityEmailTransportResult(
                    TransportKey,
                    "emailit_api_unconfigured",
                    Delivered: false,
                    PreviewNote: "Emailit API is not configured on this host.",
                    Status: "not_configured",
                    Configured: false);
            }

            var payload = new EmailitSendEmailRequest(
                From: FormatMailbox(message.FromEmail, message.FromName),
                To: message.RecipientEmail,
                Subject: message.Subject,
                Text: message.TextBody,
                Html: message.HtmlBody,
                Tracking: false,
                ReplyTo: string.IsNullOrWhiteSpace(message.ReplyTo) ? null : message.ReplyTo.Trim(),
                Meta: new Dictionary<string, string>(message.Meta, StringComparer.Ordinal));

            try
            {
                var baseUrl = (_configuration["IDENTITY_EMAILIT_BASE_URL"] ?? "https://api.emailit.com/v2").Trim().TrimEnd('/');
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/emails");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Add("Idempotency-Key", message.IdempotencyKey);
                request.Content = new StringContent(
                    JsonSerializer.Serialize(payload, JsonOptions),
                    Encoding.UTF8,
                    "application/json");

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return new IdentityEmailTransportResult(
                        TransportKey,
                        "emailit_api_failed",
                        Delivered: false,
                        PreviewNote: "Emailit could not accept the message on this host.",
                        Status: "failed",
                        FailureReason: $"Emailit returned HTTP {(int)response.StatusCode}.",
                        Configured: true);
                }

                var providerMessageId = ExtractProviderMessageId(body);
                _logger.LogInformation("Emailit accepted Chummer email of type {Kind}.", message.EmailKind);
                return new IdentityEmailTransportResult(
                    TransportKey,
                    $"emailit_api_{message.EmailKind}",
                    Delivered: true,
                    PreviewNote: message.EmailKind == "contact" ? "Message accepted." : $"A sign-in link was sent to {message.RecipientEmail}.",
                    Status: "accepted",
                    ProviderMessageId: providerMessageId,
                    Configured: true);
            }
            catch (Exception)
            {
                _logger.LogWarning("Emailit delivery outcome for {Kind} is unavailable.", message.EmailKind);
                return new IdentityEmailTransportResult(
                    TransportKey,
                    "emailit_api_failed",
                    Delivered: false,
                    PreviewNote: "Emailit delivery failed on this host.",
                    Status: "failed",
                    FailureReason: "Provider outcome unavailable; acceptance may have occurred.",
                    Configured: true);
            }
        }
    }

    private sealed class SmtpIdentityEmailTransport : IIdentityEmailTransport
    {
        private readonly IConfiguration _configuration;
        private readonly ILogger _logger;

        public SmtpIdentityEmailTransport(IConfiguration configuration, ILogger logger)
        {
            _configuration = configuration;
            _logger = logger;
        }

        public string TransportKey => "smtp";

        public IdentityEmailTransportResult Send(IdentityEmailMessage message)
        {
            var host = _configuration["IDENTITY_SMTP_HOST"]?.Trim();
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(message.FromEmail))
            {
                return new IdentityEmailTransportResult(
                    TransportKey,
                    "smtp_unconfigured",
                    Delivered: false,
                    PreviewNote: "SMTP is not configured on this host.",
                    Status: "not_configured",
                    Configured: false);
            }

            var port = ResolvePort(_configuration["IDENTITY_SMTP_PORT"]);
            var username = _configuration["IDENTITY_SMTP_USERNAME"]?.Trim();
            var password = _configuration["IDENTITY_SMTP_PASSWORD"];
            var enableSsl = ResolveBool(_configuration["IDENTITY_SMTP_USE_SSL"], defaultValue: true);

            using var messageBody = new MailMessage
            {
                From = string.IsNullOrWhiteSpace(message.FromName)
                    ? new MailAddress(message.FromEmail)
                    : new MailAddress(message.FromEmail, message.FromName),
                Subject = message.Subject,
                Body = message.TextBody,
                IsBodyHtml = false
            };
            messageBody.To.Add(new MailAddress(message.RecipientEmail, message.RecipientName));
            if (!string.IsNullOrWhiteSpace(message.ReplyTo))
            {
                messageBody.ReplyToList.Add(new MailAddress(message.ReplyTo));
            }

            try
            {
                using var client = new SmtpClient(host, port)
                {
                    EnableSsl = enableSsl,
                    DeliveryMethod = SmtpDeliveryMethod.Network
                };

                if (!string.IsNullOrWhiteSpace(username))
                {
                    client.Credentials = new NetworkCredential(username, password ?? string.Empty);
                }
                else
                {
                    client.UseDefaultCredentials = false;
                }

                client.Send(messageBody);
                _logger.LogInformation("Delivered Chummer sign-in link to {Email} via SMTP host {Host}:{Port}.", message.RecipientEmail, host, port);
                return new IdentityEmailTransportResult(
                    TransportKey,
                    $"smtp_{message.EmailKind}",
                    Delivered: true,
                    PreviewNote: $"A sign-in link was sent to {message.RecipientEmail}.",
                    Status: "accepted",
                    Configured: true);
            }
            catch (Exception)
            {
                _logger.LogWarning("SMTP sign-in delivery outcome is unavailable.");
                return new IdentityEmailTransportResult(
                    TransportKey,
                    "smtp_failed",
                    Delivered: false,
                    PreviewNote: "SMTP delivery failed on this host.",
                    Status: "failed",
                    FailureReason: "Provider outcome unavailable; acceptance may have occurred.",
                    Configured: true);
            }
        }
    }

    private sealed record EmailDeliveryEventState(
        string DeliveryId,
        string EmailKind,
        string TransportKey,
        string DeliveryMode,
        string Status,
        bool Delivered,
        string RecipientEmail,
        string? ProviderMessageId,
        string? FailureReason,
        DateTimeOffset OccurredAtUtc);

    private sealed record RecipientState(
        string Email,
        string State,
        string? LastEvent,
        DateTimeOffset? LastEventAtUtc,
        string? Provider,
        string? ProviderDetail);

    private sealed record DeliverySnapshot(
        IReadOnlyList<EmailDeliveryEventState> Deliveries,
        IReadOnlyList<RecipientState> Recipients,
        IReadOnlyDictionary<string, string> ProviderMessageRecipients,
        string? Schema = null,
        IReadOnlyDictionary<string, DispatchState>? Dispatches = null);

    // No ticket, callback URL or message body is persisted. The fingerprint binds
    // retries to the exact original message; fences outlive the recent-event list.
    private sealed record DispatchState(string Fingerprint, string RecipientEmail,
        string TransportKey, string State, IdentityEmailDeliveryResult? Result = null);

    private const string PrimaryStream = "identity-email-delivery";
    private const string PrimarySchema = "chummer.identity.email-delivery-primary/v1";
    private const int MaximumPrimarySnapshotBytes = 16 * 1024 * 1024;

    private readonly IConfiguration _configuration;
    private readonly ILogger<IdentityEmailDeliveryService> _logger;
    private readonly HttpClient _httpClient;
    private readonly object _mutate = new();
    private readonly string _storagePath;
    private readonly Dictionary<string, RecipientState> _recipientStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EmailDeliveryEventState> _recentDeliveries = new();
    private readonly Dictionary<string, string> _providerMessageRecipients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DispatchState> _dispatches = new(StringComparer.Ordinal);
    private readonly TeableRevisionStore? _primaryStore;
    private TeableRevisionStore.Head? _primaryHead;
    private bool _primaryWriteUncertain;

    public IdentityEmailDeliveryService(IConfiguration configuration, ILogger<IdentityEmailDeliveryService> logger,
        TeableRevisionStore? primaryStore = null)
        : this(configuration, logger, new HttpClient(), primaryStore)
    {
    }

    public IdentityEmailDeliveryService(IConfiguration configuration, ILogger<IdentityEmailDeliveryService> logger,
        HttpClient httpClient, TeableRevisionStore? primaryStore = null)
    {
        _configuration = configuration;
        _logger = logger ?? NullLogger<IdentityEmailDeliveryService>.Instance;
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        string storageProvider = configuration["CHUMMER_IDENTITY_STORAGE_PROVIDER"]?.Trim() ?? "local";
        if (storageProvider is not ("local" or "teable") || (storageProvider == "teable") != (primaryStore is not null))
            throw new InvalidOperationException("Identity email storage provider and registration do not match.");
        _primaryStore = primaryStore;
        _storagePath = ResolveStoragePath(configuration);
        LoadSnapshot();
    }

    public async Task<bool> SendContactAsync(ContactMessage message, CancellationToken cancellationToken)
    {
        string? recipient = _configuration["CHUMMER_CONTACT_RECIPIENT_EMAIL"]?.Trim();
        string? sender = ResolveFromEmail();
        if (message.ValidationError() is not null || !EmailAuthStartRequest.IsSingleMailbox(recipient)
            || !EmailAuthStartRequest.IsSingleMailbox(sender))
            return false;

        // A public submission must never trigger a sign-in, a reply to the
        // visitor or a fallback send after an uncertain provider response.
        var transport = CreateTransportOrder().OfType<EmailitApiIdentityEmailTransport>().FirstOrDefault();
        if (transport is null)
            return false;

        string reply = message.ReplyEmail.Trim();
        string text = $"From {reply} (unverified)\n\n{message.Message}";
        var envelope = new IdentityEmailMessage(
            EmailKind: "contact", RecipientEmail: recipient!, RecipientName: "Chummer",
            FromEmail: sender!, FromName: ResolveFromName(), ReplyTo: reply,
            Subject: $"[Chummer] {message.Title.Trim()}", TextBody: text,
            HtmlBody: $"<div style=\"white-space:pre-wrap\">{WebUtility.HtmlEncode(text)}</div>",
            IdempotencyKey: $"contact_{message.SubmissionId:N}",
            Meta: new Dictionary<string, string> { ["purpose"] = "contact" });
        var result = await transport.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        return result.Delivered;
    }

    public IdentityEmailDeliveryResult DeliverMagicLink(string email, string displayName, string ticketId, string? nextPath, DateTimeOffset expiresAtUtc)
    {
        var normalizedEmail = email.Trim().ToLowerInvariant();
        var message = BuildMagicLinkMessage(normalizedEmail, displayName, ticketId, expiresAtUtc);
        if (_primaryStore is not null)
            return DeliverPrimary(message);
        foreach (var transport in CreateTransportOrder())
        {
            var result = transport.Send(message);
            if (!result.Configured)
            {
                continue;
            }

            RecordTransportResult(message, result);
            if (result.Delivered)
            {
                return new IdentityEmailDeliveryResult(
                    result.DeliveryMode,
                    result.PreviewNote,
                    Delivered: true,
                    ProviderMessageId: result.ProviderMessageId);
            }
        }

        var previewNote = AnyRealTransportConfigured()
            ? "Email delivery failed on this host. Try again later or use another configured sign-in method."
            : "Transactional email is not configured on this host. Configure email delivery before enabling email sign-in.";
        if (!AllowUnsafeInlinePreviewLinks())
        {
            RecordDeliveryUnavailable(message, previewNote);
            return new IdentityEmailDeliveryResult(
                DeliveryMode: "email_delivery_unavailable",
                PreviewNote: previewNote,
                Delivered: false);
        }

        previewNote = AnyRealTransportConfigured()
            ? "Email delivery failed on this host, so the development preview callback link is available locally."
            : "Transactional email is not configured on this host, so the development preview callback link is available locally.";
        RecordPreviewFallback(message, previewNote);
        return new IdentityEmailDeliveryResult(
            DeliveryMode: "preview_inline_link",
            PreviewNote: previewNote,
            Delivered: false,
            ExposeInlinePreviewTicket: true);
    }

    private IdentityEmailDeliveryResult DeliverPrimary(IdentityEmailMessage message)
    {
        string fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions)));
        IIdentityEmailTransport? selected = null;
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            if (_dispatches.TryGetValue(message.IdempotencyKey, out var prior))
            {
                if (prior.Fingerprint != fingerprint || prior.RecipientEmail != message.RecipientEmail)
                    throw new InvalidOperationException("Email dispatch identity does not match its admitted message.");
                return prior.Result ?? UnknownDelivery();
            }

            selected = CreateTransportOrder().FirstOrDefault(transport => transport.TransportKey switch
            {
                "emailit_api" => !string.IsNullOrWhiteSpace(ResolveEmailitApiKey(_configuration)),
                "smtp" => !string.IsNullOrWhiteSpace(_configuration["IDENTITY_SMTP_HOST"]),
                _ => false
            });
            if (selected is not null)
            {
                _dispatches.Add(message.IdempotencyKey,
                    new(fingerprint, message.RecipientEmail, selected.TransportKey, "pending"));
                _recentDeliveries.Add(new(message.IdempotencyKey, message.EmailKind, selected.TransportKey,
                    "email_delivery_pending", "pending", false, message.RecipientEmail, null, null, DateTimeOffset.UtcNow));
                TrimRecentDeliveries();
                // This acknowledgement is the sole permission to dispatch. A
                // conflict, lost reply or crash never entitles another send.
                PersistLocked();
            }
        }

        if (selected is null)
        {
            const string note = "Transactional email is not configured on this host.";
            RecordDeliveryUnavailable(message, note);
            return new("email_delivery_unavailable", note, false);
        }

        // Do not hold the local store lock over the provider. Finalization reads
        // current primary state again, preserving intervening webhook writes.
        var result = selected.Send(message);
        if (!result.Delivered)
            result = result with { Status = "delivery_unknown", DeliveryMode = "email_delivery_unknown",
                PreviewNote = UnknownDelivery().PreviewNote, FailureReason = "Delivery outcome requires reconciliation." };
        RecordTransportResult(message, result);
        // No provider fallback or development inline ticket in primary mode.
        return result.Delivered
            ? new(result.DeliveryMode, result.PreviewNote, true, result.ProviderMessageId)
            : UnknownDelivery();
    }

    private static IdentityEmailDeliveryResult UnknownDelivery() => new("email_delivery_unknown",
        "The earlier delivery outcome is unconfirmed. It will not be sent again automatically.", false);

    public IdentityEmailDeliveryStatusResponse GetStatus()
    {
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            return new IdentityEmailDeliveryStatusResponse(
                RecentDeliveries: _recentDeliveries
                    .OrderByDescending(static item => item.OccurredAtUtc)
                    .Take(40)
                    .Select(static item => new IdentityEmailDeliveryEventResponse(
                        item.DeliveryId,
                        item.EmailKind,
                        item.TransportKey,
                        item.DeliveryMode,
                        item.Status,
                        item.Delivered,
                        item.RecipientEmail,
                        item.ProviderMessageId,
                        item.FailureReason,
                        item.OccurredAtUtc))
                    .ToList(),
                Recipients: _recipientStates.Values
                    .OrderBy(static item => item.Email, StringComparer.OrdinalIgnoreCase)
                    .Select(static item => new IdentityEmailRecipientStateResponse(
                        item.Email,
                        item.State,
                        item.LastEvent,
                        item.LastEventAtUtc,
                        item.Provider,
                        item.ProviderDetail))
                    .ToList(),
                GeneratedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    public void RecordStartGuardrailBlock(string email, string deliveryMode, string previewNote)
    {
        var normalizedEmail = email.Trim().ToLowerInvariant();
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            _recentDeliveries.Add(new EmailDeliveryEventState(
                DeliveryId: $"dly_{Guid.NewGuid():N}",
                EmailKind: "magic_link_start",
                TransportKey: "guardrail",
                DeliveryMode: deliveryMode,
                Status: "blocked",
                Delivered: false,
                RecipientEmail: normalizedEmail,
                ProviderMessageId: null,
                FailureReason: previewNote,
                OccurredAtUtc: DateTimeOffset.UtcNow));

            _recipientStates[normalizedEmail] = new RecipientState(
                Email: normalizedEmail,
                State: "blocked",
                LastEvent: deliveryMode,
                LastEventAtUtc: DateTimeOffset.UtcNow,
                Provider: "guardrail",
                ProviderDetail: previewNote);

            TrimRecentDeliveries();
            PersistLocked();
        }
    }

    public IdentityEmailWebhookAckResponse RecordEmailitWebhook(JsonElement payload)
    {
        var eventType = TryReadString(payload, "type")
            ?? TryReadString(payload, "event")
            ?? "unknown";
        var envelope = ExtractWebhookEnvelope(payload);
        var providerMessageId = TryReadString(envelope, "id") ?? TryReadString(payload, "id");
        var recipient = NormalizeWebhookRecipient(envelope) ?? NormalizeWebhookRecipient(payload);
        var receivedAtUtc = DateTimeOffset.UtcNow;
        var providerOccurredAtUtc = TryReadDateTimeOffset(envelope, "created_at")
            ?? TryReadDateTimeOffset(payload, "created_at");
        var status = NormalizeEventStatus(eventType);

        lock (_mutate)
        {
            RefreshPrimaryLocked();
            if (!string.IsNullOrWhiteSpace(providerMessageId) && !string.IsNullOrWhiteSpace(recipient))
            {
                _providerMessageRecipients[providerMessageId] = recipient;
            }
            else if (!string.IsNullOrWhiteSpace(providerMessageId) && _providerMessageRecipients.TryGetValue(providerMessageId, out var knownRecipient))
            {
                recipient = knownRecipient;
            }

            if (!string.IsNullOrWhiteSpace(recipient))
            {
                _recipientStates[recipient] = new RecipientState(
                    Email: recipient,
                    State: status,
                    LastEvent: eventType,
                    LastEventAtUtc: receivedAtUtc,
                    Provider: "emailit_api",
                    ProviderDetail: providerMessageId);
            }

            _recentDeliveries.Add(new EmailDeliveryEventState(
                DeliveryId: $"evt_{Guid.NewGuid():N}",
                EmailKind: "webhook",
                TransportKey: "emailit_api",
                DeliveryMode: "emailit_webhook",
                Status: status,
                Delivered: string.Equals(status, "delivered", StringComparison.OrdinalIgnoreCase),
                RecipientEmail: recipient ?? "(unknown)",
                ProviderMessageId: providerMessageId,
                FailureReason: providerOccurredAtUtc is null ? null : $"provider_occurred_at={providerOccurredAtUtc.Value:O}",
                OccurredAtUtc: receivedAtUtc));
            TrimRecentDeliveries();
            PersistLocked();
        }

        return new IdentityEmailWebhookAckResponse(
            Provider: "emailit_api",
            Status: status,
            RecordedEvents: 1,
            ReceivedAtUtc: receivedAtUtc);
    }

    private IdentityEmailMessage BuildMagicLinkMessage(string email, string displayName, string ticketId, DateTimeOffset expiresAtUtc)
    {
        var callbackUrl = BuildCallbackUrl(ticketId);
        var fromEmail = ResolveFromEmail();
        if (string.IsNullOrWhiteSpace(fromEmail))
        {
            fromEmail = "concierge@chummer.run";
        }

        return new IdentityEmailMessage(
            EmailKind: "magic_link",
            RecipientEmail: email,
            RecipientName: displayName,
            FromEmail: fromEmail,
            FromName: ResolveFromName(),
            ReplyTo: _configuration["IDENTITY_EMAIL_REPLY_TO"]?.Trim(),
            Subject: "Your Chummer sign-in link",
            TextBody: BuildTextBody(displayName, callbackUrl, expiresAtUtc),
            HtmlBody: BuildHtmlBody(displayName, callbackUrl, expiresAtUtc),
            IdempotencyKey: BuildIdempotencyKey(ticketId),
            Meta: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["purpose"] = "magic_link"
            });
    }

    private IEnumerable<IIdentityEmailTransport> CreateTransportOrder()
    {
        foreach (var raw in ResolveTransportOrderKeys())
        {
            if (string.Equals(raw, "emailit_api", StringComparison.OrdinalIgnoreCase))
            {
                yield return new EmailitApiIdentityEmailTransport(_configuration, _logger, _httpClient);
            }
            else if (string.Equals(raw, "smtp", StringComparison.OrdinalIgnoreCase))
            {
                yield return new SmtpIdentityEmailTransport(_configuration, _logger);
            }
        }
    }

    private bool AnyRealTransportConfigured()
    {
        var enabled = ResolveTransportOrderKeys();
        return enabled.Contains("emailit_api", StringComparer.OrdinalIgnoreCase)
                   && !string.IsNullOrWhiteSpace(ResolveEmailitApiKey(_configuration))
               || enabled.Contains("smtp", StringComparer.OrdinalIgnoreCase)
                   && !string.IsNullOrWhiteSpace(_configuration["IDENTITY_SMTP_HOST"]?.Trim());
    }

    private static string? ResolveEmailitApiKey(IConfiguration configuration)
    {
        string? dedicatedSecret = configuration["CHUMMER_IDENTITY_EMAILIT_API_KEY_SECRET"]?.Trim();
        return string.IsNullOrWhiteSpace(dedicatedSecret)
            ? configuration["IDENTITY_EMAILIT_API_KEY"]?.Trim()
            : dedicatedSecret;
    }

    private string[] ResolveTransportOrderKeys()
    {
        var orderRaw = _configuration["IDENTITY_EMAIL_PROVIDER_ORDER"];
        if (string.IsNullOrWhiteSpace(orderRaw))
        {
            orderRaw = "none";
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolved = new List<string>();
        foreach (var raw in orderRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!seen.Add(raw))
            {
                continue;
            }

            if (string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase)
                || string.Equals(raw, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(raw, "emailit_api", StringComparison.OrdinalIgnoreCase)
                || string.Equals(raw, "smtp", StringComparison.OrdinalIgnoreCase))
            {
                resolved.Add(raw);
            }
        }

        return resolved.ToArray();
    }

    private bool AllowUnsafeInlinePreviewLinks()
    {
        if (!ResolveBool(_configuration["IDENTITY_UNSAFE_ALLOW_INLINE_EMAIL_PREVIEW_LINKS"], defaultValue: false))
        {
            return false;
        }

        if (!string.Equals(_configuration["ASPNETCORE_ENVIRONMENT"]?.Trim(), "Development", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsLoopbackPublicBaseUrl(_configuration["IDENTITY_PUBLIC_BASE_URL"]);
    }

    private static bool IsLoopbackPublicBaseUrl(string? configured)
    {
        var value = string.IsNullOrWhiteSpace(configured)
            ? "http://localhost:5101"
            : configured.Trim();

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback
            || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private void RecordTransportResult(IdentityEmailMessage message, IdentityEmailTransportResult result)
    {
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            if (_primaryStore is not null)
            {
                if (!_dispatches.TryGetValue(message.IdempotencyKey, out var admitted)
                    || admitted.State != "pending" || admitted.TransportKey != result.TransportKey
                    || admitted.RecipientEmail != message.RecipientEmail)
                    throw new InvalidDataException("Email dispatch admission is no longer current.");
                _dispatches[message.IdempotencyKey] = admitted with
                {
                    State = result.Delivered ? "accepted" : "delivery_unknown",
                    Result = result.Delivered ? new(result.DeliveryMode, result.PreviewNote, true, result.ProviderMessageId) : null
                };
                _recentDeliveries.RemoveAll(item => item.DeliveryId == message.IdempotencyKey);
            }
            if (!string.IsNullOrWhiteSpace(result.ProviderMessageId))
            {
                _providerMessageRecipients[result.ProviderMessageId] = message.RecipientEmail;
            }

            _recentDeliveries.Add(new EmailDeliveryEventState(
                DeliveryId: _primaryStore is null ? $"dly_{Guid.NewGuid():N}" : message.IdempotencyKey,
                EmailKind: message.EmailKind,
                TransportKey: result.TransportKey,
                DeliveryMode: result.DeliveryMode,
                Status: result.Status,
                Delivered: result.Delivered,
                RecipientEmail: message.RecipientEmail,
                ProviderMessageId: result.ProviderMessageId,
                FailureReason: result.FailureReason,
                OccurredAtUtc: DateTimeOffset.UtcNow));

            // A webhook can arrive while the provider request is in flight.
            // Acceptance must not overwrite that message's delivered/bounced state.
            bool hasCurrentWebhook = _primaryStore is not null && !string.IsNullOrWhiteSpace(result.ProviderMessageId)
                && _recipientStates.TryGetValue(message.RecipientEmail, out var currentRecipient)
                && currentRecipient.Provider == result.TransportKey && currentRecipient.ProviderDetail == result.ProviderMessageId;
            if (!hasCurrentWebhook)
                _recipientStates[message.RecipientEmail] = new RecipientState(
                    Email: message.RecipientEmail,
                    State: result.Delivered ? "active" : "failed",
                    LastEvent: result.Status,
                    LastEventAtUtc: DateTimeOffset.UtcNow,
                    Provider: result.TransportKey,
                    ProviderDetail: result.ProviderMessageId ?? result.FailureReason);

            TrimRecentDeliveries();
            PersistLocked();
        }
    }

    private void RecordPreviewFallback(IdentityEmailMessage message, string previewNote)
    {
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            _recentDeliveries.Add(new EmailDeliveryEventState(
                DeliveryId: $"dly_{Guid.NewGuid():N}",
                EmailKind: message.EmailKind,
                TransportKey: "preview",
                DeliveryMode: "preview_inline_link",
                Status: "preview",
                Delivered: false,
                RecipientEmail: message.RecipientEmail,
                ProviderMessageId: null,
                FailureReason: previewNote,
                OccurredAtUtc: DateTimeOffset.UtcNow));
            TrimRecentDeliveries();
            PersistLocked();
        }
    }

    private void RecordDeliveryUnavailable(IdentityEmailMessage message, string previewNote)
    {
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            _recentDeliveries.Add(new EmailDeliveryEventState(
                DeliveryId: $"dly_{Guid.NewGuid():N}",
                EmailKind: message.EmailKind,
                TransportKey: "none",
                DeliveryMode: "email_delivery_unavailable",
                Status: "unavailable",
                Delivered: false,
                RecipientEmail: message.RecipientEmail,
                ProviderMessageId: null,
                FailureReason: previewNote,
                OccurredAtUtc: DateTimeOffset.UtcNow));
            TrimRecentDeliveries();
            PersistLocked();
        }
    }

    private void TrimRecentDeliveries()
    {
        const int maxEvents = 100;
        if (_recentDeliveries.Count <= maxEvents)
        {
            return;
        }

        _recentDeliveries.RemoveRange(0, _recentDeliveries.Count - maxEvents);
    }

    private void LoadSnapshot()
    {
        if (_primaryStore is not null)
        {
            lock (_mutate) RefreshPrimaryLocked();
            return;
        }
        try
        {
            if (!File.Exists(_storagePath))
            {
                return;
            }

            var raw = File.ReadAllText(_storagePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            var snapshot = JsonSerializer.Deserialize<DeliverySnapshot>(raw, JsonOptions);
            if (snapshot is null)
            {
                return;
            }

            lock (_mutate)
            {
                _recentDeliveries.Clear();
                _recentDeliveries.AddRange(snapshot.Deliveries ?? Array.Empty<EmailDeliveryEventState>());
                _recipientStates.Clear();
                foreach (var state in snapshot.Recipients ?? Array.Empty<RecipientState>())
                {
                    _recipientStates[state.Email] = state;
                }

                _providerMessageRecipients.Clear();
                foreach (var pair in snapshot.ProviderMessageRecipients ?? new Dictionary<string, string>())
                {
                    _providerMessageRecipients[pair.Key] = pair.Value;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load identity email delivery snapshot from {Path}.", _storagePath);
        }
    }

    private void PersistLocked()
    {
        if (_primaryStore is not null)
        {
            if (_primaryWriteUncertain) throw new InvalidOperationException("Email storage requires cold reconciliation.");
            var snapshot = new DeliverySnapshot(_recentDeliveries.ToArray(), _recipientStates.Values.ToArray(),
                new Dictionary<string, string>(_providerMessageRecipients, StringComparer.OrdinalIgnoreCase),
                PrimarySchema, new Dictionary<string, DispatchState>(_dispatches, StringComparer.Ordinal));
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
            TeableRevisionStore.Head? committed = null;
            try
            {
                if (bytes.Length > MaximumPrimarySnapshotBytes) throw new InvalidDataException("Email snapshot is oversized.");
                ValidatePrimarySnapshot(snapshot);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                committed = _primaryStore.CompareExchangeAsync(PrimaryStream, _primaryHead, Guid.NewGuid(), bytes, deadline.Token)
                    .GetAwaiter().GetResult();
                _primaryHead = committed with { Bytes = [] };
                return;
            }
            catch { _primaryWriteUncertain = true; throw; }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                if (committed is not null) CryptographicOperations.ZeroMemory(committed.Bytes);
            }
        }
        try
        {
            var directory = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var snapshot = new DeliverySnapshot(
                Deliveries: _recentDeliveries.ToList(),
                Recipients: _recipientStates.Values.ToList(),
                ProviderMessageRecipients: new Dictionary<string, string>(_providerMessageRecipients, StringComparer.OrdinalIgnoreCase));
            File.WriteAllText(_storagePath, JsonSerializer.Serialize(snapshot, JsonOptions), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist identity email delivery snapshot to {Path}.", _storagePath);
        }
    }

    private void RefreshPrimaryLocked()
    {
        if (_primaryStore is null) return;
        if (_primaryWriteUncertain) throw new InvalidOperationException("Email storage requires cold reconciliation.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var head = _primaryStore.ReadAsync(PrimaryStream, deadline.Token).GetAwaiter().GetResult();
        try
        {
            if (head is null && _primaryHead is not null
                || head is not null && _primaryHead is not null && (head.Revision < _primaryHead.Revision
                    || head.Revision == _primaryHead.Revision && (head.Commit != _primaryHead.Commit || head.Sha256 != _primaryHead.Sha256)))
                throw new InvalidDataException("Email primary state regressed.");
            if (head is not null && head.Bytes.Length > MaximumPrimarySnapshotBytes)
                throw new InvalidDataException("Email snapshot is oversized.");
            var snapshot = head is null ? new([], [], new Dictionary<string, string>(), PrimarySchema, new Dictionary<string, DispatchState>())
                : JsonSerializer.Deserialize<DeliverySnapshot>(head.Bytes, JsonOptions)
                    ?? throw new InvalidDataException("Email primary snapshot is invalid.");
            ValidatePrimarySnapshot(snapshot);
            _recentDeliveries.Clear();
            _recentDeliveries.AddRange(snapshot.Deliveries);
            _recipientStates.Clear();
            foreach (var state in snapshot.Recipients) _recipientStates.Add(state.Email, state);
            _providerMessageRecipients.Clear();
            foreach (var pair in snapshot.ProviderMessageRecipients) _providerMessageRecipients.Add(pair.Key, pair.Value);
            _dispatches.Clear();
            foreach (var pair in snapshot.Dispatches!) _dispatches.Add(pair.Key, pair.Value);
            _primaryHead = head is null ? null : head with { Bytes = [] };
        }
        finally { if (head is not null) CryptographicOperations.ZeroMemory(head.Bytes); }
    }

    private static void ValidatePrimarySnapshot(DeliverySnapshot snapshot)
    {
        if (snapshot.Schema != PrimarySchema || snapshot.Deliveries is null || snapshot.Recipients is null
            || snapshot.ProviderMessageRecipients is null || snapshot.Dispatches is null || snapshot.Deliveries.Count > 100
            || snapshot.Deliveries.Any(item => item is null || string.IsNullOrWhiteSpace(item.DeliveryId)
                || string.IsNullOrWhiteSpace(item.RecipientEmail) || string.IsNullOrWhiteSpace(item.Status))
            || snapshot.Deliveries.Select(item => item.DeliveryId).Distinct(StringComparer.Ordinal).Count() != snapshot.Deliveries.Count
            || snapshot.Recipients.Any(item => item is null || string.IsNullOrWhiteSpace(item.Email))
            || snapshot.Recipients.Select(item => item.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count() != snapshot.Recipients.Count
            || snapshot.ProviderMessageRecipients.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)))
            throw new InvalidDataException("Incomplete email primary snapshot.");
        foreach (var pair in snapshot.Dispatches)
        {
            var item = pair.Value;
            if (!pair.Key.StartsWith("email_magic_link_", StringComparison.Ordinal) || pair.Key.Length != 49
                || pair.Key[17..].Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                || item is null || item.Fingerprint is not { Length: 64 }
                || item.Fingerprint.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                || string.IsNullOrWhiteSpace(item.RecipientEmail) || item.TransportKey is not ("emailit_api" or "smtp")
                || item.State is not ("pending" or "accepted" or "delivery_unknown")
                || item.State == "accepted" && (item.Result is not { Delivered: true, ExposeInlinePreviewTicket: false }
                    || item.Result.DeliveryMode != item.TransportKey + "_magic_link")
                || item.State != "accepted" && item.Result is not null)
                throw new InvalidDataException("Invalid email dispatch fence.");
        }
    }

    private string BuildCallbackUrl(string ticketId)
    {
        var baseUrl = (_configuration["IDENTITY_PUBLIC_BASE_URL"] ?? "https://chummer.run").Trim().TrimEnd('/');
        // The return destination belongs to the stored ticket, never to the mail provider.
        return $"{baseUrl}/auth/email/callback?ticket={WebUtility.UrlEncode(ticketId)}";
    }

    private string? ResolveFromEmail()
        => _configuration["IDENTITY_EMAILIT_FROM_EMAIL"]?.Trim()
           ?? _configuration["IDENTITY_SMTP_FROM_EMAIL"]?.Trim();

    private string? ResolveFromName()
        => _configuration["IDENTITY_EMAILIT_FROM_NAME"]?.Trim()
           ?? _configuration["IDENTITY_SMTP_FROM_NAME"]?.Trim();

    private static string BuildTextBody(string displayName, string callbackUrl, DateTimeOffset expiresAtUtc)
        => $"""
Hello {displayName},

Use this sign-in link to enter Chummer:
{callbackUrl}

This link expires at {expiresAtUtc:u}.

If you did not request this, you can ignore this email.
""";

    private static string BuildHtmlBody(string displayName, string callbackUrl, DateTimeOffset expiresAtUtc)
        => $"""
<!doctype html>
<html>
  <body style="font-family: Arial, sans-serif; color: #101828; line-height: 1.5;">
    <p>Hello {WebUtility.HtmlEncode(displayName)},</p>
    <p>Use this sign-in link to enter Chummer.</p>
    <p><a href="{WebUtility.HtmlEncode(callbackUrl)}" style="display: inline-block; background: #0f766e; color: #ffffff; padding: 12px 18px; text-decoration: none; border-radius: 8px;">Open Chummer</a></p>
    <p>If the button does not work, use this link directly:<br /><a href="{WebUtility.HtmlEncode(callbackUrl)}">{WebUtility.HtmlEncode(callbackUrl)}</a></p>
    <p>This link expires at {expiresAtUtc:u}.</p>
    <p>If you did not request this, you can ignore this email.</p>
  </body>
</html>
""";

    private static string BuildIdempotencyKey(string ticketId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(ticketId ?? string.Empty));
        string digest = Convert.ToHexString(hash[..16]).ToLowerInvariant();
        return $"email_magic_link_{digest}";
    }

    private static string? ExtractProviderMessageId(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(responseBody);
            if (json.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                return TryReadString(data, "id");
            }

            return TryReadString(json.RootElement, "id");
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeEventStatus(string eventType)
    {
        var lowered = (eventType ?? string.Empty).Trim().ToLowerInvariant();
        if (lowered.Contains("delivered", StringComparison.Ordinal))
        {
            return "delivered";
        }
        if (lowered.Contains("accepted", StringComparison.Ordinal))
        {
            return "accepted";
        }
        if (lowered.Contains("bounced", StringComparison.Ordinal))
        {
            return "bounced";
        }
        if (lowered.Contains("complained", StringComparison.Ordinal))
        {
            return "complained";
        }
        if (lowered.Contains("suppressed", StringComparison.Ordinal))
        {
            return "suppressed";
        }
        if (lowered.Contains("failed", StringComparison.Ordinal))
        {
            return "failed";
        }

        return string.IsNullOrWhiteSpace(lowered) ? "unknown" : lowered;
    }

    private static JsonElement ExtractWebhookEnvelope(JsonElement payload)
    {
        if (payload.TryGetProperty("data", out var dataElement) && dataElement.ValueKind == JsonValueKind.Object)
        {
            return dataElement;
        }

        if (payload.TryGetProperty("object", out var objectElement) && objectElement.ValueKind == JsonValueKind.Object)
        {
            return objectElement;
        }

        return payload;
    }

    private static string? NormalizeWebhookRecipient(JsonElement payload)
    {
        var recipient = TryReadString(payload, "to")
            ?? TryReadString(payload, "email")
            ?? TryReadString(payload, "recipient");
        if (!string.IsNullOrWhiteSpace(recipient))
        {
            return recipient.Trim().ToLowerInvariant();
        }

        if (payload.TryGetProperty("recipients", out var recipients) && recipients.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in recipients.EnumerateArray())
            {
                var value = item.ValueKind == JsonValueKind.String ? item.GetString() : TryReadString(item, "email");
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim().ToLowerInvariant();
                }
            }
        }

        if (payload.TryGetProperty("data", out var dataElement) && dataElement.ValueKind == JsonValueKind.Object)
        {
            return NormalizeWebhookRecipient(dataElement);
        }

        if (payload.TryGetProperty("object", out var objectElement) && objectElement.ValueKind == JsonValueKind.Object)
        {
            return NormalizeWebhookRecipient(objectElement);
        }

        return null;
    }

    private static string? TryReadString(JsonElement payload, string propertyName)
        => payload.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? TryReadDateTimeOffset(JsonElement payload, string propertyName)
    {
        if (!payload.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string ResolveStoragePath(IConfiguration configuration)
    {
        var explicitPath = configuration["CHUMMER_IDENTITY_EMAIL_DELIVERY_STORE_PATH"]?.Trim();
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        var identityStorePath = configuration["CHUMMER_IDENTITY_STORE_PATH"]?.Trim();
        if (!string.IsNullOrWhiteSpace(identityStorePath))
        {
            var fullIdentityStorePath = Path.GetFullPath(identityStorePath);
            var directory = Path.GetDirectoryName(fullIdentityStorePath) ?? AppContext.BaseDirectory;
            return Path.Combine(directory, "identity-email-delivery.json");
        }

        return Path.Combine(AppContext.BaseDirectory, "identity-email-delivery.json");
    }

    private static string FormatMailbox(string email, string? name)
        => string.IsNullOrWhiteSpace(name)
            ? email.Trim()
            : $"{name.Trim()} <{email.Trim()}>";

    private static int ResolvePort(string? configured)
        => int.TryParse(configured, out var port) && port > 0 ? port : 587;

    private static bool ResolveBool(string? configured, bool defaultValue)
        => bool.TryParse(configured, out var value) ? value : defaultValue;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        MaxDepth = 12
    };

    private sealed record EmailitSendEmailRequest(
        string From,
        string To,
        string Subject,
        string Text,
        string Html,
        bool Tracking,
        string? ReplyTo,
        Dictionary<string, string> Meta);
}
