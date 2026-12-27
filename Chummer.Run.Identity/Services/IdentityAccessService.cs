using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Chummer.Run.Contracts.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Chummer.Storage.Teable;

namespace Chummer.Run.Identity.Services;

public interface IIdentityAccessService
{
    IdentitySessionIssueResponse IssueSession(IdentitySessionIssueRequest request);
    EmailAuthStartResponse StartEmailEntry(EmailAuthStartRequest request);
    IdentitySessionIssueResponse CompleteEmailEntry(EmailAuthCompleteRequest request);
    IdentitySessionRevokeResponse RevokeSession(IdentitySessionRevokeRequest request);
    IdentitySubjectErasureResponse EraseSubject(string subjectId);
    // Older implementations must explicitly opt in; never fall back to v1 erase.
    IdentitySubjectIncarnationResponse GetSubjectIncarnation(string subjectId)
        => throw new NotSupportedException();
    IdentitySubjectErasureReceipt EraseSubject(string subjectId, IdentitySubjectErasureRequest request)
        => throw new NotSupportedException();
    IdentitySubjectErasureReceipt GetSubjectErasureReceipt(string subjectId, Guid operationId, Guid incarnationId)
        => throw new NotSupportedException();
    IdentitySubjectResponse SetRoles(string subjectId, IdentityRoleSetRequest request);
    IdentitySubjectResponse? GetSubject(string subjectId);
    IdentityIntrospectionResponse Introspect(IdentityIntrospectionRequest request);
}

public sealed class IdentityErasureConflictException : InvalidOperationException
{
    public IdentityErasureConflictException() : base("The erasure binding does not match current evidence.") { }
}

public sealed class IdentityAccessService : IIdentityAccessService
{
    private sealed class SubjectState
    {
        public required string SubjectId { get; init; }
        public Guid IncarnationId { get; set; } = Guid.NewGuid();
        public required string DisplayName { get; set; }
        public string? Email { get; set; }
        public HashSet<string> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }

    private sealed class SessionState
    {
        public required string SessionId { get; init; }
        public required string SubjectId { get; init; }
        public required string AccessTokenHash { get; init; }
        public required string RefreshTokenHash { get; init; }
        public required DateTimeOffset IssuedAtUtc { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
    }

    private sealed class EmailTicketState
    {
        public required string TicketHash { get; init; }
        public required string SubjectId { get; init; }
        public required string Email { get; init; }
        public required string DisplayName { get; init; }
        public string? NextPath { get; init; }
        public required DateTimeOffset CreatedAtUtc { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
    }

    private sealed record EmailStartAttemptState(
        string Email,
        DateTimeOffset OccurredAtUtc);

    private sealed record IdentitySnapshot(
        IReadOnlyList<IdentitySubjectSnapshot> Subjects,
        IReadOnlyList<IdentitySessionSnapshot> Sessions,
        IReadOnlyList<IdentityEmailTicketSnapshot> EmailTickets,
        IReadOnlyList<EmailStartAttemptState>? RecentEmailStartAttempts = null,
        int? ErasureContractVersion = null,
        Guid? StoreOwnerId = null,
        IReadOnlyList<IdentitySubjectErasureReceipt>? ErasureReceipts = null);

    private sealed record IdentitySubjectSnapshot(
        string SubjectId,
        string DisplayName,
        string? Email,
        IReadOnlyList<string> Roles,
        DateTimeOffset UpdatedAtUtc,
        Guid? IncarnationId = null);

    private sealed record IdentitySessionSnapshot(
        string SessionId = "",
        string SubjectId = "",
        string? AccessTokenHash = null,
        string? RefreshTokenHash = null,
        DateTimeOffset IssuedAtUtc = default,
        DateTimeOffset ExpiresAtUtc = default,
        string? AccessToken = null,
        string? RefreshToken = null);

    private sealed record IdentityEmailTicketSnapshot(
        string? TicketHash = null,
        string SubjectId = "",
        string Email = "",
        string DisplayName = "",
        string? NextPath = null,
        DateTimeOffset CreatedAtUtc = default,
        DateTimeOffset ExpiresAtUtc = default,
        string? TicketId = null);

    private readonly Dictionary<string, SubjectState> _subjects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SessionState> _sessionsByAccessTokenHash = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EmailTicketState> _emailTicketsByHash = new(StringComparer.Ordinal);
    private readonly List<EmailStartAttemptState> _recentEmailStartAttempts = new();
    private readonly Dictionary<Guid, IdentitySubjectErasureReceipt> _erasureReceipts = new();
    private readonly object _mutate = new();
    private readonly IConfiguration _configuration;
    private readonly string _storagePath;
    private readonly string _emailStartPauseFlagPath;
    private readonly ILogger<IdentityAccessService> _logger;
    private readonly IIdentityEmailDeliveryService _emailDelivery;
    private readonly TeableRevisionStore? _primaryStore;
    private TeableRevisionStore.Head? _primaryHead;
    private bool _primaryWriteUncertain;
    private bool _localWriteUncertain;
    private Guid _localStoreOwnerId;
    private string? _localSnapshotHash;
    private const string PrimaryStream = "identity";
    private const int MaximumPrimarySnapshotBytes = 16 * 1024 * 1024;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 8
    };

    public IdentityAccessService()
        : this(
            new ConfigurationBuilder().Build(),
            NullLogger<IdentityAccessService>.Instance,
            new IdentityEmailDeliveryService(new ConfigurationBuilder().Build(), NullLogger<IdentityEmailDeliveryService>.Instance))
    {
    }

    public IdentityAccessService(IConfiguration configuration, ILogger<IdentityAccessService> logger)
        : this(configuration, logger, new IdentityEmailDeliveryService(configuration, NullLogger<IdentityEmailDeliveryService>.Instance))
    {
    }

    public IdentityAccessService(IConfiguration configuration, ILogger<IdentityAccessService> logger,
        IIdentityEmailDeliveryService emailDelivery, TeableRevisionStore? primaryStore = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? NullLogger<IdentityAccessService>.Instance;
        _emailDelivery = emailDelivery;
        string storageProvider = configuration["CHUMMER_IDENTITY_STORAGE_PROVIDER"]?.Trim() ?? "local";
        if (storageProvider is not ("local" or "teable") || (storageProvider == "teable") != (primaryStore is not null))
            throw new InvalidOperationException("Identity storage provider and registration do not match.");
        _primaryStore = primaryStore;
        _storagePath = ResolveStoragePath(configuration);
        _emailStartPauseFlagPath = ResolveEmailStartPauseFlagPath(configuration, _storagePath);
        LoadSnapshot();
    }

