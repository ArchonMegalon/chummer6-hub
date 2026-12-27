using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;

namespace Chummer.Run.Contracts.Identity;

public sealed record IdentitySessionIssueRequest(
    [Required(AllowEmptyStrings = false), StringLength(128)] string SubjectId,
    string? DisplayName,
    string? Email,
    IReadOnlyList<string>? RequestedRoles = null,
    TimeSpan? RequestedTtl = null);

public sealed record IdentitySessionIssueResponse(
    string SessionId,
    string SubjectId,
    string DisplayName,
    string? Email,
    IReadOnlyList<string> Roles,
    string AccessToken,
    string RefreshToken,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EmailSignInNextPath { get; init; }
}

public sealed record EmailAuthStartRequest(
    [Required(AllowEmptyStrings = false), StringLength(320)] string Email,
    string? DisplayName,
    string? NextPath = null)
{
    public static bool IsSingleMailbox(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && value.Length <= 320 && !value.Any(char.IsControl)
            && System.Net.Mail.MailAddress.TryCreate(value.Trim(), out var parsed)
            && string.Equals(parsed.Address, value.Trim(), StringComparison.OrdinalIgnoreCase);
}

// No recipient or sender fields. Only Identity can select those mailboxes.
public sealed record ContactMessage(Guid SubmissionId, string ReplyEmail, string Title, string Message)
{
    public const int TitleLimit = 120;
    public const int MessageLimit = 5000;

    public string? ValidationError()
    {
        if (!EmailAuthStartRequest.IsSingleMailbox(ReplyEmail)
            || ReplyEmail.IndexOfAny([',', ';', '\u2028', '\u2029']) >= 0)
            return "Enter one email address so we can reply.";
        if (string.IsNullOrWhiteSpace(Title) || Title.Length > TitleLimit
            || Title.Any(char.IsControl) || Title.IndexOfAny(['\u2028', '\u2029']) >= 0)
            return $"Enter a title of up to {TitleLimit} characters on one line.";
        if (string.IsNullOrWhiteSpace(Message) || Message.Length > MessageLimit
            || Message.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            return $"Enter a message of up to {MessageLimit} characters.";
        return SubmissionId == Guid.Empty ? "Open a new contact form to send a message." : null;
    }
}

public sealed record EmailAuthStartResponse(
    string TicketId,
    string SubjectId,
    string Email,
    string DisplayName,
    string? NextPath,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string DeliveryMode,
    string PreviewNote);

public sealed record IdentityEmailDeliveryEventResponse(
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

public sealed record IdentityEmailRecipientStateResponse(
    string Email,
    string State,
    string? LastEvent,
    DateTimeOffset? LastEventAtUtc,
    string? Provider,
    string? ProviderDetail);

public sealed record IdentityEmailDeliveryStatusResponse(
    IReadOnlyList<IdentityEmailDeliveryEventResponse> RecentDeliveries,
    IReadOnlyList<IdentityEmailRecipientStateResponse> Recipients,
    DateTimeOffset GeneratedAtUtc);

public sealed record IdentityEmailWebhookAckResponse(
    string Provider,
    string Status,
    int RecordedEvents,
    DateTimeOffset ReceivedAtUtc);

public sealed record EmailAuthCompleteRequest(
    [Required(AllowEmptyStrings = false), StringLength(128)] string TicketId)
{
    public string? ExpectedEmail { get; init; }
    public bool RecoveryOnly { get; init; }
}

public sealed record IdentityRoleSetRequest(
    [Required, MinLength(1)] IReadOnlyList<string> Roles,
    string? AssignedBy = null);

public sealed record IdentitySubjectResponse(
    string SubjectId,
    string DisplayName,
    string? Email,
    IReadOnlyList<string> Roles,
    DateTimeOffset UpdatedAtUtc);

public sealed record IdentityIntrospectionRequest(
    [Required(AllowEmptyStrings = false), StringLength(512)] string AccessToken);

public sealed record IdentityIntrospectionResponse(
    bool Active,
    string? SessionId,
    string? SubjectId,
    IReadOnlyList<string>? Roles,
    DateTimeOffset? ExpiresAtUtc);

public sealed record IdentitySessionRevokeRequest(
    [Required(AllowEmptyStrings = false), StringLength(512)] string AccessToken);

public sealed record IdentitySessionRevokeResponse(
    bool Revoked,
    string? SessionId,
    string? SubjectId,
    DateTimeOffset RevokedAtUtc);

public sealed record IdentitySubjectErasureResponse(
    bool Erased,
    string SubjectKeySha256,
    int RevokedSessionCount,
    int DeletedEmailTicketCount,
    DateTimeOffset ErasedAtUtc);

// V2 evidence is scoped to this Identity provider, not to erasure in other stores.
// Incarnations change on subject recreation or email ownership rebinding, never
// on ordinary profile/role updates. Callers must retain the exact opaque binding.
public sealed record IdentitySubjectIncarnationResponse(
    int ContractVersion,
    string SubjectKeySha256,
    Guid IncarnationId)
{
    public const int CurrentVersion = 2;
}

public sealed record IdentitySubjectErasureRequest(Guid OperationId, Guid IncarnationId);

// Only a committed receipt proves completion. Absence, errors and unsupported
// providers are unknown outcomes, never evidence that erasure succeeded.
public sealed record IdentitySubjectErasureReceipt(
    int ContractVersion,
    Guid OperationId,
    string SubjectKeySha256,
    Guid IncarnationId,
    DateTimeOffset ErasedAtUtc);

public static class IdentitySubjectDerivation
{
    public static string FromEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new ArgumentException("email is required.", nameof(email));
        }

        return BuildHashedSubject("subject.email", email.Trim().ToLowerInvariant());
    }

    public static string FromGoogleSubject(string providerSubject)
    {
        if (string.IsNullOrWhiteSpace(providerSubject))
        {
            throw new ArgumentException("providerSubject is required.", nameof(providerSubject));
        }

        return BuildHashedSubject("subject.google", providerSubject.Trim());
    }

    private static string BuildHashedSubject(string prefix, string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return $"{prefix}.{Convert.ToHexString(hash[..8]).ToLowerInvariant()}";
    }
}