    public IdentitySessionIssueResponse IssueSession(IdentitySessionIssueRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        lock (_mutate)
        {
            RefreshPrimaryLocked();
            PurgeExpiredTicketsLocked();
            return IssueSessionLocked(request);
        }
    }

    public bool IsStorageReady()
    {
        lock (_mutate)
        {
            try { RefreshPrimaryLocked(); return !_primaryWriteUncertain; }
            catch { return false; }
        }
    }

    public EmailAuthStartResponse StartEmailEntry(EmailAuthStartRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        var now = DateTimeOffset.UtcNow;
        var email = NormalizeRequired(request.Email).ToLowerInvariant();
        var displayName = NormalizeOptional(request.DisplayName) ?? DeriveDisplayNameFromEmail(email);
        var subjectId = IdentitySubjectDerivation.FromEmail(email);
        var nextPath = SanitizeNextPath(request.NextPath);

        lock (_mutate)
        {
            RefreshPrimaryLocked();
            PurgeExpiredTicketsLocked();
            PurgeExpiredEmailStartAttemptsLocked(now);
            if (TryGetEmailStartPauseReason(out var pausePreviewNote))
            {
                _logger.LogWarning(
                    "Identity email start blocked for {Email}: paused by {PauseFlagPath}.",
                    email,
                    _emailStartPauseFlagPath);
                _emailDelivery.RecordStartGuardrailBlock(email, "email_start_paused", pausePreviewNote);
                return BuildRejectedEmailStartResponse(
                    subjectId,
                    email,
                    displayName,
                    nextPath,
                    now,
                    deliveryMode: "email_start_paused",
                    previewNote: pausePreviewNote);
            }

            if (!IsEmailStartEnabled())
            {
                const string disabledPreviewNote = "Email sign-in is disabled on this host.";
                _logger.LogWarning("Identity email start blocked for {Email}: disabled by IDENTITY_EMAIL_START_ENABLED.", email);
                _emailDelivery.RecordStartGuardrailBlock(email, "email_start_disabled", disabledPreviewNote);
                return BuildRejectedEmailStartResponse(
                    subjectId,
                    email,
                    displayName,
                    nextPath,
                    now,
                    deliveryMode: "email_start_disabled",
                    previewNote: disabledPreviewNote);
            }

            if (TryBuildEmailStartThrottleResponseLocked(email, displayName, subjectId, nextPath, now, out var blockedResponse))
            {
                return blockedResponse;
            }

            _recentEmailStartAttempts.Add(new EmailStartAttemptState(email, now));
            // Unverified input belongs only to the ticket. Create a new subject
            // after verification without mutating an existing subject at start.
            var ticketId = $"eml_{Guid.NewGuid():N}";
            var ticket = new EmailTicketState
            {
                TicketHash = HashSecret(ticketId),
                SubjectId = subjectId,
                Email = email,
                DisplayName = displayName,
                NextPath = nextPath,
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(15)
            };
            _emailTicketsByHash[ticket.TicketHash] = ticket;
            PersistLocked();
            var delivery = _emailDelivery.DeliverMagicLink(ticket.Email, ticket.DisplayName, ticketId, ticket.NextPath, ticket.ExpiresAtUtc);
            if (!delivery.Delivered && !IsInlinePreviewDelivery(delivery.DeliveryMode))
            {
                _emailTicketsByHash.Remove(ticket.TicketHash);
                PersistLocked();
            }

            return new EmailAuthStartResponse(
                TicketId: IsInlinePreviewDelivery(delivery.DeliveryMode) && delivery.ExposeInlinePreviewTicket ? ticketId : string.Empty,
                SubjectId: ticket.SubjectId,
                Email: ticket.Email,
                DisplayName: ticket.DisplayName,
                NextPath: ticket.NextPath,
                CreatedAtUtc: ticket.CreatedAtUtc,
                ExpiresAtUtc: ticket.ExpiresAtUtc,
                DeliveryMode: delivery.DeliveryMode,
                PreviewNote: delivery.PreviewNote);
        }
    }

    public IdentitySessionIssueResponse CompleteEmailEntry(EmailAuthCompleteRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        var ticketId = NormalizeRequired(request.TicketId);
        var ticketHash = HashSecret(ticketId);
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            PurgeExpiredTicketsLocked();
            if (!_emailTicketsByHash.TryGetValue(ticketHash, out var ticket))
            {
                throw new KeyNotFoundException("Unknown or expired email entry ticket.");
            }

            // Only the recipient of this particular challenge was verified. An
            // unrelated profile address must never acquire verified status.
            if ((request.RecoveryOnly && ticket.NextPath?.StartsWith(
                    "/auth/email/link/callback?token=", StringComparison.Ordinal) != true)
                || (request.ExpectedEmail is not null &&
                 !string.Equals(ticket.Email, request.ExpectedEmail.Trim(), StringComparison.OrdinalIgnoreCase))
                || !string.Equals(ticket.SubjectId, IdentitySubjectDerivation.FromEmail(ticket.Email), StringComparison.Ordinal)
                || (_subjects.TryGetValue(ticket.SubjectId, out var existing)
                    && !string.IsNullOrWhiteSpace(existing.Email)
                    && !string.Equals(existing.Email, ticket.Email, StringComparison.OrdinalIgnoreCase)))
            {
                throw new KeyNotFoundException("Unknown or expired email entry ticket.");
            }
            _emailTicketsByHash.Remove(ticketHash);
            var session = IssueSessionLocked(new IdentitySessionIssueRequest(
                SubjectId: ticket.SubjectId,
                DisplayName: ticket.DisplayName,
                Email: ticket.Email,
                RequestedRoles: new[] { "player" }), preserveExistingSubject: true);
            // IssueSessionLocked committed ticket consumption and session issue
            // together. A second commit could fail after the first was durable.
            return session with { Email = ticket.Email, EmailSignInNextPath = ticket.NextPath };
        }
    }

    public IdentitySessionRevokeResponse RevokeSession(IdentitySessionRevokeRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        var accessToken = NormalizeRequired(request.AccessToken);
        var accessTokenHash = HashSecret(accessToken);
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            if (!_sessionsByAccessTokenHash.TryGetValue(accessTokenHash, out var session))
            {
                return new IdentitySessionRevokeResponse(false, null, null, DateTimeOffset.UtcNow);
            }

            _sessionsByAccessTokenHash.Remove(accessTokenHash);
            PersistLocked();
            return new IdentitySessionRevokeResponse(true, session.SessionId, session.SubjectId, DateTimeOffset.UtcNow);
        }
    }

    public IdentitySubjectErasureResponse EraseSubject(string subjectId)
    {
        string normalizedSubjectId = NormalizeRequired(subjectId);
        DateTimeOffset erasedAtUtc = DateTimeOffset.UtcNow;
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            if (_primaryStore is not null)
                throw new InvalidOperationException("Remote account erasure is not enabled until historical private payload cleanup is implemented.");
            string[] sessionKeys = _sessionsByAccessTokenHash
                .Where(pair => string.Equals(
                    pair.Value.SubjectId,
                    normalizedSubjectId,
                    StringComparison.OrdinalIgnoreCase))
                .Select(static pair => pair.Key)
                .ToArray();
            foreach (string sessionKey in sessionKeys)
            {
                _sessionsByAccessTokenHash.Remove(sessionKey);
            }

            string[] ticketKeys = _emailTicketsByHash
                .Where(pair => string.Equals(
                    pair.Value.SubjectId,
                    normalizedSubjectId,
                    StringComparison.OrdinalIgnoreCase))
                .Select(static pair => pair.Key)
                .ToArray();
            foreach (string ticketKey in ticketKeys)
            {
                _emailTicketsByHash.Remove(ticketKey);
            }

            bool erased = _subjects.Remove(normalizedSubjectId)
                || sessionKeys.Length > 0
                || ticketKeys.Length > 0;
            if (erased)
            {
                PersistLocked();
            }

            return new IdentitySubjectErasureResponse(
                Erased: erased,
                SubjectKeySha256: BuildSubjectErasureKey(normalizedSubjectId),
                RevokedSessionCount: sessionKeys.Length,
                DeletedEmailTicketCount: ticketKeys.Length,
                ErasedAtUtc: erasedAtUtc);
        }
    }

    public IdentitySubjectIncarnationResponse GetSubjectIncarnation(string subjectId)
    {
        string normalized = NormalizeRequired(subjectId);
        lock (_mutate)
        {
            RequireErasureEvidenceLocked();
            if (!_subjects.TryGetValue(normalized, out var subject)) throw new KeyNotFoundException();
            return new(IdentitySubjectIncarnationResponse.CurrentVersion, BuildSubjectErasureKey(normalized), subject.IncarnationId);
        }
    }

    public IdentitySubjectErasureReceipt GetSubjectErasureReceipt(string subjectId, Guid operationId, Guid incarnationId)
    {
        string normalized = NormalizeRequired(subjectId);
        ValidateErasureIds(operationId, incarnationId);
        lock (_mutate)
        {
            RequireErasureEvidenceLocked();
            return FindReceiptLocked(BuildSubjectErasureKey(normalized), operationId, incarnationId)
                ?? throw new KeyNotFoundException();
        }
    }

    public IdentitySubjectErasureReceipt EraseSubject(string subjectId, IdentitySubjectErasureRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string normalized = NormalizeRequired(subjectId);
        ValidateErasureIds(request.OperationId, request.IncarnationId);
        lock (_mutate)
        {
            RequireErasureEvidenceLocked();
            string subjectKey = BuildSubjectErasureKey(normalized);
            var retained = FindReceiptLocked(subjectKey, request.OperationId, request.IncarnationId);
            // A retry can prove a previous deletion even if a new owner now exists.
            if (retained is not null) return retained;
            if (!_subjects.TryGetValue(normalized, out var subject) || subject.IncarnationId != request.IncarnationId)
                throw new IdentityErasureConflictException();

            var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (subject.Email is not null) emails.Add(subject.Email);
            foreach (var key in _sessionsByAccessTokenHash.Where(pair =>
                string.Equals(pair.Value.SubjectId, normalized, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key).ToArray())
                _sessionsByAccessTokenHash.Remove(key);
            foreach (var key in _emailTicketsByHash.Where(pair =>
                string.Equals(pair.Value.SubjectId, normalized, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key).ToArray())
            {
                emails.Add(_emailTicketsByHash[key].Email);
                _emailTicketsByHash.Remove(key);
            }
            _recentEmailStartAttempts.RemoveAll(attempt => emails.Contains(attempt.Email));
            _subjects.Remove(normalized);
            var receipt = new IdentitySubjectErasureReceipt(IdentitySubjectIncarnationResponse.CurrentVersion,
                request.OperationId, subjectKey, request.IncarnationId, DateTimeOffset.UtcNow);
            _erasureReceipts.Add(request.OperationId, receipt);
            // Receipt and removal are one snapshot commit. A failed/ambiguous
            // write poisons this instance; no in-memory receipt may be served.
            PersistLocked();
            return receipt;
        }
    }

    private void RequireErasureEvidenceLocked()
    {
        // Teable CAS alone is insufficient: historical private chunks remain.
        // No remote calls or legacy-delete fallback for the v2 protocol.
        if (_primaryStore is not null) throw new NotSupportedException();
        RefreshPrimaryLocked();
    }

    private static void ValidateErasureIds(Guid operationId, Guid incarnationId)
    {
        if (operationId == Guid.Empty || incarnationId == Guid.Empty) throw new ArgumentException("Missing erasure binding.");
    }

    private IdentitySubjectErasureReceipt? FindReceiptLocked(string subjectKey, Guid operationId, Guid incarnationId)
    {
        if (!_erasureReceipts.TryGetValue(operationId, out var receipt)) return null;
        if (receipt.SubjectKeySha256 != subjectKey || receipt.IncarnationId != incarnationId)
            throw new IdentityErasureConflictException();
        return receipt;
    }

    public IdentitySubjectResponse SetRoles(string subjectId, IdentityRoleSetRequest request)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            var normalizedSubjectId = NormalizeRequired(subjectId);
            var subject = _subjects.TryGetValue(normalizedSubjectId, out var existing)
                ? existing
                : new SubjectState
                {
                    SubjectId = normalizedSubjectId,
                    DisplayName = normalizedSubjectId,
                    UpdatedAtUtc = now
                };

            subject.Roles.Clear();
            foreach (var role in request.Roles.Where(static role => !string.IsNullOrWhiteSpace(role)))
            {
                subject.Roles.Add(role.Trim());
            }

            if (subject.Roles.Count == 0)
            {
                subject.Roles.Add("player");
            }

            subject.UpdatedAtUtc = now;
            _subjects[normalizedSubjectId] = subject;
            PersistLocked();
            return ToSubjectResponse(subject);
        }
    }

    public IdentitySubjectResponse? GetSubject(string subjectId)
    {
        lock (_mutate)
        {
            RefreshPrimaryLocked();
            return _subjects.TryGetValue(subjectId, out var subject)
                ? ToSubjectResponse(subject)
                : null;
        }
    }

    public IdentityIntrospectionResponse Introspect(IdentityIntrospectionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.AccessToken))
        {
            return new IdentityIntrospectionResponse(false, null, null, null, null);
        }

        lock (_mutate)
        {
            RefreshPrimaryLocked();
            var accessTokenHash = HashSecret(request.AccessToken);
            if (!_sessionsByAccessTokenHash.TryGetValue(accessTokenHash, out var session))
            {
                return new IdentityIntrospectionResponse(false, null, null, null, null);
            }

            if (session.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            {
                _sessionsByAccessTokenHash.Remove(accessTokenHash);
                PersistLocked();
                return new IdentityIntrospectionResponse(false, session.SessionId, session.SubjectId, null, session.ExpiresAtUtc);
            }

            var subject = _subjects.TryGetValue(session.SubjectId, out var existing)
                ? existing
                : null;
            return new IdentityIntrospectionResponse(
                Active: true,
                SessionId: session.SessionId,
                SubjectId: session.SubjectId,
                Roles: subject?.Roles.OrderBy(static role => role, StringComparer.OrdinalIgnoreCase).ToArray() ?? Array.Empty<string>(),
                ExpiresAtUtc: session.ExpiresAtUtc);
        }
    }

    private IdentitySessionIssueResponse IssueSessionLocked(IdentitySessionIssueRequest request, bool preserveExistingSubject = false)
    {
        var now = DateTimeOffset.UtcNow;
        var requestedRoles = request.RequestedRoles ?? Array.Empty<string>();
        var ttl = request.RequestedTtl is { } candidate && candidate > TimeSpan.Zero && candidate <= TimeSpan.FromDays(7)
            ? candidate
            : TimeSpan.FromHours(8);

        var subjectId = NormalizeRequired(request.SubjectId);
        // Email possession authorizes a session, not edits to an existing profile.
        // Explicit privileged session issuance retains its existing update path.
        var subject = preserveExistingSubject && _subjects.TryGetValue(subjectId, out var existing)
            ? existing
            : EnsureSubjectLocked(
                subjectId,
                NormalizeOptional(request.DisplayName) ?? subjectId,
                NormalizeOptional(request.Email),
                requestedRoles,
                now);

        var accessToken = BuildToken(subject.SubjectId, "access");
        var refreshToken = BuildToken(subject.SubjectId, "refresh");
        var session = new SessionState
        {
            SessionId = $"sid_{Guid.NewGuid():N}",
            SubjectId = subject.SubjectId,
            AccessTokenHash = HashSecret(accessToken),
            RefreshTokenHash = HashSecret(refreshToken),
            IssuedAtUtc = now,
            ExpiresAtUtc = now.Add(ttl)
        };

        _sessionsByAccessTokenHash[session.AccessTokenHash] = session;
        PersistLocked();
        return new IdentitySessionIssueResponse(
            SessionId: session.SessionId,
            SubjectId: subject.SubjectId,
            DisplayName: subject.DisplayName,
            Email: subject.Email,
            Roles: subject.Roles.OrderBy(static role => role, StringComparer.OrdinalIgnoreCase).ToArray(),
            AccessToken: accessToken,
            RefreshToken: refreshToken,
            IssuedAtUtc: session.IssuedAtUtc,
            ExpiresAtUtc: session.ExpiresAtUtc);
    }

    private SubjectState EnsureSubjectLocked(
        string subjectId,
        string displayName,
        string? email,
        IEnumerable<string> requestedRoles,
        DateTimeOffset now)
    {
        if (!_subjects.TryGetValue(subjectId, out var subject))
        {
            subject = new SubjectState
            {
                SubjectId = subjectId,
                DisplayName = displayName,
                Email = email,
                UpdatedAtUtc = now
            };
        }

        subject.DisplayName = string.IsNullOrWhiteSpace(displayName) ? subject.DisplayName : displayName;
        if (!string.IsNullOrWhiteSpace(email))
        {
            if (!string.Equals(subject.Email, email, StringComparison.OrdinalIgnoreCase))
                subject.IncarnationId = Guid.NewGuid();
            subject.Email = email;
        }

        foreach (var role in requestedRoles.Where(static role => !string.IsNullOrWhiteSpace(role)))
        {
            subject.Roles.Add(role.Trim());
        }

        if (subject.Roles.Count == 0)
        {
            subject.Roles.Add("player");
        }

        subject.UpdatedAtUtc = now;
        _subjects[subjectId] = subject;
        return subject;
    }

    private void LoadSnapshot()
    {
        lock (_mutate)
        {
            if (_primaryStore is not null)
            {
                // No local import or fallback. Empty remote state is a new store,
                // never permission to resurrect a stale local account file.
                RefreshPrimaryLocked();
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_storagePath)!);
            using (AcquireLocalCommitLock())
            {
                RejectInterruptedLocalWrite();
                byte[]? bytes = File.Exists(_storagePath) ? File.ReadAllBytes(_storagePath) : null;
                try
                {
                    var snapshot = bytes is null ? new IdentitySnapshot([], [], [])
                        : JsonSerializer.Deserialize<IdentitySnapshot>(bytes, _jsonOptions)
                            ?? throw new InvalidDataException("Missing identity snapshot.");
                    bool hasFence = File.Exists(LocalProtocolFencePath);
                    bool legacy = snapshot.ErasureContractVersion is null;
                    if (legacy && hasFence || !legacy && !hasFence)
                        throw new InvalidDataException("Identity erasure protocol evidence is missing or downgraded.");
                    ValidateErasureSnapshot(snapshot, legacy);
                    _localStoreOwnerId = legacy ? Guid.NewGuid() : snapshot.StoreOwnerId!.Value;
                    if (hasFence) ValidateLocalProtocolFence();
                    ApplySnapshotLocked(snapshot);
                    _localSnapshotHash = bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));
                    if (legacy)
                    {
                        // The immutable fence is not completion evidence. Persist it
                        // first so an interrupted migration or a downlevel writer
                        // cannot silently mint new incarnations on restart.
                        WriteDurableFile(LocalProtocolFencePath, Encoding.UTF8.GetBytes(LocalProtocolFence));
                        CommitLocalSnapshotLocked(CaptureSnapshotLocked());
                    }
                }
                finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
            }
            PurgeExpiredTicketsLocked();
            _logger.LogInformation(
                "IdentityAccessService loaded {SubjectCount} subjects, {SessionCount} sessions, and {EmailTicketCount} email tickets from {StoragePath}.",
                _subjects.Count, _sessionsByAccessTokenHash.Count, _emailTicketsByHash.Count, _storagePath);
        }
    }

    private void ApplySnapshotLocked(IdentitySnapshot snapshot)
    {
        _subjects.Clear();
        _sessionsByAccessTokenHash.Clear();
        _emailTicketsByHash.Clear();
        _erasureReceipts.Clear();
        foreach (var receipt in snapshot.ErasureReceipts ?? [])
            _erasureReceipts.Add(receipt.OperationId, receipt);

        foreach (var subject in snapshot.Subjects)
        {
            var state = new SubjectState
            {
                SubjectId = subject.SubjectId,
                IncarnationId = subject.IncarnationId ?? Guid.NewGuid(),
                DisplayName = subject.DisplayName,
                Email = subject.Email,
                UpdatedAtUtc = subject.UpdatedAtUtc
            };
            foreach (var role in subject.Roles.Where(static role => !string.IsNullOrWhiteSpace(role)))
            {
                state.Roles.Add(role);
            }

            _subjects[state.SubjectId] = state;
        }

        foreach (var session in snapshot.Sessions)
        {
            var accessTokenHash = NormalizeStoredSecretHash(session.AccessTokenHash, session.AccessToken);
            var refreshTokenHash = NormalizeStoredSecretHash(session.RefreshTokenHash, session.RefreshToken);
            if (string.IsNullOrWhiteSpace(session.SessionId)
                || string.IsNullOrWhiteSpace(session.SubjectId)
                || accessTokenHash is null
                || refreshTokenHash is null)
            {
                continue;
            }

            _sessionsByAccessTokenHash[accessTokenHash] = new SessionState
            {
                SessionId = session.SessionId,
                SubjectId = session.SubjectId,
                AccessTokenHash = accessTokenHash,
                RefreshTokenHash = refreshTokenHash,
                IssuedAtUtc = session.IssuedAtUtc,
                ExpiresAtUtc = session.ExpiresAtUtc
            };
        }

        foreach (var ticket in snapshot.EmailTickets)
        {
            var ticketHash = NormalizeStoredSecretHash(ticket.TicketHash, ticket.TicketId);
            if (ticketHash is null
                || string.IsNullOrWhiteSpace(ticket.SubjectId)
                || string.IsNullOrWhiteSpace(ticket.Email)
                || string.IsNullOrWhiteSpace(ticket.DisplayName))
            {
                continue;
            }

            _emailTicketsByHash[ticketHash] = new EmailTicketState
            {
                TicketHash = ticketHash,
                SubjectId = ticket.SubjectId,
                Email = ticket.Email,
                DisplayName = ticket.DisplayName,
                NextPath = ticket.NextPath,
                CreatedAtUtc = ticket.CreatedAtUtc,
                ExpiresAtUtc = ticket.ExpiresAtUtc
            };
        }

        _recentEmailStartAttempts.Clear();
        _recentEmailStartAttempts.AddRange(snapshot.RecentEmailStartAttempts ?? []);
    }

    private IdentitySnapshot CaptureSnapshotLocked()
        => new IdentitySnapshot(
            Subjects: _subjects.Values
                .OrderBy(static item => item.SubjectId, StringComparer.OrdinalIgnoreCase)
                .Select(item => new IdentitySubjectSnapshot(
                    item.SubjectId,
                    item.DisplayName,
                    item.Email,
                    item.Roles.OrderBy(static role => role, StringComparer.OrdinalIgnoreCase).ToArray(),
                    item.UpdatedAtUtc,
                    _primaryStore is null ? item.IncarnationId : null))
                .ToArray(),
            Sessions: _sessionsByAccessTokenHash.Values
                .OrderBy(static item => item.SubjectId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static item => item.IssuedAtUtc)
                .Select(static item => new IdentitySessionSnapshot(
                    SessionId: item.SessionId,
                    SubjectId: item.SubjectId,
                    AccessTokenHash: item.AccessTokenHash,
                    RefreshTokenHash: item.RefreshTokenHash,
                    IssuedAtUtc: item.IssuedAtUtc,
                    ExpiresAtUtc: item.ExpiresAtUtc))
                .ToArray(),
            EmailTickets: _emailTicketsByHash.Values
                .OrderBy(static item => item.CreatedAtUtc)
                .Select(static item => new IdentityEmailTicketSnapshot(
                    TicketHash: item.TicketHash,
                    SubjectId: item.SubjectId,
                    Email: item.Email,
                    DisplayName: item.DisplayName,
                    NextPath: item.NextPath,
                    CreatedAtUtc: item.CreatedAtUtc,
                    ExpiresAtUtc: item.ExpiresAtUtc))
                .ToArray(),
            RecentEmailStartAttempts: _recentEmailStartAttempts.ToArray(),
            ErasureContractVersion: _primaryStore is null ? IdentitySubjectIncarnationResponse.CurrentVersion : null,
            StoreOwnerId: _primaryStore is null ? _localStoreOwnerId : null,
            ErasureReceipts: _primaryStore is null ? _erasureReceipts.Values.OrderBy(item => item.OperationId).ToArray() : null);

    private void PersistLocked()
    {
        var snapshot = CaptureSnapshotLocked();

        if (_primaryStore is not null)
        {
            if (_primaryWriteUncertain) throw new InvalidOperationException("Identity storage requires reconciliation before continuing.");
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, _jsonOptions);
            TeableRevisionStore.Head? committed = null;
            try
            {
                if (bytes.Length > MaximumPrimarySnapshotBytes) throw new InvalidDataException("Identity snapshot is oversized.");
                ValidatePrimarySnapshot(snapshot);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                committed = _primaryStore.CompareExchangeAsync(PrimaryStream, _primaryHead, Guid.NewGuid(), bytes, deadline.Token)
                    .GetAwaiter().GetResult();
                _primaryHead = committed with { Bytes = [] };
                return;
            }
            catch
            {
                // Memory may contain a mutation which was not acknowledged (or
                // whose response was lost). Never serve that cache as authority.
                _primaryWriteUncertain = true;
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                if (committed is not null) CryptographicOperations.ZeroMemory(committed.Bytes);
            }
        }

        try
        {
            using var commitLock = AcquireLocalCommitLock();
            ValidateLocalHeadLocked();
            CommitLocalSnapshotLocked(snapshot);
        }
        catch
        {
            _localWriteUncertain = true;
            throw;
        }
    }

    // Local commits require cooperating upgraded writers on one local filesystem
    // with exclusive file locks and atomic same-directory rename. This is not a
    // distributed CAS, a mixed-binary deployment guarantee or a remote-store API.
    private string LocalProtocolFencePath => _storagePath + ".erasure-v2";
    private string LocalProtocolFence => $"identity-erasure-v2:{_localStoreOwnerId:D}";

    private FileStream AcquireLocalCommitLock()
        => new(_storagePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private void RejectInterruptedLocalWrite()
    {
        if (File.Exists(_storagePath + ".tmp") || Directory.Exists(_storagePath + ".tmp"))
            throw new InvalidDataException("Identity has an interrupted snapshot write; reconciliation is required.");
    }

    private void ValidateLocalProtocolFence()
    {
        if (!File.Exists(LocalProtocolFencePath) || File.ReadAllText(LocalProtocolFencePath) != LocalProtocolFence)
            throw new InvalidDataException("Identity storage ownership or protocol changed.");
    }

    private void ValidateLocalHeadLocked()
    {
        if (_localWriteUncertain) throw new InvalidOperationException("Identity storage requires reconciliation before continuing.");
        try
        {
            RejectInterruptedLocalWrite();
            ValidateLocalProtocolFence();
            byte[] bytes = File.ReadAllBytes(_storagePath);
            try
            {
                if (Convert.ToHexString(SHA256.HashData(bytes)) != _localSnapshotHash)
                    throw new InvalidDataException("Identity snapshot changed; reopen the provider before continuing.");
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch
        {
            _localWriteUncertain = true;
            throw;
        }
    }

    private static void WriteDurableFile(string path, byte[] bytes)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            Options = FileOptions.WriteThrough
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private void CommitLocalSnapshotLocked(IdentitySnapshot snapshot)
    {
        ValidateErasureSnapshot(snapshot, legacy: false);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, _jsonOptions);
        try
        {
            if (bytes.Length > MaximumPrimarySnapshotBytes) throw new InvalidDataException("Identity snapshot is oversized.");
            // Never remove a failed staging file: its presence fences both this
            // process and restart from reporting an uncommitted receipt.
            WriteDurableFile(_storagePath + ".tmp", bytes);
            File.Move(_storagePath + ".tmp", _storagePath, overwrite: true);
            _localSnapshotHash = Convert.ToHexString(SHA256.HashData(bytes));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void ValidateErasureSnapshot(IdentitySnapshot snapshot, bool legacy)
    {
        if (snapshot.Subjects is null || snapshot.Sessions is null || snapshot.EmailTickets is null)
            throw new InvalidDataException("Incomplete identity snapshot.");
        if (legacy)
        {
            if (snapshot.StoreOwnerId is not null || snapshot.ErasureReceipts is not null
                || snapshot.Subjects.Any(subject => subject is null || subject.IncarnationId is not null))
                throw new InvalidDataException("Mixed identity erasure protocol versions.");
        }
        else if (snapshot.ErasureContractVersion != IdentitySubjectIncarnationResponse.CurrentVersion
            || snapshot.StoreOwnerId is null || snapshot.StoreOwnerId == Guid.Empty || snapshot.ErasureReceipts is null)
            throw new InvalidDataException("Unsupported or incomplete identity erasure protocol.");

        var subjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var incarnations = new HashSet<Guid>();
        foreach (var subject in snapshot.Subjects)
        {
            if (subject is null || string.IsNullOrWhiteSpace(subject.SubjectId) || subject.Roles is null
                || !subjects.Add(subject.SubjectId)
                || (!legacy && (subject.IncarnationId is null || subject.IncarnationId == Guid.Empty
                    || !incarnations.Add(subject.IncarnationId.Value))))
                throw new InvalidDataException("Invalid identity subject incarnation.");
        }
        var operations = new HashSet<Guid>();
        foreach (var receipt in snapshot.ErasureReceipts ?? [])
        {
            if (receipt is null || receipt.ContractVersion != IdentitySubjectIncarnationResponse.CurrentVersion
                || receipt.OperationId == Guid.Empty || !operations.Add(receipt.OperationId)
                || receipt.IncarnationId == Guid.Empty || !incarnations.Add(receipt.IncarnationId)
                || receipt.SubjectKeySha256 is null || receipt.SubjectKeySha256.Length != 64
                || receipt.SubjectKeySha256.Any(static ch => ch is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                || receipt.ErasedAtUtc == default)
                throw new InvalidDataException("Invalid identity erasure receipt.");
        }
    }

    private void RefreshPrimaryLocked()
    {
        if (_primaryStore is null)
        {
            using var commitLock = AcquireLocalCommitLock();
            ValidateLocalHeadLocked();
            return;
        }
        if (_primaryWriteUncertain) throw new InvalidOperationException("Identity storage requires reconciliation before continuing.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var head = _primaryStore.ReadAsync(PrimaryStream, deadline.Token).GetAwaiter().GetResult();
        try
        {
            if (head is null)
            {
                if (_primaryHead is not null) throw new InvalidDataException("Identity primary state regressed.");
                ApplySnapshotLocked(new([], [], []));
                return;
            }
            if (_primaryHead is not null && (head.Revision < _primaryHead.Revision
                || head.Revision == _primaryHead.Revision && (head.Commit != _primaryHead.Commit || head.Sha256 != _primaryHead.Sha256)))
                throw new InvalidDataException("Identity primary state regressed.");
            if (head.Bytes.Length > MaximumPrimarySnapshotBytes) throw new InvalidDataException("Identity snapshot is oversized.");
            var snapshot = JsonSerializer.Deserialize<IdentitySnapshot>(head.Bytes, _jsonOptions)
                ?? throw new InvalidDataException("Identity primary snapshot is invalid.");
            ValidatePrimarySnapshot(snapshot);
            ApplySnapshotLocked(snapshot);
            _primaryHead = head with { Bytes = [] };
        }
        finally { if (head is not null) CryptographicOperations.ZeroMemory(head.Bytes); }
    }

    private static void ValidatePrimarySnapshot(IdentitySnapshot snapshot)
    {
        if (snapshot.Subjects is null || snapshot.Sessions is null || snapshot.EmailTickets is null)
            throw new InvalidDataException("Incomplete identity primary snapshot.");
        var subjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var subject in snapshot.Subjects)
            if (subject is null || string.IsNullOrWhiteSpace(subject.SubjectId) || string.IsNullOrWhiteSpace(subject.DisplayName)
                || subject.Roles is null || subject.Roles.Any(string.IsNullOrWhiteSpace) || !subjects.Add(subject.SubjectId))
                throw new InvalidDataException("Invalid identity primary subject.");
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        var sessionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in snapshot.Sessions)
            if (session is null || !subjects.Contains(session.SubjectId) || string.IsNullOrWhiteSpace(session.SessionId)
                || !CanonicalHash(session.AccessTokenHash) || !CanonicalHash(session.RefreshTokenHash)
                || session.AccessToken is not null || session.RefreshToken is not null
                || !sessions.Add(session.AccessTokenHash!) || !sessionIds.Add(session.SessionId)
                || session.ExpiresAtUtc <= session.IssuedAtUtc)
                throw new InvalidDataException("Invalid identity primary session.");
        var tickets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ticket in snapshot.EmailTickets)
            if (ticket is null || string.IsNullOrWhiteSpace(ticket.SubjectId) || !CanonicalHash(ticket.TicketHash)
                || ticket.TicketId is not null || !tickets.Add(ticket.TicketHash!)
                || string.IsNullOrWhiteSpace(ticket.Email) || string.IsNullOrWhiteSpace(ticket.DisplayName)
                // New accounts remain pending until verified. Orphan tickets
                // must still bind to the exact subject derived from their email.
                || (!subjects.Contains(ticket.SubjectId)
                    && !string.Equals(ticket.SubjectId, IdentitySubjectDerivation.FromEmail(ticket.Email), StringComparison.Ordinal))
                || ticket.ExpiresAtUtc <= ticket.CreatedAtUtc)
                throw new InvalidDataException("Invalid identity primary ticket.");
        if (snapshot.RecentEmailStartAttempts?.Any(attempt => attempt is null || string.IsNullOrWhiteSpace(attempt.Email)) == true)
            throw new InvalidDataException("Invalid identity primary throttle state.");
    }

    private static bool CanonicalHash(string? value)
        => value is not null && TryNormalizeSha256Hash(value, out string canonical) && canonical == value;

    private void PurgeExpiredTicketsLocked()
    {
        var expired = _emailTicketsByHash
            .Where(static pair => pair.Value.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            .Select(static pair => pair.Key)
            .ToArray();
        foreach (var ticketHash in expired)
        {
            _emailTicketsByHash.Remove(ticketHash);
        }

        var expiredSessions = _sessionsByAccessTokenHash
            .Where(static pair => pair.Value.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            .Select(static pair => pair.Key)
            .ToArray();
        foreach (var accessTokenHash in expiredSessions)
        {
            _sessionsByAccessTokenHash.Remove(accessTokenHash);
        }

        if (expired.Length > 0 || expiredSessions.Length > 0)
        {
            PersistLocked();
        }
    }

    private static string ResolveStoragePath(IConfiguration configuration)
    {
        var configured = configuration["CHUMMER_IDENTITY_STORE_PATH"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        return Path.Combine(ResolveDefaultStateRoot(configuration), "identity", "identity-store.json");
    }

    private static string BuildSubjectErasureKey(string subjectId)
    {
        byte[] input = Encoding.UTF8.GetBytes($"chummer.identity.subject-erasure.v1\0{subjectId.ToLowerInvariant()}");
        try
        {
            return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    private static string ResolveEmailStartPauseFlagPath(IConfiguration configuration, string storagePath)
    {
        var configured = configuration["CHUMMER_AUTH_SIGNIN_AUTOMATION_PAUSE_FLAG"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        var storageDirectory = Path.GetDirectoryName(storagePath);
        if (!string.IsNullOrWhiteSpace(storageDirectory))
        {
            return Path.Combine(storageDirectory, "auth_signin_automation_paused.flag");
        }

        return Path.Combine(ResolveDefaultStateRoot(configuration), "identity", "auth_signin_automation_paused.flag");
    }

    private static string ResolveDefaultStateRoot(IConfiguration configuration)
    {
        var configuredStateRoot = configuration["CHUMMER_IDENTITY_STATE_ROOT"]?.Trim()
                                  ?? configuration["CHUMMER_RUNTIME_STATE_ROOT"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configuredStateRoot))
        {
            return Path.GetFullPath(configuredStateRoot);
        }

        var xdgStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrWhiteSpace(xdgStateHome))
        {
            return Path.Combine(Path.GetFullPath(xdgStateHome), "chummer-run");
        }

        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localData))
        {
            return Path.Combine(localData, "Chummer", "Run");
        }

        return Path.Combine(AppContext.BaseDirectory, ".chummer-state");
    }

    private static string? NormalizeStoredSecretHash(string? storedHash, string? legacyPlainSecret)
    {
        var normalizedHash = NormalizeOptional(storedHash);
        if (normalizedHash is not null)
        {
            if (TryNormalizeSha256Hash(normalizedHash, out var canonicalHash))
            {
                return canonicalHash;
            }

            return HashSecret(normalizedHash);
        }

        var legacySecret = NormalizeOptional(legacyPlainSecret);
        return legacySecret is null ? null : HashSecret(legacySecret);
    }

    private static bool TryNormalizeSha256Hash(string value, out string canonicalHash)
    {
        const string prefix = "sha256:";
        canonicalHash = string.Empty;
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hex = value[prefix.Length..];
        if (hex.Length != 64 || hex.Any(static ch => !Uri.IsHexDigit(ch)))
        {
            return false;
        }

        canonicalHash = $"{prefix}{hex.ToLowerInvariant()}";
        return true;
    }

    private static string HashSecret(string secret)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeRequired(secret)));
        return $"sha256:{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    private bool TryGetEmailStartPauseReason(out string previewNote)
    {
        previewNote = string.Empty;

        try
        {
            if (!File.Exists(_emailStartPauseFlagPath))
            {
                return false;
            }

            previewNote = NormalizeOptional(File.ReadAllText(_emailStartPauseFlagPath))
                          ?? "Email sign-in is paused on this host.";
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Identity email start pause flag at {PauseFlagPath} could not be read; failing closed.",
                _emailStartPauseFlagPath);
            previewNote = "Email sign-in is paused on this host.";
            return true;
        }
    }

    private bool IsEmailStartEnabled()
        => ResolveBool(_configuration["IDENTITY_EMAIL_START_ENABLED"], defaultValue: false);

    private void PurgeExpiredEmailStartAttemptsLocked(DateTimeOffset now)
    {
        var retentionSeconds = Math.Max(
            ResolvePositiveInt(_configuration["IDENTITY_EMAIL_START_WINDOW_SECONDS"], defaultValue: 900),
            ResolveNonNegativeInt(_configuration["IDENTITY_EMAIL_START_MIN_SECONDS_BETWEEN_RECIPIENT_ATTEMPTS"], defaultValue: 120));
        var cutoff = now.AddSeconds(-Math.Max(retentionSeconds, 60));
        _recentEmailStartAttempts.RemoveAll(attempt => attempt.OccurredAtUtc < cutoff);
    }

    private bool TryBuildEmailStartThrottleResponseLocked(
        string email,
        string displayName,
        string subjectId,
        string? nextPath,
        DateTimeOffset now,
        out EmailAuthStartResponse response)
    {
        var windowSeconds = ResolvePositiveInt(_configuration["IDENTITY_EMAIL_START_WINDOW_SECONDS"], defaultValue: 900);
        var globalLimit = ResolveNonNegativeInt(_configuration["IDENTITY_EMAIL_START_MAX_ATTEMPTS_PER_WINDOW"], defaultValue: 60);
        var recipientLimit = ResolvePositiveInt(_configuration["IDENTITY_EMAIL_START_MAX_ATTEMPTS_PER_RECIPIENT_PER_WINDOW"], defaultValue: 3);
        var recipientCooldownSeconds = ResolveNonNegativeInt(_configuration["IDENTITY_EMAIL_START_MIN_SECONDS_BETWEEN_RECIPIENT_ATTEMPTS"], defaultValue: 120);
        var windowStart = now.AddSeconds(-windowSeconds);

        var globalAttempts = _recentEmailStartAttempts.Count(attempt => attempt.OccurredAtUtc >= windowStart);
        if (globalLimit > 0 && globalAttempts >= globalLimit)
        {
            const string previewNote = "Email sign-in is temporarily rate-limited on this host. Try again later.";
            _logger.LogWarning(
                "Identity email start blocked for {Email}: global limit {AttemptCount}/{Limit} in {WindowSeconds}s.",
                email,
                globalAttempts,
                globalLimit,
                windowSeconds);
            _emailDelivery.RecordStartGuardrailBlock(email, "email_start_rate_limited", previewNote);
            response = BuildRejectedEmailStartResponse(
                subjectId,
                email,
                displayName,
                nextPath,
                now,
                deliveryMode: "email_start_rate_limited",
                previewNote: previewNote);
            return true;
        }

        var recipientAttempts = _recentEmailStartAttempts
            .Where(attempt => string.Equals(attempt.Email, email, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(attempt => attempt.OccurredAtUtc)
            .ToArray();
        if (recipientCooldownSeconds > 0 && recipientAttempts.Length > 0)
        {
            var earliestNextAttemptAt = recipientAttempts[0].OccurredAtUtc.AddSeconds(recipientCooldownSeconds);
            if (earliestNextAttemptAt > now)
            {
                const string previewNote = "Email sign-in is cooling down for this address. Wait before requesting another link.";
                _logger.LogWarning(
                    "Identity email start blocked for {Email}: recipient cooldown active until {NextAttemptAtUtc:O}.",
                    email,
                    earliestNextAttemptAt);
                _emailDelivery.RecordStartGuardrailBlock(email, "email_start_rate_limited", previewNote);
                response = BuildRejectedEmailStartResponse(
                    subjectId,
                    email,
                    displayName,
                    nextPath,
                    now,
                    deliveryMode: "email_start_rate_limited",
                    previewNote: previewNote);
                return true;
            }
        }

        var recentRecipientAttempts = recipientAttempts.Count(attempt => attempt.OccurredAtUtc >= windowStart);
        if (recipientLimit > 0 && recentRecipientAttempts >= recipientLimit)
        {
            const string previewNote = "Email sign-in has reached the retry limit for this address. Try again later.";
            _logger.LogWarning(
                "Identity email start blocked for {Email}: recipient limit {AttemptCount}/{Limit} in {WindowSeconds}s.",
                email,
                recentRecipientAttempts,
                recipientLimit,
                windowSeconds);
            _emailDelivery.RecordStartGuardrailBlock(email, "email_start_rate_limited", previewNote);
            response = BuildRejectedEmailStartResponse(
                subjectId,
                email,
                displayName,
                nextPath,
                now,
                deliveryMode: "email_start_rate_limited",
                previewNote: previewNote);
            return true;
        }

        response = default!;
        return false;
    }

    private static EmailAuthStartResponse BuildRejectedEmailStartResponse(
        string subjectId,
        string email,
        string displayName,
        string? nextPath,
        DateTimeOffset now,
        string deliveryMode,
        string previewNote)
        => new(
            TicketId: string.Empty,
            SubjectId: subjectId,
            Email: email,
            DisplayName: displayName,
            NextPath: nextPath,
            CreatedAtUtc: now,
            ExpiresAtUtc: now,
            DeliveryMode: deliveryMode,
            PreviewNote: previewNote);

    private static bool IsInlinePreviewDelivery(string deliveryMode)
        => string.Equals(deliveryMode, "preview_inline_link", StringComparison.OrdinalIgnoreCase);

    private static string DeriveDisplayNameFromEmail(string email)
    {
        var localPart = email.Split('@', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(localPart))
        {
            return "Runner";
        }

        var words = localPart
            .Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static segment => char.ToUpperInvariant(segment[0]) + segment[1..])
            .ToArray();
        return words.Length == 0 ? "Runner" : string.Join(" ", words);
    }

    private static string SanitizeNextPath(string? nextPath)
    {
        if (string.IsNullOrWhiteSpace(nextPath))
        {
            return "/home";
        }

        var trimmed = nextPath.Trim();
        return trimmed.StartsWith("/", StringComparison.Ordinal) && !trimmed.StartsWith("//", StringComparison.Ordinal)
            ? trimmed
            : "/home";
    }

    private static string NormalizeRequired(string value)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A required identity value was blank.")
            : value.Trim();

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool ResolveBool(string? value, bool defaultValue)
        => bool.TryParse(value, out var parsed) ? parsed : defaultValue;

    private static int ResolvePositiveInt(string? value, int defaultValue)
        => int.TryParse(value, out var parsed) && parsed > 0 ? parsed : defaultValue;

    private static int ResolveNonNegativeInt(string? value, int defaultValue)
        => int.TryParse(value, out var parsed) && parsed >= 0 ? parsed : defaultValue;

    private static string BuildToken(string subjectId, string tokenType)
    {
        var entropy = RandomNumberGenerator.GetBytes(24);
        var payload = $"{tokenType}:{subjectId}:{Convert.ToBase64String(entropy)}:{DateTimeOffset.UtcNow:O}";
        var bytes = Encoding.UTF8.GetBytes(payload);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static IdentitySubjectResponse ToSubjectResponse(SubjectState subject) =>
        new(
            SubjectId: subject.SubjectId,
            DisplayName: subject.DisplayName,
            Email: subject.Email,
            Roles: subject.Roles.OrderBy(static role => role, StringComparer.OrdinalIgnoreCase).ToArray(),
            UpdatedAtUtc: subject.UpdatedAtUtc);
}
