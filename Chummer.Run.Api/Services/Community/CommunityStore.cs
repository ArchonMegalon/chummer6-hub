using System.Text.Json;
using System.Security.Cryptography;
using Chummer.Storage.Teable;
using Chummer.Campaign.Contracts;
using Chummer.Run.Api.Contracts;
using Chummer.Run.Contracts.Boosters;
using Chummer.Run.Contracts.Community;
using Chummer.Run.Contracts.Entitlements;
using Chummer.Run.Contracts.Ledger;
using Chummer.Run.Contracts.Leaderboards;
using Chummer.Run.Contracts.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Chummer.Run.Api.Services.Community;

public sealed class CommunityStore : IDisposable
{
    private readonly object _gate = new();
    private readonly TeableRevisionStore? _primary;
    private readonly bool _ownsPrimary;
    private TeableRevisionStore.Head? _primaryHead;
    private int _scopeDepth;
    private bool _primaryFailed;
    private bool _localRollbackFailed;
    private bool _deferPrimaryCommit;
    private const string PrimaryStream = "community";
    // v3 retains invitation failure windows across replicas/restarts. Older
    // writers must reject this envelope instead of dropping admission state.
    private const string PrimarySchema = "chummer.hub.community-primary/v3";
    // A v3 writer must never erase the settings on a live or accepted invite.
    private const string BriefSchema = "chummer.hub.community-primary/v4";
    // Older writers must not discard an explicitly confirmed workspace association.
    private const string GrantReviewSchema = "chummer.hub.community-primary/v5";
    private const int MaximumPrimaryBytes = 16 * 1024 * 1024;
    private sealed record PrimaryEnvelope(string Schema, CommunityStoreSnapshot Snapshot);
    private readonly ILogger<CommunityStore> _logger;
    private readonly string _storagePath;
    private readonly IConfiguration _accountErasureConfiguration;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public CommunityStore(IConfiguration configuration, ILogger<CommunityStore> logger,
        TeableRevisionStore? primary = null, bool ownsPrimary = false)
    {
        _logger = logger;
        _accountErasureConfiguration = configuration;
        string provider = configuration["CHUMMER_COMMUNITY_STORAGE_PROVIDER"] ?? "local";
        if (provider is not ("local" or "teable") || (provider == "teable") != (primary is not null))
            throw new InvalidOperationException("Community storage requires an explicit, matching provider configuration.");
        _primary = primary;
        _ownsPrimary = ownsPrimary;
        _storagePath = primary is null ? ResolveStoragePath(configuration) : string.Empty;
        if (primary is null) Load();
        else { using var scope = Enter(); }
    }

    // Legacy local callers may still lock Gate. A remote operation must enter
    // explicitly so no unconverted caller can authorize from a cached snapshot.
    public object Gate
    {
        get
        {
            EnsurePrimaryUsable();
            return _primary is null || (Monitor.IsEntered(_gate) && _scopeDepth > 0)
                ? _gate : throw new InvalidOperationException("Primary community access requires an explicit store scope.");
        }
    }
    public bool IsPrimary => _primary is not null;
    public string StoragePath => !IsPrimary ? _storagePath
        : throw new InvalidOperationException("Primary community storage has no authoritative local file.");

    public IDisposable Enter()
    {
        Monitor.Enter(_gate);
        try
        {
            EnsurePrimaryUsable();
            // Nested domain operations share the outer snapshot. Reloading here
            // would discard the outer operation's uncommitted changes.
            if (_primary is not null && _scopeDepth == 0) LoadPrimaryLocked();
            _scopeDepth++;
            return new Scope(this);
        }
        catch { Monitor.Exit(_gate); throw; }
    }

    private sealed class Scope(CommunityStore store) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            if (!Monitor.IsEntered(store._gate))
                throw new InvalidOperationException("Community scopes are synchronous and thread-affine.");
            _disposed = true;
            store._scopeDepth--;
            Monitor.Exit(store._gate);
        }
    }

    public void Dispose() { if (_ownsPrimary) _primary?.Dispose(); }

    private void EnsurePrimaryUsable()
    {
        if (_localRollbackFailed)
            throw new InvalidOperationException("Community local state requires account-erasure recovery before reuse.");
        if (_primaryFailed)
            throw new InvalidOperationException("Community primary state requires cold reconciliation.");
    }

    private void LoadPrimaryLocked()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        TeableRevisionStore.Head? head = null;
        try
        {
            head = _primary!.ReadAsync(PrimaryStream, deadline.Token).GetAwaiter().GetResult();
            if (_primaryHead is not null && (head is null || head.Revision < _primaryHead.Revision
                || (head.Revision == _primaryHead.Revision && head.Sha256 != _primaryHead.Sha256)))
                throw new InvalidDataException("Community primary authority regressed or changed identity.");
            CommunityStoreSnapshot snapshot;
            if (head is null) snapshot = EmptySnapshot();
            else
            {
                if (head.Bytes.Length > MaximumPrimaryBytes) throw new InvalidDataException("Community primary state is oversized.");
                var envelope = JsonSerializer.Deserialize<PrimaryEnvelope>(head.Bytes, _jsonOptions);
                if (envelope is not { Snapshot: not null }
                    || envelope.Schema != PrimarySchemaFor(envelope.Snapshot))
                    throw new InvalidDataException("Community primary schema is invalid.");
                snapshot = envelope.Snapshot;
                ValidatePrimarySnapshot(snapshot);
            }
            ApplySnapshotLocked(snapshot);
            _primaryHead = head is null ? null : head with { Bytes = [] };
        }
        catch { _primaryFailed = true; throw; }
        finally { if (head is not null) CryptographicOperations.ZeroMemory(head.Bytes); }
    }

    private static CommunityStoreSnapshot EmptySnapshot() => new([], [], [], [], [], [], [], [], [], [], [], [], [],
        CampaignInviteAttempts: new Dictionary<string, CampaignInviteAttemptWindow>());

    private static string PrimarySchemaFor(CommunityStoreSnapshot snapshot)
        => snapshot.RunnerGrantReviews is { Count: > 0 } ? GrantReviewSchema
            : snapshot.RunnerBriefs is { Count: > 0 } ? BriefSchema : PrimarySchema;

    private static void ValidateRunnerGrantReviews(IReadOnlyList<RunnerGrantReviewBinding>? bindings)
    {
        static bool Id(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128
            && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
        static bool Digest(string? value) => value is { Length: 64 }
            && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
        var tickets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reviews = new HashSet<string>(StringComparer.Ordinal);
        var workspaces = new HashSet<(string, string)>();
        var runners = new HashSet<(string, string)>();
        foreach (var binding in bindings ?? [])
        {
            if (binding is null || !Id(binding.UserId) || !Id(binding.GroupId) || !Id(binding.MembershipId)
                || !Id(binding.RunnerTicketId) || !Id(binding.RunnerDossierId)
                || !Guid.TryParseExact(binding.ReviewId, "N", out var review) || review == Guid.Empty
                || !Guid.TryParseExact(binding.BriefRevision, "N", out var brief) || brief == Guid.Empty
                || string.IsNullOrWhiteSpace(binding.WorkspaceId) || binding.WorkspaceId.Length > 128
                || binding.WorkspaceId != binding.WorkspaceId.Trim() || binding.WorkspaceId.Any(char.IsControl)
                || binding.Version <= 0 || binding.RemoteRevision <= 0
                || !Digest(binding.WorkspaceOwnerSha256) || !Digest(binding.ServerTokenSha256) || !Digest(binding.ContinuationDigest)
                || !tickets.Add(binding.RunnerTicketId) || !reviews.Add(binding.ReviewId)
                || !workspaces.Add((binding.WorkspaceOwnerSha256, binding.WorkspaceId))
                || !runners.Add((binding.UserId, binding.RunnerDossierId)))
                throw new InvalidDataException("Runner grant review bindings are invalid or conflicting.");
        }
    }

    private static void ValidatePrimarySnapshot(CommunityStoreSnapshot snapshot)
    {
        if (snapshot.Users is null || snapshot.Groups is null || snapshot.JoinCodes is null
            || snapshot.Campaigns is null || snapshot.BoostCodes is null || snapshot.SponsorSessions is null
            || snapshot.LinkedIdentities is null || snapshot.ChannelLinks is null || snapshot.Receipts is null
            || snapshot.LedgerEntries is null || snapshot.RewardEntries is null
            || snapshot.EntitlementEntries is null || snapshot.Badges is null)
            throw new InvalidDataException("Community primary state is incomplete.");
        var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var user in snapshot.Users)
        {
            if (user is null || string.IsNullOrWhiteSpace(user.UserId) || string.IsNullOrWhiteSpace(user.SubjectId)
                || user.LinkedPrincipals is null || user.GroupIds is null || !users.Add(user.UserId))
                throw new InvalidDataException("Community primary user identity is invalid.");
            foreach (string subject in user.LinkedPrincipals.Prepend(user.SubjectId))
            {
                if (string.IsNullOrWhiteSpace(subject) || subject != subject.Trim()
                    || (subjects.TryGetValue(subject, out string? owner) && owner != user.UserId))
                    throw new InvalidDataException("Community primary principal ownership is ambiguous.");
                subjects[subject] = user.UserId;
            }
        }
        if (snapshot.Groups.Any(group => group is null || string.IsNullOrWhiteSpace(group.GroupId))
            || snapshot.Groups.Select(group => group.GroupId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != snapshot.Groups.Count)
            throw new InvalidDataException("Community primary group identity is invalid.");
        CampaignArtifactRegistryBridge.ValidatePrimaryBackup(snapshot.CampaignArtifactRegistry);
        if (snapshot.CampaignInviteAttempts is null || snapshot.CampaignInviteAttempts.Any(item =>
                !users.Contains(item.Key) || item.Value is null || item.Value.Failures is < 1 or > 10
                || item.Value.WindowStartedAtUtc == default
                || item.Value.WindowStartedAtUtc > DateTimeOffset.MaxValue.AddMinutes(-10))
            || snapshot.CampaignInviteAttempts.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count()
                != snapshot.CampaignInviteAttempts.Count)
            throw new InvalidDataException("Primary campaign invitation admission state is invalid.");
        if (snapshot.AftermathPackages is { Count: > 0 })
        {
            var artifactIds = snapshot.CampaignArtifactRegistry?.Artifacts
                .Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (artifactIds is null || snapshot.AftermathPackages.Any(item => !artifactIds.Contains(item.ArtifactId)))
                throw new InvalidDataException("Primary aftermath packages require their campaign artifact metadata.");
        }
    }
    public Dictionary<string, HubUserDto> UsersById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> UserIdBySubjectId { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, GroupDto> GroupsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, JoinCodeDto> JoinCodesByValue { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, GroupRunnerBrief> RunnerBriefs { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, RunnerGrantReviewBinding> RunnerGrantReviews { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RunnerTicketDto> RunnerTicketsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ChronicleProjectDto> ChronicleProjectsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, BoostCampaignDto> CampaignsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, BoostCodeDto> BoostCodesByValue { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, SponsorSessionState> SponsorSessionsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<LinkedIdentityDto> LinkedIdentities { get; } = new();
    public List<ChannelLinkDto> ChannelLinks { get; } = new();
    public List<ContributionReceiptDto> Receipts { get; } = new();
    public List<LedgerEntryDto> LedgerEntries { get; } = new();
    public List<RewardJournalEntryDto> RewardEntries { get; } = new();
    public List<EntitlementGrantDto> EntitlementEntries { get; } = new();
    public List<BadgeDto> Badges { get; } = new();
    public Dictionary<string, HubUserExperienceDto> UserExperienceByUserId { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ParticipationOperatorNotificationReceipt> ParticipationNotificationReceipts { get; } = new();
    public List<BlackLedgerNewsDeliveryReceipt> BlackLedgerNewsDeliveryReceipts { get; } = new();
    public List<BlackLedgerInboxEntry> BlackLedgerInboxEntries { get; } = new();
    public List<BlackLedgerAdvisoryVoteReceipt> BlackLedgerAdvisoryVoteReceipts { get; } = new();
    public List<BlackLedgerAdvisoryMailReceipt> BlackLedgerAdvisoryMailReceipts { get; } = new();
    public List<BlackLedgerDispatch> BlackLedgerDispatches { get; } = new();
    public List<DispatchDraft> BlackLedgerDispatchDrafts { get; } = new();
    public List<DispatchGateReceipt> BlackLedgerDispatchGateReceipts { get; } = new();
    public List<DispatchApprovalReceipt> BlackLedgerDispatchApprovalReceipts { get; } = new();
    public List<DispatchPublicationReceipt> BlackLedgerDispatchPublicationReceipts { get; } = new();
    public List<HeyyScamChatConversationState> HeyyScamChatConversations { get; } = new();
    public List<HeyyScamChatDigestReceipt> HeyyScamChatDigestReceipts { get; } = new();
    public List<HeyyScamChatApprovalReceipt> HeyyScamChatApprovalReceipts { get; } = new();
    public List<HeyyScamChatOperatorSummaryReceipt> HeyyScamChatOperatorSummaryReceipts { get; } = new();
    public List<ExecutiveAssistantChannelConversationState> ExecutiveAssistantChannelConversations { get; } = new();
    public List<ExecutiveAssistantChannelMessageState> ExecutiveAssistantChannelMessages { get; } = new();
    public List<ImportantWorkItemProjection> ImportantWorkItems { get; } = new();
    public Dictionary<string, RunnerDossierProjection> DossiersById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CrewProjection> CrewsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CampaignProjection> CampaignSpinesById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RunProjection> RunsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<RosterTransferProjection> RosterTransfers { get; } = new();
    public List<DossierMovementReceiptProjection> DossierMovements { get; } = new();
    public List<GovernedPrepLaunchProjection> PrepLaunches { get; } = new();
    public List<TravelPrefetchReceiptProjection> TravelPrefetchReceipts { get; } = new();
    public List<AftermathRecapPackageProjection> AftermathPackages { get; } = new();
    public List<CampaignAdoptionProjection> CampaignAdoptions { get; } = new();
    public List<RunnerGoalProjection> RunnerGoals { get; } = new();
    public List<ResolutionReportApprovalProjection> ResolutionReportApprovals { get; } = new();
    public List<WorldTickProjection> WorldTicks { get; } = new();
    public List<PlayerSafeNewsProjection> PlayerSafeNews { get; } = new();
    public List<OpenRunListingProjection> OpenRuns { get; } = new();
    public List<OpenRunJoinRequestProjection> OpenRunJoinRequests { get; } = new();
    public List<OpenRunRosterEntryProjection> OpenRunRoster { get; } = new();
    public List<OpenRunScheduleReceiptProjection> OpenRunSchedules { get; } = new();
    public List<OpenRunMeetingHandoffProjection> OpenRunMeetingHandoffs { get; } = new();
    public List<OpenRunCloseoutProjection> OpenRunCloseouts { get; } = new();
    internal Dictionary<string, CampaignCollaborationInviteState> CampaignCollaborationInvitesById { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> CampaignInviteIdByCodeLookupSha256 { get; } = new(StringComparer.Ordinal);
    internal List<CampaignCharacterBindingState> CampaignCharacterBindings { get; } = new();
    internal List<CampaignSharedSheetAuditState> CampaignSharedSheetAudit { get; } = new();
    internal Dictionary<string, CampaignRunsiteState> CampaignRunsitesByRunId { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, CampaignCreationIdempotencyState> CampaignCreationsByIdempotencyKey { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, CampaignInviteCreationIdempotencyState> CampaignInviteCreationsByIdempotencyKey { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, CampaignInviteAttemptWindow> CampaignInviteAttemptsByUserId { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, CampaignRunsiteDraftIdempotencyState> CampaignRunsiteDraftCommandsByIdempotencyKey { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, CampaignRunsitePublishIdempotencyState> CampaignRunsitePublishCommandsByIdempotencyKey { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, CampaignRedemptionIdempotencyState> CampaignRedemptionsByIdempotencyKey { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, CampaignSheetEditIdempotencyState> CampaignSheetEditsByIdempotencyKey { get; } = new(StringComparer.Ordinal);
    internal List<CampaignGmAuthorityAuditState> CampaignGmAuthorityAudit { get; } = new();
    internal Dictionary<string, CampaignGmAuthorityIdempotencyState> CampaignGmAuthorityCommandsByIdempotencyKey { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, CampaignTeardownIdempotencyState> CampaignTeardownsByIdempotencyKey { get; } = new(StringComparer.Ordinal);
    internal Action? CampaignCollaborationPersistenceFaultInjector { get; set; }
    internal Action? AccountErasurePersistenceFaultInjector { get; set; }
    internal Action? AccountErasureMarkerPublicationFaultInjector { get; set; }
    internal Dictionary<string, CommunityAccountErasureCheckpoint> AccountErasureCheckpoints { get; } = new(StringComparer.Ordinal);

    internal string AccountErasureSubjectFenceKey(string subjectId)
        // Match the Community subject index's case-insensitive identity semantics.
        => AccountErasureBindingKey("community-subject-fence", subjectId.Trim().ToUpperInvariant());

    internal string AccountErasureBindingKey(params string[] parts)
    {
        byte[] key = AccountErasureJournalStore.ResolveHmacKey(_accountErasureConfiguration);
        try
        {
            return AccountErasureService.Hash(key, parts);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal void EnsureSubjectNotErasingLocked(string subjectId)
    {
        if (AccountErasureCheckpoints.Count == 0) return;
        // Key replacement must not turn a persisted fence into a false miss.
        string fenceKey = AccountErasureBindingKey("community-fence-key");
        if (AccountErasureCheckpoints.Values.Any(checkpoint => checkpoint.FenceKeySha256 != fenceKey))
            throw new InvalidOperationException("Account erasure fence key changed; reconciliation is required.");
        string key = AccountErasureSubjectFenceKey(subjectId);
        if (AccountErasureCheckpoints.Values.Any(checkpoint => checkpoint.SubjectFenceKeys.Contains(key)))
            throw new HubRequestAuthException(StatusCodes.Status409Conflict, "Account erasure is pending reconciliation.");
    }
    internal Action? LedgerPersistenceFaultInjector { get; set; }
    internal Action? AftermathPersistenceFaultInjector { get; set; }
    public Dictionary<string, PlaySessionBinding> PlaySessionsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PlaySessionParticipant> PlayParticipantsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PlaySessionInvite> PlayInvitesById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PlaySessionExchange> PlayExchangesById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PlaySessionGrant> PlayGrantsById { get; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset PlayAuthorizationTimeHighWaterUtc { get; internal set; } = DateTimeOffset.UnixEpoch;
    public Dictionary<string, WorkspaceRestoreProjection> RestoreByUserId { get; } = new(StringComparer.OrdinalIgnoreCase);
    public BlackLedgerFactionOnboardingState? BlackLedgerFactionOnboardingState { get; set; }
    internal HubArtifactStoreBackupPackage? CampaignArtifactRegistry { get; set; }

    internal void EnsureAccountErasureSupported()
    {
        EnsurePrimaryUsable();
        if (IsPrimary) throw new InvalidOperationException("Primary account erasure requires historical-record cleanup before admission.");
    }

    internal T ExecuteAccountErasureTransactionLocked<T>(Func<T> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        EnsureAccountErasureSupported();
        if (!System.Threading.Monitor.IsEntered(Gate))
        {
            throw new InvalidOperationException("Account erasure transactions require the community-store lock.");
        }

        EnsureNoAccountErasureRecovery();
        // Keep a deep copy of the validated baseline. The recovery marker contains
        // no account data; an interrupted transaction must not use optional startup
        // semantics to silently discard this baseline or other pending fences.
        PersistLocked();
        byte[] before = JsonSerializer.SerializeToUtf8Bytes(CaptureSnapshotLocked(), _jsonOptions);
        try
        {
            FileStream? marker = null;
            T result;
            try
            {
                result = mutation();
                marker = BeginAccountErasureWrite(before);
                AccountErasurePersistenceFaultInjector?.Invoke();
                PersistLocked();
            }
            catch (Exception failure)
            {
                try
                {
                    ApplySnapshotLocked(JsonSerializer.Deserialize<CommunityStoreSnapshot>(before, _jsonOptions)
                        ?? throw new InvalidDataException("Community erasure rollback snapshot is unavailable."));
                    if (marker is not null)
                    {
                        RestoreAccountErasureBaseline(before);
                    }
                    else
                    {
                        // No published marker means there is no authority to repair
                        // the file. Reuse requires an intact baseline and no orphan.
                        EnsurePrimaryUsable();
                        EnsureNoAccountErasureRecovery();
                        if (!StringComparer.Ordinal.Equals(System.Text.Encoding.UTF8.GetString(before), ReadAccountErasureRollbackSource()))
                            throw new InvalidDataException("Community snapshot changed before erasure marker publication.");
                    }
                    ReconcileAccountErasurePendingEvidence();
                    if (marker is not null) File.Delete(AccountErasureRecoveryPath);
                }
                catch (Exception rollbackFailure)
                {
                    _localRollbackFailed = true;
                    throw new AggregateException("Community erasure failed and its durable rollback requires recovery.",
                        failure, rollbackFailure);
                }
                finally { marker?.Dispose(); }
                throw;
            }

            // The snapshot replacement committed. A marker cleanup failure must
            // fail closed, never compensate by resurrecting the erased account.
            try { File.Delete(AccountErasureRecoveryPath); }
            catch { _localRollbackFailed = true; throw; }
            finally { marker.Dispose(); }
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(before); }
    }

    private string AccountErasureRecoveryPath => $"{_storagePath}.account-erasure-recovery";
    private string AccountErasurePendingPath => $"{_storagePath}.account-erasure-pending";

    private bool HasAccountErasurePendingEvidence()
    {
        try { File.GetAttributes(AccountErasurePendingPath); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    // Independent of the optional snapshot: one fixed byte, with no account or
    // operation identifiers. Publish before any snapshot containing fences.
    private void EnsureAccountErasurePendingEvidence()
    {
        if (HasAccountErasurePendingEvidence()) return;
        string path = $"{AccountErasurePendingPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(1);
                stream.Flush(flushToDisk: true);
            }
            File.Move(path, AccountErasurePendingPath);
        }
        finally { File.Delete(path); }
    }

    // Call only after a validated durable snapshot has been written or read.
    private void ReconcileAccountErasurePendingEvidence()
    {
        if (AccountErasureCheckpoints.Count > 0) EnsureAccountErasurePendingEvidence();
        else if (HasAccountErasurePendingEvidence()) File.Delete(AccountErasurePendingPath);
    }

    private void EnsureOptionalAccountErasureStartup()
    {
        if (HasAccountErasurePendingEvidence())
            throw new InvalidOperationException("Community pending account-erasure fences require a valid durable snapshot.");
    }

    // The local snapshot replacement is atomic. Bind both sides of that replacement
    // without retaining a second copy of the account. Hold the marker open until
    // the transaction has ended so a concurrent startup cannot claim a live write.
    private FileStream BeginAccountErasureWrite(byte[] before)
    {
        string path = $"{AccountErasureRecoveryPath}.{Guid.NewGuid():N}.tmp";
        byte[] after = JsonSerializer.SerializeToUtf8Bytes(CaptureSnapshotLocked(), _jsonOptions);
        FileStream? marker = null;
        try
        {
            marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
            marker.WriteByte(2);
            marker.Write(SHA256.HashData(before));
            marker.Write(SHA256.HashData(after));
            marker.Flush(flushToDisk: true);
            AccountErasureMarkerPublicationFaultInjector?.Invoke();
            File.Move(path, AccountErasureRecoveryPath);
            return marker;
        }
        catch (Exception failure)
        {
            try
            {
                marker?.Dispose();
                if (marker is not null) File.Delete(path);
            }
            catch (Exception cleanupFailure)
            {
                _localRollbackFailed = true;
                throw new AggregateException("Community erasure marker cleanup requires recovery.", failure, cleanupFailure);
            }
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(after); }
    }

    private bool TryRecoverAccountErasureSnapshot()
    {
        const string failure = "Community account-erasure recovery is required before loading local state.";
        try { File.GetAttributes(AccountErasureRecoveryPath); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }

        try
        {
            using (var marker = new FileStream(AccountErasureRecoveryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                const int size = SHA256.HashSizeInBytes;
                if (marker.Length != 1 + 2 * size || marker.ReadByte() != 2)
                    throw new InvalidOperationException(failure);
                Span<byte> expected = stackalloc byte[2 * size];
                marker.ReadExactly(expected);
                byte[] bytes = File.ReadAllBytes(_storagePath);
                try
                {
                    ReadOnlySpan<byte> payload = bytes;
                    var preamble = System.Text.Encoding.UTF8.Preamble;
                    if (payload.StartsWith(preamble)) payload = payload[preamble.Length..];
                    byte[] digest = SHA256.HashData(payload);
                    if (!expected[..size].SequenceEqual(digest) && !expected[size..].SequenceEqual(digest))
                        throw new InvalidOperationException(failure);
                    var snapshot = JsonSerializer.Deserialize<CommunityStoreSnapshot>(payload, _jsonOptions)
                        ?? throw new InvalidOperationException(failure);
                    ApplySnapshotLocked(snapshot);
                    ReconcileAccountErasurePendingEvidence();
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            File.Delete(AccountErasureRecoveryPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException(failure, ex);
        }
    }

    private void EnsureNoAccountErasureRecovery()
    {
        try { File.GetAttributes(AccountErasureRecoveryPath); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        // File.Exists would hide unreadable markers and directory obstructions.
        throw new InvalidOperationException("Community account-erasure recovery is required before loading or writing local state.");
    }

    private string? ReadAccountErasureRollbackSource()
    {
        try { return File.ReadAllText(_storagePath, System.Text.Encoding.UTF8); }
        catch (FileNotFoundException) { return null; }
    }

    private void RestoreAccountErasureBaseline(byte[] before)
    {
        string baseline = System.Text.Encoding.UTF8.GetString(before);
        string? current = ReadAccountErasureRollbackSource();
        if (StringComparer.Ordinal.Equals(current, baseline)) return;
        if (current is not null)
        {
            bool corrupt = false;
            try { using var document = JsonDocument.Parse(current); }
            catch (JsonException) { corrupt = true; }
            if (!corrupt)
                throw new InvalidDataException("Community snapshot changed during erasure; rollback cannot overwrite it.");
        }

        // Restore only a missing or syntactically corrupt precommit snapshot.
        // Do not retain a plaintext backup or clobber a normal writer's temp file.
        string tempPath = $"{_storagePath}.erasure-rollback-{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetPreamble());
                stream.Write(before);
                stream.Flush(flushToDisk: true);
            }
            if (!StringComparer.Ordinal.Equals(current, ReadAccountErasureRollbackSource()))
                throw new InvalidDataException("Community snapshot changed during erasure rollback.");
            File.Move(tempPath, _storagePath, overwrite: current is not null);
        }
        catch (Exception failure)
        {
            try { File.Delete(tempPath); }
            catch (Exception cleanupFailure) { throw new AggregateException(failure, cleanupFailure); }
            throw;
        }
    }

    internal T ExecuteCampaignCollaborationTransactionLocked<T>(Func<T> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        if (!System.Threading.Monitor.IsEntered(Gate))
        {
            throw new InvalidOperationException("Campaign collaboration transactions require the community-store lock.");
        }

        if (IsPrimary)
            return ExecutePrimaryTransaction(() =>
            {
                T result = mutation();
                CampaignCollaborationPersistenceFaultInjector?.Invoke();
                return result;
            });

        CampaignCollaborationTransactionSnapshot before = CaptureCampaignCollaborationTransactionLocked();
        try
        {
            T result = mutation();
            CampaignCollaborationPersistenceFaultInjector?.Invoke();
            PersistLocked();
            return result;
        }
        catch
        {
            RestoreCampaignCollaborationTransactionLocked(before);
            throw;
        }
    }

    private CampaignCollaborationTransactionSnapshot CaptureCampaignCollaborationTransactionLocked()
        => new(
            UsersById.Values.ToArray(),
            GroupsById.Values.ToArray(),
            DossiersById.Values.ToArray(),
            CrewsById.Values.ToArray(),
            CampaignSpinesById.Values.ToArray(),
            RunsById.Values.ToArray(),
            CampaignCollaborationInvitesById.Values.ToArray(),
            CampaignInviteIdByCodeLookupSha256.ToArray(),
            CampaignCharacterBindings.ToArray(),
            CampaignSharedSheetAudit.ToArray(),
            CampaignRunsitesByRunId.ToArray(),
            CampaignCreationsByIdempotencyKey.ToArray(),
            CampaignInviteCreationsByIdempotencyKey.ToArray(),
            CampaignRunsiteDraftCommandsByIdempotencyKey.ToArray(),
            CampaignRunsitePublishCommandsByIdempotencyKey.ToArray(),
            CampaignRedemptionsByIdempotencyKey.ToArray(),
            CampaignSheetEditsByIdempotencyKey.ToArray(),
            CampaignGmAuthorityAudit.ToArray(),
            CampaignGmAuthorityCommandsByIdempotencyKey.ToArray(),
            CampaignTeardownsByIdempotencyKey.ToArray(),
            RestoreByUserId.ToArray(),
            UserExperienceByUserId.ToArray());

    private void RestoreCampaignCollaborationTransactionLocked(CampaignCollaborationTransactionSnapshot snapshot)
    {
        ReplaceDictionary(UsersById, snapshot.Users, static item => item.UserId);
        UserIdBySubjectId.Clear();
        foreach (HubUserDto user in snapshot.Users)
        {
            foreach (string subject in new[] { user.SubjectId }.Concat(user.LinkedPrincipals ?? Array.Empty<string>()))
            {
                string? normalized = AccountService.NormalizeOptional(subject);
                if (normalized is not null)
                {
                    UserIdBySubjectId[normalized] = user.UserId;
                }
            }
        }

        ReplaceDictionary(GroupsById, snapshot.Groups, static item => item.GroupId);
        ReplaceDictionary(DossiersById, snapshot.Dossiers, static item => item.DossierId);
        ReplaceDictionary(CrewsById, snapshot.Crews, static item => item.CrewId);
        ReplaceDictionary(CampaignSpinesById, snapshot.Campaigns, static item => item.CampaignId);
        ReplaceDictionary(RunsById, snapshot.Runs, static item => item.RunId);
        ReplaceDictionary(CampaignCollaborationInvitesById, snapshot.Invites, static item => item.InviteId);
        ReplaceDictionary(CampaignInviteIdByCodeLookupSha256, snapshot.InviteCodeIndex);
        ReplaceList(CampaignCharacterBindings, snapshot.CharacterBindings);
        ReplaceList(CampaignSharedSheetAudit, snapshot.SheetAudit);
        ReplaceDictionary(CampaignRunsitesByRunId, snapshot.Runsites);
        ReplaceDictionary(CampaignCreationsByIdempotencyKey, snapshot.CampaignCreations);
        ReplaceDictionary(CampaignInviteCreationsByIdempotencyKey, snapshot.InviteCreations);
        ReplaceDictionary(CampaignRunsiteDraftCommandsByIdempotencyKey, snapshot.RunsiteDraftCommands);
        ReplaceDictionary(CampaignRunsitePublishCommandsByIdempotencyKey, snapshot.RunsitePublishCommands);
        ReplaceDictionary(CampaignRedemptionsByIdempotencyKey, snapshot.Redemptions);
        ReplaceDictionary(CampaignSheetEditsByIdempotencyKey, snapshot.SheetEdits);
        ReplaceList(CampaignGmAuthorityAudit, snapshot.GmAuthorityAudit);
        ReplaceDictionary(CampaignGmAuthorityCommandsByIdempotencyKey, snapshot.GmAuthorityCommands);
        ReplaceDictionary(CampaignTeardownsByIdempotencyKey, snapshot.Teardowns);
        ReplaceDictionary(RestoreByUserId, snapshot.RestoreProjections);
        ReplaceDictionary(UserExperienceByUserId, snapshot.UserExperience);
    }

    private static void ReplaceDictionary<TKey, TValue>(
        Dictionary<TKey, TValue> target,
        IEnumerable<TValue> values,
        Func<TValue, TKey> keySelector)
        where TKey : notnull
    {
        target.Clear();
        foreach (TValue value in values)
        {
            target[keySelector(value)] = value;
        }
    }

    private static void ReplaceDictionary<TKey, TValue>(
        Dictionary<TKey, TValue> target,
        IEnumerable<KeyValuePair<TKey, TValue>> values)
        where TKey : notnull
    {
        target.Clear();
        foreach ((TKey key, TValue value) in values)
        {
            target[key] = value;
        }
    }

    private static void ReplaceList<T>(List<T> target, IEnumerable<T> values)
    {
        target.Clear();
        target.AddRange(values);
    }

    public void PersistLocked()
    {
        EnsurePrimaryUsable();
        if (IsPrimary && (!Monitor.IsEntered(_gate) || _scopeDepth == 0))
            throw new InvalidOperationException("Primary community writes require a current store scope.");
        if (_deferPrimaryCommit) return;
        try { PersistValidatedLocked(); }
        catch
        {
            if (IsPrimary) _primaryFailed = true;
            throw;
        }
    }

    private void PersistValidatedLocked()
    {
        if (!System.Threading.Monitor.IsEntered(Gate))
        {
            lock (Gate)
            {
                PersistLocked();
            }

            return;
        }

        PlaySessionAuthorizationValidator.ValidateSnapshot(
            PlaySessionsById.Values,
            PlayParticipantsById.Values,
            PlayInvitesById.Values,
            PlayExchangesById.Values,
            PlayGrantsById.Values);
        PlaySessionAuthorizationValidator.ValidateTimeHighWater(PlayAuthorizationTimeHighWaterUtc);

        var snapshot = CaptureSnapshotLocked();
        ValidateRunnerGrantReviews(snapshot.RunnerGrantReviews);

        CampaignCollaborationStateValidator.ValidateSnapshot(
            snapshot.CampaignCollaborationInvites ?? Array.Empty<CampaignCollaborationInviteState>(),
            snapshot.CampaignCharacterBindings ?? Array.Empty<CampaignCharacterBindingState>(),
            snapshot.CampaignSharedSheetAudit ?? Array.Empty<CampaignSharedSheetAuditState>(),
            snapshot.CampaignRunsites ?? Array.Empty<CampaignRunsiteState>(),
            snapshot.CampaignCreations ?? Array.Empty<CampaignCreationIdempotencyState>(),
            snapshot.CampaignInviteCreations ?? Array.Empty<CampaignInviteCreationIdempotencyState>(),
            snapshot.CampaignRunsiteDraftCommands ?? Array.Empty<CampaignRunsiteDraftIdempotencyState>(),
            snapshot.CampaignRunsitePublishCommands ?? Array.Empty<CampaignRunsitePublishIdempotencyState>(),
            snapshot.CampaignRedemptions ?? Array.Empty<CampaignRedemptionIdempotencyState>(),
            snapshot.CampaignSheetEdits ?? Array.Empty<CampaignSheetEditIdempotencyState>(),
            snapshot.CampaignGmAuthorityAudit ?? Array.Empty<CampaignGmAuthorityAuditState>(),
            snapshot.CampaignGmAuthorityCommands ?? Array.Empty<CampaignGmAuthorityIdempotencyState>(),
            snapshot.CampaignTeardowns ?? Array.Empty<CampaignTeardownIdempotencyState>(),
            snapshot.Dossiers ?? Array.Empty<RunnerDossierProjection>(),
            snapshot.CampaignSpines ?? Array.Empty<CampaignProjection>());

        if (_primary is not null)
        {
            ValidatePrimarySnapshot(snapshot);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new PrimaryEnvelope(PrimarySchemaFor(snapshot), snapshot), _jsonOptions);
            TeableRevisionStore.Head? written = null;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                if (bytes.Length > MaximumPrimaryBytes) throw new InvalidDataException("Community primary state is oversized.");
                written = _primary.CompareExchangeAsync(PrimaryStream, _primaryHead, Guid.NewGuid(), bytes,
                    deadline.Token).GetAwaiter().GetResult();
                _primaryHead = written with { Bytes = [] };
            }
            catch { _primaryFailed = true; throw; }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                if (written is not null) CryptographicOperations.ZeroMemory(written.Bytes);
            }
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_storagePath)!);
        if (AccountErasureCheckpoints.Count > 0) EnsureAccountErasurePendingEvidence();
        var tempPath = $"{_storagePath}.tmp";
        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(System.Text.Encoding.UTF8.GetPreamble());
            JsonSerializer.Serialize(stream, snapshot, _jsonOptions);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tempPath, _storagePath, true);
        ReconcileAccountErasurePendingEvidence();
    }

    // Multi-part Campaign operations share one primary revision.
    // A nested PersistLocked stages changes; only successful callback completion
    // may commit them. Never attempt a compensating remote overwrite on failure.
    internal T ExecutePrimaryTransaction<T>(Func<T> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        using var scope = Enter();
        if (!IsPrimary || _deferPrimaryCommit)
            throw new InvalidOperationException("Primary transactions require one non-nested primary operation.");
        byte[] before = JsonSerializer.SerializeToUtf8Bytes(CaptureSnapshotLocked(), _jsonOptions);
        try
        {
            _deferPrimaryCommit = true;
            T result = mutation();
            _deferPrimaryCommit = false;
            PersistLocked();
            return result;
        }
        catch
        {
            _deferPrimaryCommit = false;
            // Failed/uncertain transport already poisoned this instance. Restore
            // memory only; a new instance must reconcile the authoritative head.
            ApplySnapshotLocked(JsonSerializer.Deserialize<CommunityStoreSnapshot>(before, _jsonOptions)
                ?? throw new InvalidDataException("Community transaction snapshot is unavailable."));
            throw;
        }
        finally
        {
            _deferPrimaryCommit = false;
            CryptographicOperations.ZeroMemory(before);
        }
    }

    private CommunityStoreSnapshot CaptureSnapshotLocked()
        => new(
            Users: UsersById.Values.OrderBy(static user => user.UserId, StringComparer.OrdinalIgnoreCase).ToArray(),
            Groups: GroupsById.Values.OrderBy(static group => group.GroupId, StringComparer.OrdinalIgnoreCase).ToArray(),
            JoinCodes: JoinCodesByValue.Values.OrderBy(static code => code.Code, StringComparer.OrdinalIgnoreCase).ToArray(),
            Campaigns: CampaignsById.Values.OrderBy(static campaign => campaign.CampaignId, StringComparer.OrdinalIgnoreCase).ToArray(),
            BoostCodes: BoostCodesByValue.Values.OrderBy(static code => code.Code, StringComparer.OrdinalIgnoreCase).ToArray(),
            SponsorSessions: SponsorSessionsById.Values
                .OrderBy(static session => session.SponsorSessionId, StringComparer.OrdinalIgnoreCase)
                .Select(SponsorSessionStateSnapshot.FromState)
                .ToArray(),
            LinkedIdentities: LinkedIdentities.ToArray(),
            ChannelLinks: ChannelLinks.ToArray(),
            Receipts: Receipts.ToArray(),
            LedgerEntries: LedgerEntries.ToArray(),
            RewardEntries: RewardEntries.ToArray(),
            EntitlementEntries: EntitlementEntries.ToArray(),
            Badges: Badges.ToArray(),
            UserExperience: UserExperienceByUserId.Values
                .OrderBy(static item => item.UserId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            ParticipationNotificationReceipts: ParticipationNotificationReceipts
                .OrderByDescending(static item => item.OccurredAtUtc)
                .ToArray(),
            BlackLedgerNewsDeliveryReceipts: BlackLedgerNewsDeliveryReceipts
                .OrderByDescending(static item => item.CreatedAtUtc)
                .ToArray(),
            BlackLedgerInboxEntries: BlackLedgerInboxEntries
                .OrderByDescending(static item => item.CreatedAtUtc)
                .ToArray(),
            BlackLedgerAdvisoryVoteReceipts: BlackLedgerAdvisoryVoteReceipts
                .OrderByDescending(static item => item.VotedAtUtc)
                .ToArray(),
            BlackLedgerAdvisoryMailReceipts: BlackLedgerAdvisoryMailReceipts
                .OrderByDescending(static item => item.CreatedAtUtc)
                .ToArray(),
            BlackLedgerDispatches: BlackLedgerDispatches
                .OrderByDescending(static item => item.CreatedAtUtc, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            BlackLedgerDispatchDrafts: BlackLedgerDispatchDrafts
                .OrderByDescending(static item => item.GeneratedAtUtc, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            BlackLedgerDispatchGateReceipts: BlackLedgerDispatchGateReceipts
                .OrderByDescending(static item => item.CheckedAtUtc, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            BlackLedgerDispatchApprovalReceipts: BlackLedgerDispatchApprovalReceipts
                .OrderByDescending(static item => item.ApprovedAtUtc, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            BlackLedgerDispatchPublicationReceipts: BlackLedgerDispatchPublicationReceipts
                .OrderByDescending(static item => item.PublishedAtUtc, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            HeyyScamChatConversations: HeyyScamChatConversations
                .OrderByDescending(static item => item.UpdatedAtUtc)
                .ToArray(),
            HeyyScamChatDigestReceipts: HeyyScamChatDigestReceipts
                .OrderByDescending(static item => item.CreatedAtUtc)
                .ToArray(),
            HeyyScamChatApprovalReceipts: HeyyScamChatApprovalReceipts
                .OrderByDescending(static item => item.CreatedAtUtc)
                .ToArray(),
            HeyyScamChatOperatorSummaryReceipts: HeyyScamChatOperatorSummaryReceipts
                .OrderByDescending(static item => item.CreatedAtUtc)
                .ToArray(),
            ExecutiveAssistantChannelConversations: ExecutiveAssistantChannelConversations
                .OrderByDescending(static item => item.UpdatedAtUtc)
                .ToArray(),
            ExecutiveAssistantChannelMessages: ExecutiveAssistantChannelMessages
                .OrderByDescending(static item => item.CreatedAtUtc)
                .ToArray(),
            ImportantWorkItems: ImportantWorkItems
                .OrderByDescending(static item => item.UpdatedAtUtc)
                .ToArray(),
            Dossiers: DossiersById.Values.OrderBy(static item => item.DossierId, StringComparer.OrdinalIgnoreCase).ToArray(),
            Crews: CrewsById.Values.OrderBy(static item => item.CrewId, StringComparer.OrdinalIgnoreCase).ToArray(),
            CampaignSpines: CampaignSpinesById.Values.OrderBy(static item => item.CampaignId, StringComparer.OrdinalIgnoreCase).ToArray(),
            Runs: RunsById.Values.OrderBy(static item => item.RunId, StringComparer.OrdinalIgnoreCase).ToArray(),
            RosterTransfers: RosterTransfers.OrderByDescending(static item => item.TransferredAtUtc).ToArray(),
            DossierMovements: DossierMovements.OrderByDescending(static item => item.MovedAtUtc).ToArray(),
            PrepLaunches: PrepLaunches.OrderByDescending(static item => item.LaunchedAtUtc).ToArray(),
            TravelPrefetchReceipts: TravelPrefetchReceipts.OrderByDescending(static item => item.StagedAtUtc).ToArray(),
            AftermathPackages: AftermathPackages.OrderByDescending(static item => item.GeneratedAtUtc).ToArray(),
            CampaignAdoptions: CampaignAdoptions.OrderByDescending(static item => item.UpdatedAtUtc).ToArray(),
            RunnerGoals: RunnerGoals.OrderByDescending(static item => item.UpdatedAtUtc).ToArray(),
            ResolutionReportApprovals: ResolutionReportApprovals.OrderByDescending(static item => item.UpdatedAtUtc).ToArray(),
            WorldTicks: WorldTicks.OrderByDescending(static item => item.UpdatedAtUtc).ToArray(),
            PlayerSafeNews: PlayerSafeNews.OrderByDescending(static item => item.UpdatedAtUtc).ToArray(),
            OpenRuns: OpenRuns.OrderByDescending(static item => item.UpdatedAtUtc).ToArray(),
            OpenRunJoinRequests: OpenRunJoinRequests.OrderByDescending(static item => item.UpdatedAtUtc).ToArray(),
            OpenRunRoster: OpenRunRoster.OrderByDescending(static item => item.UpdatedAtUtc).ToArray(),
            OpenRunSchedules: OpenRunSchedules.OrderByDescending(static item => item.ScheduledAtUtc).ToArray(),
            OpenRunMeetingHandoffs: OpenRunMeetingHandoffs.OrderByDescending(static item => item.CreatedAtUtc).ToArray(),
            OpenRunCloseouts: OpenRunCloseouts.OrderByDescending(static item => item.ClosedAtUtc).ToArray(),
            RestoreSummaries: RestoreByUserId.Values.OrderBy(static item => item.UserId, StringComparer.OrdinalIgnoreCase).ToArray(),
            BlackLedgerFactionOnboarding: BlackLedgerFactionOnboardingState,
            CampaignArtifactRegistry: CampaignArtifactRegistry,
            PlaySessions: PlaySessionsById.Values.OrderBy(static item => item.SessionId, StringComparer.OrdinalIgnoreCase).ToArray(),
            PlayParticipants: PlayParticipantsById.Values.OrderBy(static item => item.ParticipantId, StringComparer.OrdinalIgnoreCase).ToArray(),
            PlayInvites: PlayInvitesById.Values.OrderBy(static item => item.InviteId, StringComparer.OrdinalIgnoreCase).ToArray(),
            PlayExchanges: PlayExchangesById.Values.OrderBy(static item => item.ExchangeId, StringComparer.OrdinalIgnoreCase).ToArray(),
            PlayGrants: PlayGrantsById.Values.OrderBy(static item => item.GrantId, StringComparer.OrdinalIgnoreCase).ToArray(),
            PlayAuthorizationTimeHighWaterUtc: PlayAuthorizationTimeHighWaterUtc,
            RunnerBriefs: RunnerBriefs.Count == 0 ? null : RunnerBriefs
                .GroupBy(static item => item.Value)
                .Select(static items => new RunnerBriefSnapshot(items.Key, items.Select(item => item.Key).Order(StringComparer.Ordinal).ToArray()))
                .OrderBy(static row => row.Brief.Revision, StringComparer.Ordinal).ToArray(),
            RunnerGrantReviews: RunnerGrantReviews.Count == 0 ? null : RunnerGrantReviews.Values
                .OrderBy(static binding => binding.RunnerTicketId, StringComparer.Ordinal).ToArray(),
            RunnerTickets: RunnerTicketsById.Values
                .OrderBy(static ticket => ticket.RunnerTicketId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            ChronicleProjects: ChronicleProjectsById.Values
                .OrderBy(static project => project.ChronicleProjectId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            CampaignCollaborationInvites: CampaignCollaborationInvitesById.Values
                .OrderBy(static item => item.InviteId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            CampaignCharacterBindings: CampaignCharacterBindings
                .OrderBy(static item => item.CampaignId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static item => item.DossierId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static item => item.BindingRevision)
                .ToArray(),
            CampaignSharedSheetAudit: CampaignSharedSheetAudit
                .OrderBy(static item => item.EditedAtUtc)
                .ThenBy(static item => item.ReceiptId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            CampaignRunsites: CampaignRunsitesByRunId.Values
                .OrderBy(static item => item.CampaignId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static item => item.RunId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            CampaignCreations: CampaignCreationsByIdempotencyKey.Values
                .OrderBy(static item => item.Key, StringComparer.Ordinal)
                .ToArray(),
            CampaignInviteCreations: CampaignInviteCreationsByIdempotencyKey.Values
                .OrderBy(static item => item.Key, StringComparer.Ordinal)
                .ToArray(),
            CampaignRunsiteDraftCommands: CampaignRunsiteDraftCommandsByIdempotencyKey.Values
                .OrderBy(static item => item.Key, StringComparer.Ordinal)
                .ToArray(),
            CampaignRunsitePublishCommands: CampaignRunsitePublishCommandsByIdempotencyKey.Values
                .OrderBy(static item => item.Key, StringComparer.Ordinal)
                .ToArray(),
            CampaignRedemptions: CampaignRedemptionsByIdempotencyKey.Values
                .OrderBy(static item => item.Key, StringComparer.Ordinal)
                .ToArray(),
            CampaignSheetEdits: CampaignSheetEditsByIdempotencyKey.Values
                .OrderBy(static item => item.Key, StringComparer.Ordinal)
                .ToArray(),
            CampaignGmAuthorityAudit: CampaignGmAuthorityAudit
                .OrderBy(static item => item.ChangedAtUtc)
                .ThenBy(static item => item.ReceiptId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            CampaignGmAuthorityCommands: CampaignGmAuthorityCommandsByIdempotencyKey.Values
                .OrderBy(static item => item.Key, StringComparer.Ordinal)
                .ToArray(),
            CampaignTeardowns: CampaignTeardownsByIdempotencyKey.Values
                .OrderBy(static item => item.Key, StringComparer.Ordinal)
                .ToArray(),
            // The account lifetime is private store state. Never require clients
            // to round-trip it in a profile or expose it on the public DTO.
            AccountIncarnations: UsersById.Values.Where(static user => user.AccountIncarnationId is not null)
                .OrderBy(static user => user.UserId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static user => user.UserId, static user => user.AccountIncarnationId!, StringComparer.OrdinalIgnoreCase),
            CampaignInviteAttempts: CampaignInviteAttemptsByUserId.ToDictionary(
                static item => item.Key, static item => item.Value, StringComparer.OrdinalIgnoreCase),
            AccountErasureCheckpoints: AccountErasureCheckpoints.Count == 0 ? null
                : AccountErasureCheckpoints.Values.OrderBy(static item => item.OperationId, StringComparer.Ordinal).ToArray());

    private void Load()
    {
        lock (Gate)
        {
            if (TryRecoverAccountErasureSnapshot()) return;
            if (!File.Exists(_storagePath))
            {
                EnsureOptionalAccountErasureStartup();
                _logger.LogInformation("CommunityStore starting with an empty durable state at {StoragePath}.", _storagePath);
                return;
            }

            try
            {
                var snapshotJson = File.ReadAllText(_storagePath, System.Text.Encoding.UTF8);
                var snapshot = JsonSerializer.Deserialize<CommunityStoreSnapshot>(snapshotJson, _jsonOptions)
                    ?? throw new InvalidOperationException($"Unable to deserialize community store snapshot: {_storagePath}");
                ApplySnapshotLocked(snapshot);
                ReconcileAccountErasurePendingEvidence();
                _logger.LogInformation(
                    "CommunityStore loaded {UserCount} users, {GroupCount} groups, and {SessionCount} sponsor sessions from {StoragePath}.",
                    UsersById.Count,
                    GroupsById.Count,
                    SponsorSessionsById.Count,
                    _storagePath);
            }
            catch (JsonException ex)
            {
                EnsureOptionalAccountErasureStartup();
                ApplySnapshotLocked(new CommunityStoreSnapshot(
                    Users: [],
                    Groups: [],
                    JoinCodes: [],
                    Campaigns: [],
                    BoostCodes: [],
                    SponsorSessions: [],
                    LinkedIdentities: [],
                    ChannelLinks: [],
                    Receipts: [],
                    LedgerEntries: [],
                    RewardEntries: [],
                    EntitlementEntries: [],
                    Badges: []));
                QuarantineCorruptStoreFile();
                _logger.LogWarning(ex, "CommunityStore quarantined corrupt durable state at {StoragePath} and restarted empty.", _storagePath);
            }
        }
    }

    private void QuarantineCorruptStoreFile()
    {
        string quarantinePath = $"{_storagePath}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        try
        {
            File.Move(_storagePath, quarantinePath);
        }
        catch
        {
            // Starting empty is safer than crashing when a local community store file is unreadable.
        }
    }

    private void ApplySnapshotLocked(CommunityStoreSnapshot snapshot)
    {
        AccountErasureCheckpoints.Clear();
        foreach (CommunityAccountErasureCheckpoint checkpoint in snapshot.AccountErasureCheckpoints ?? [])
        {
            checkpoint.Validate();
            AccountErasureCheckpoints.Add(checkpoint.OperationId, checkpoint);
        }
        ValidateRunnerGrantReviews(snapshot.RunnerGrantReviews);
        CampaignInviteAttemptsByUserId.Clear();
        foreach (var item in snapshot.CampaignInviteAttempts ?? new Dictionary<string, CampaignInviteAttemptWindow>())
            CampaignInviteAttemptsByUserId.Add(item.Key, item.Value);
        PlaySessionAuthorizationValidator.ValidateSnapshot(
            snapshot.PlaySessions ?? Array.Empty<PlaySessionBinding>(),
            snapshot.PlayParticipants ?? Array.Empty<PlaySessionParticipant>(),
            snapshot.PlayInvites ?? Array.Empty<PlaySessionInvite>(),
            snapshot.PlayExchanges ?? Array.Empty<PlaySessionExchange>(),
            snapshot.PlayGrants ?? Array.Empty<PlaySessionGrant>());
        PlaySessionAuthorizationValidator.ValidateTimeHighWater(snapshot.PlayAuthorizationTimeHighWaterUtc);
        CampaignCollaborationStateValidator.ValidateSnapshot(
            snapshot.CampaignCollaborationInvites ?? Array.Empty<CampaignCollaborationInviteState>(),
            snapshot.CampaignCharacterBindings ?? Array.Empty<CampaignCharacterBindingState>(),
            snapshot.CampaignSharedSheetAudit ?? Array.Empty<CampaignSharedSheetAuditState>(),
            snapshot.CampaignRunsites ?? Array.Empty<CampaignRunsiteState>(),
            snapshot.CampaignCreations ?? Array.Empty<CampaignCreationIdempotencyState>(),
            snapshot.CampaignInviteCreations ?? Array.Empty<CampaignInviteCreationIdempotencyState>(),
            snapshot.CampaignRunsiteDraftCommands ?? Array.Empty<CampaignRunsiteDraftIdempotencyState>(),
            snapshot.CampaignRunsitePublishCommands ?? Array.Empty<CampaignRunsitePublishIdempotencyState>(),
            snapshot.CampaignRedemptions ?? Array.Empty<CampaignRedemptionIdempotencyState>(),
            snapshot.CampaignSheetEdits ?? Array.Empty<CampaignSheetEditIdempotencyState>(),
            snapshot.CampaignGmAuthorityAudit ?? Array.Empty<CampaignGmAuthorityAuditState>(),
            snapshot.CampaignGmAuthorityCommands ?? Array.Empty<CampaignGmAuthorityIdempotencyState>(),
            snapshot.CampaignTeardowns ?? Array.Empty<CampaignTeardownIdempotencyState>(),
            snapshot.Dossiers ?? Array.Empty<RunnerDossierProjection>(),
            snapshot.CampaignSpines ?? Array.Empty<CampaignProjection>());

        UsersById.Clear();
        UserIdBySubjectId.Clear();
        GroupsById.Clear();
        JoinCodesByValue.Clear();
        RunnerTicketsById.Clear();
        RunnerGrantReviews.Clear();
        foreach (var binding in snapshot.RunnerGrantReviews ?? [])
            RunnerGrantReviews.Add(binding.RunnerTicketId, binding);
        RunnerBriefs.Clear();
        foreach (var binding in snapshot.RunnerBriefs ?? [])
        {
            foreach (string slot in binding.Slots) RunnerBriefs.Add(slot, binding.Brief);
        }
        ChronicleProjectsById.Clear();
        CampaignsById.Clear();
        BoostCodesByValue.Clear();
        SponsorSessionsById.Clear();
        LinkedIdentities.Clear();
        ChannelLinks.Clear();
        Receipts.Clear();
        LedgerEntries.Clear();
        RewardEntries.Clear();
        EntitlementEntries.Clear();
        Badges.Clear();
        UserExperienceByUserId.Clear();
        ParticipationNotificationReceipts.Clear();
        BlackLedgerNewsDeliveryReceipts.Clear();
        BlackLedgerInboxEntries.Clear();
        BlackLedgerAdvisoryVoteReceipts.Clear();
        BlackLedgerAdvisoryMailReceipts.Clear();
        BlackLedgerDispatches.Clear();
        BlackLedgerDispatchDrafts.Clear();
        BlackLedgerDispatchGateReceipts.Clear();
        BlackLedgerDispatchApprovalReceipts.Clear();
        BlackLedgerDispatchPublicationReceipts.Clear();
        HeyyScamChatConversations.Clear();
        HeyyScamChatDigestReceipts.Clear();
        HeyyScamChatApprovalReceipts.Clear();
        HeyyScamChatOperatorSummaryReceipts.Clear();
        ExecutiveAssistantChannelConversations.Clear();
        ExecutiveAssistantChannelMessages.Clear();
        ImportantWorkItems.Clear();
        DossiersById.Clear();
        CrewsById.Clear();
        CampaignSpinesById.Clear();
        RunsById.Clear();
        RosterTransfers.Clear();
        DossierMovements.Clear();
        PrepLaunches.Clear();
        TravelPrefetchReceipts.Clear();
        AftermathPackages.Clear();
        CampaignAdoptions.Clear();
        RunnerGoals.Clear();
        ResolutionReportApprovals.Clear();
        WorldTicks.Clear();
        PlayerSafeNews.Clear();
        OpenRuns.Clear();
        OpenRunJoinRequests.Clear();
        OpenRunRoster.Clear();
        OpenRunSchedules.Clear();
        OpenRunMeetingHandoffs.Clear();
        OpenRunCloseouts.Clear();
        CampaignCollaborationInvitesById.Clear();
        CampaignInviteIdByCodeLookupSha256.Clear();
        CampaignCharacterBindings.Clear();
        CampaignSharedSheetAudit.Clear();
        CampaignRunsitesByRunId.Clear();
        CampaignCreationsByIdempotencyKey.Clear();
        CampaignInviteCreationsByIdempotencyKey.Clear();
        CampaignRunsiteDraftCommandsByIdempotencyKey.Clear();
        CampaignRunsitePublishCommandsByIdempotencyKey.Clear();
        CampaignRedemptionsByIdempotencyKey.Clear();
        CampaignSheetEditsByIdempotencyKey.Clear();
        CampaignGmAuthorityAudit.Clear();
        CampaignGmAuthorityCommandsByIdempotencyKey.Clear();
        CampaignTeardownsByIdempotencyKey.Clear();
        PlaySessionsById.Clear();
        PlayParticipantsById.Clear();
        PlayInvitesById.Clear();
        PlayExchangesById.Clear();
        PlayGrantsById.Clear();
        PlayAuthorizationTimeHighWaterUtc = snapshot.PlayAuthorizationTimeHighWaterUtc ?? DateTimeOffset.UnixEpoch;
        RestoreByUserId.Clear();
        BlackLedgerFactionOnboardingState = null;

        foreach (var user in snapshot.Users ?? Array.Empty<HubUserDto>())
        {
            UsersById[user.UserId] = snapshot.AccountIncarnations?.TryGetValue(user.UserId, out var incarnation) == true
                ? user with { AccountIncarnationId = incarnation }
                : user;
            foreach (var subject in new[] { user.SubjectId }.Concat(user.LinkedPrincipals ?? Array.Empty<string>()))
            {
                var normalized = AccountService.NormalizeOptional(subject);
                if (normalized is not null)
                {
                    UserIdBySubjectId[normalized] = user.UserId;
                }
            }
        }

        foreach (var group in snapshot.Groups ?? Array.Empty<GroupDto>())
        {
            GroupsById[group.GroupId] = group;
        }

        foreach (var joinCode in snapshot.JoinCodes ?? Array.Empty<JoinCodeDto>())
        {
            JoinCodesByValue[joinCode.Code] = joinCode;
        }

        foreach (var runnerTicket in snapshot.RunnerTickets ?? Array.Empty<RunnerTicketDto>())
        {
            RunnerTicketsById[runnerTicket.RunnerTicketId] = runnerTicket;
        }

        foreach (var project in snapshot.ChronicleProjects ?? Array.Empty<ChronicleProjectDto>())
        {
            ChronicleProjectsById[project.ChronicleProjectId] = project;
        }

        foreach (var campaign in snapshot.Campaigns ?? Array.Empty<BoostCampaignDto>())
        {
            CampaignsById[campaign.CampaignId] = campaign;
        }

        foreach (var boostCode in snapshot.BoostCodes ?? Array.Empty<BoostCodeDto>())
        {
            BoostCodesByValue[boostCode.Code] = boostCode;
        }

        foreach (var session in snapshot.SponsorSessions ?? Array.Empty<SponsorSessionStateSnapshot>())
        {
            var state = session.ToState();
            SponsorSessionsById[state.SponsorSessionId] = state;
        }

        LinkedIdentities.AddRange(snapshot.LinkedIdentities ?? Array.Empty<LinkedIdentityDto>());
        ChannelLinks.AddRange(snapshot.ChannelLinks ?? Array.Empty<ChannelLinkDto>());
        Receipts.AddRange(snapshot.Receipts ?? Array.Empty<ContributionReceiptDto>());
        LedgerEntries.AddRange(snapshot.LedgerEntries ?? Array.Empty<LedgerEntryDto>());
        RewardEntries.AddRange(snapshot.RewardEntries ?? Array.Empty<RewardJournalEntryDto>());
        EntitlementEntries.AddRange(snapshot.EntitlementEntries ?? Array.Empty<EntitlementGrantDto>());
        Badges.AddRange(snapshot.Badges ?? Array.Empty<BadgeDto>());
        foreach (var experience in snapshot.UserExperience ?? Array.Empty<HubUserExperienceDto>())
        {
            UserExperienceByUserId[experience.UserId] = experience;
        }
        ParticipationNotificationReceipts.AddRange(snapshot.ParticipationNotificationReceipts ?? Array.Empty<ParticipationOperatorNotificationReceipt>());
        BlackLedgerNewsDeliveryReceipts.AddRange(snapshot.BlackLedgerNewsDeliveryReceipts ?? Array.Empty<BlackLedgerNewsDeliveryReceipt>());
        BlackLedgerInboxEntries.AddRange(snapshot.BlackLedgerInboxEntries ?? Array.Empty<BlackLedgerInboxEntry>());
        BlackLedgerAdvisoryVoteReceipts.AddRange(snapshot.BlackLedgerAdvisoryVoteReceipts ?? Array.Empty<BlackLedgerAdvisoryVoteReceipt>());
        BlackLedgerAdvisoryMailReceipts.AddRange(snapshot.BlackLedgerAdvisoryMailReceipts ?? Array.Empty<BlackLedgerAdvisoryMailReceipt>());
        BlackLedgerDispatches.AddRange(snapshot.BlackLedgerDispatches ?? Array.Empty<BlackLedgerDispatch>());
        BlackLedgerDispatchDrafts.AddRange(snapshot.BlackLedgerDispatchDrafts ?? Array.Empty<DispatchDraft>());
        BlackLedgerDispatchGateReceipts.AddRange(snapshot.BlackLedgerDispatchGateReceipts ?? Array.Empty<DispatchGateReceipt>());
        BlackLedgerDispatchApprovalReceipts.AddRange(snapshot.BlackLedgerDispatchApprovalReceipts ?? Array.Empty<DispatchApprovalReceipt>());
        BlackLedgerDispatchPublicationReceipts.AddRange(snapshot.BlackLedgerDispatchPublicationReceipts ?? Array.Empty<DispatchPublicationReceipt>());
        HeyyScamChatConversations.AddRange(snapshot.HeyyScamChatConversations ?? Array.Empty<HeyyScamChatConversationState>());
        HeyyScamChatDigestReceipts.AddRange(snapshot.HeyyScamChatDigestReceipts ?? Array.Empty<HeyyScamChatDigestReceipt>());
        HeyyScamChatApprovalReceipts.AddRange(snapshot.HeyyScamChatApprovalReceipts ?? Array.Empty<HeyyScamChatApprovalReceipt>());
        HeyyScamChatOperatorSummaryReceipts.AddRange(snapshot.HeyyScamChatOperatorSummaryReceipts ?? Array.Empty<HeyyScamChatOperatorSummaryReceipt>());
        ExecutiveAssistantChannelConversations.AddRange(snapshot.ExecutiveAssistantChannelConversations ?? Array.Empty<ExecutiveAssistantChannelConversationState>());
        ExecutiveAssistantChannelMessages.AddRange(snapshot.ExecutiveAssistantChannelMessages ?? Array.Empty<ExecutiveAssistantChannelMessageState>());
        ImportantWorkItems.AddRange(snapshot.ImportantWorkItems ?? Array.Empty<ImportantWorkItemProjection>());

        foreach (var dossier in snapshot.Dossiers ?? Array.Empty<RunnerDossierProjection>())
        {
            DossiersById[dossier.DossierId] = dossier;
        }

        foreach (var crew in snapshot.Crews ?? Array.Empty<CrewProjection>())
        {
            CrewsById[crew.CrewId] = crew;
        }

        foreach (var campaign in snapshot.CampaignSpines ?? Array.Empty<CampaignProjection>())
        {
            CampaignSpinesById[campaign.CampaignId] = campaign;
        }

        foreach (var run in snapshot.Runs ?? Array.Empty<RunProjection>())
        {
            RunsById[run.RunId] = run;
        }

        RosterTransfers.AddRange(snapshot.RosterTransfers ?? Array.Empty<RosterTransferProjection>());
        DossierMovements.AddRange(snapshot.DossierMovements ?? Array.Empty<DossierMovementReceiptProjection>());
        PrepLaunches.AddRange(snapshot.PrepLaunches ?? Array.Empty<GovernedPrepLaunchProjection>());
        TravelPrefetchReceipts.AddRange(snapshot.TravelPrefetchReceipts ?? Array.Empty<TravelPrefetchReceiptProjection>());
        AftermathPackages.AddRange(snapshot.AftermathPackages ?? Array.Empty<AftermathRecapPackageProjection>());
        CampaignAdoptions.AddRange(snapshot.CampaignAdoptions ?? Array.Empty<CampaignAdoptionProjection>());
        RunnerGoals.AddRange(snapshot.RunnerGoals ?? Array.Empty<RunnerGoalProjection>());
        ResolutionReportApprovals.AddRange(snapshot.ResolutionReportApprovals ?? Array.Empty<ResolutionReportApprovalProjection>());
        WorldTicks.AddRange(snapshot.WorldTicks ?? Array.Empty<WorldTickProjection>());
        PlayerSafeNews.AddRange(snapshot.PlayerSafeNews ?? Array.Empty<PlayerSafeNewsProjection>());
        OpenRuns.AddRange(snapshot.OpenRuns ?? Array.Empty<OpenRunListingProjection>());
        OpenRunJoinRequests.AddRange(snapshot.OpenRunJoinRequests ?? Array.Empty<OpenRunJoinRequestProjection>());
        OpenRunRoster.AddRange(snapshot.OpenRunRoster ?? Array.Empty<OpenRunRosterEntryProjection>());
        OpenRunSchedules.AddRange(snapshot.OpenRunSchedules ?? Array.Empty<OpenRunScheduleReceiptProjection>());
        OpenRunMeetingHandoffs.AddRange(snapshot.OpenRunMeetingHandoffs ?? Array.Empty<OpenRunMeetingHandoffProjection>());
        OpenRunCloseouts.AddRange(snapshot.OpenRunCloseouts ?? Array.Empty<OpenRunCloseoutProjection>());

        foreach (CampaignCollaborationInviteState invite in snapshot.CampaignCollaborationInvites ?? Array.Empty<CampaignCollaborationInviteState>())
        {
            CampaignCollaborationInvitesById[invite.InviteId] = invite;
            if (!CampaignInviteIdByCodeLookupSha256.TryAdd(invite.ShortCodeLookupSha256, invite.InviteId))
            {
                throw new InvalidDataException("Campaign invite snapshot contains a duplicate code lookup key.");
            }
        }

        CampaignCharacterBindings.AddRange(snapshot.CampaignCharacterBindings ?? Array.Empty<CampaignCharacterBindingState>());
        CampaignSharedSheetAudit.AddRange(snapshot.CampaignSharedSheetAudit ?? Array.Empty<CampaignSharedSheetAuditState>());
        foreach (CampaignRunsiteState runsite in snapshot.CampaignRunsites ?? Array.Empty<CampaignRunsiteState>())
        {
            CampaignRunsitesByRunId[$"{runsite.CampaignId}:{runsite.RunId}"] = runsite;
        }

        foreach (CampaignCreationIdempotencyState campaignCreation in snapshot.CampaignCreations ?? Array.Empty<CampaignCreationIdempotencyState>())
        {
            CampaignCreationsByIdempotencyKey[campaignCreation.Key] = campaignCreation;
        }

        foreach (CampaignInviteCreationIdempotencyState inviteCreation in snapshot.CampaignInviteCreations ?? Array.Empty<CampaignInviteCreationIdempotencyState>())
        {
            CampaignInviteCreationsByIdempotencyKey[inviteCreation.Key] = inviteCreation;
        }

        foreach (CampaignRunsiteDraftIdempotencyState command in snapshot.CampaignRunsiteDraftCommands ?? Array.Empty<CampaignRunsiteDraftIdempotencyState>())
        {
            CampaignRunsiteDraftCommandsByIdempotencyKey[command.Key] = command;
        }

        foreach (CampaignRunsitePublishIdempotencyState command in snapshot.CampaignRunsitePublishCommands ?? Array.Empty<CampaignRunsitePublishIdempotencyState>())
        {
            CampaignRunsitePublishCommandsByIdempotencyKey[command.Key] = command;
        }

        foreach (CampaignRedemptionIdempotencyState redemption in snapshot.CampaignRedemptions ?? Array.Empty<CampaignRedemptionIdempotencyState>())
        {
            CampaignRedemptionsByIdempotencyKey[redemption.Key] = redemption;
        }

        foreach (CampaignSheetEditIdempotencyState edit in snapshot.CampaignSheetEdits ?? Array.Empty<CampaignSheetEditIdempotencyState>())
        {
            CampaignSheetEditsByIdempotencyKey[edit.Key] = edit;
        }

        CampaignGmAuthorityAudit.AddRange(snapshot.CampaignGmAuthorityAudit ?? Array.Empty<CampaignGmAuthorityAuditState>());
        foreach (CampaignGmAuthorityIdempotencyState command in snapshot.CampaignGmAuthorityCommands ?? Array.Empty<CampaignGmAuthorityIdempotencyState>())
        {
            CampaignGmAuthorityCommandsByIdempotencyKey[command.Key] = command;
        }

        foreach (CampaignTeardownIdempotencyState command in snapshot.CampaignTeardowns ?? Array.Empty<CampaignTeardownIdempotencyState>())
        {
            CampaignTeardownsByIdempotencyKey[command.Key] = command;
        }

        foreach (var session in snapshot.PlaySessions ?? Array.Empty<PlaySessionBinding>())
        {
            PlaySessionsById[session.SessionId] = session;
        }

        foreach (var participant in snapshot.PlayParticipants ?? Array.Empty<PlaySessionParticipant>())
        {
            PlayParticipantsById[participant.ParticipantId] = participant;
        }

        foreach (var invite in snapshot.PlayInvites ?? Array.Empty<PlaySessionInvite>())
        {
            PlayInvitesById[invite.InviteId] = invite;
        }

        foreach (var exchange in snapshot.PlayExchanges ?? Array.Empty<PlaySessionExchange>())
        {
            PlayExchangesById[exchange.ExchangeId] = exchange;
        }

        foreach (var grant in snapshot.PlayGrants ?? Array.Empty<PlaySessionGrant>())
        {
            PlayGrantsById[grant.GrantId] = grant;
        }

        foreach (var restore in snapshot.RestoreSummaries ?? Array.Empty<WorkspaceRestoreProjection>())
        {
            RestoreByUserId[restore.UserId] = restore;
        }

        BlackLedgerFactionOnboardingState = snapshot.BlackLedgerFactionOnboarding;
        CampaignArtifactRegistry = snapshot.CampaignArtifactRegistry;
    }

    internal static string ResolveStoragePath(IConfiguration configuration)
    {
        var configured = configuration["CHUMMER_COMMUNITY_STORE_PATH"] ?? configuration["Community:StorePath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        return Path.Combine(Path.GetTempPath(), "chummer6-hub", "community-store.json");
    }
}

internal sealed class SponsorSessionState
{
    public string SponsorSessionId { get; init; } = "";
    public string UserId { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string? ParticipantCodexCode { get; set; }
    public string RequestedLaneType { get; set; } = "participant_burst";
    public string RequestedLaneRole { get; set; } = "coding";
    public string Visibility { get; set; } = "group";
    public string Status { get; set; } = "intent_created";
    public bool Consented { get; set; }
    public string? FleetLaneId { get; set; }
    public string? FleetCredentialHandle { get; set; }
    public string? BoostCampaignId { get; set; }
    public string? BoostCodeId { get; set; }
    public string? DeviceAuthVerificationUri { get; set; }
    public string? DeviceAuthUserCode { get; set; }
    public string AuthorizationTier { get; set; } = "unknown";
    public string TierSource { get; set; } = "unknown";
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ConsentedAtUtc { get; set; }
    public DateTimeOffset? AuthorizedAtUtc { get; set; }
    public DateTimeOffset? ActivatedAtUtc { get; set; }
    public DateTimeOffset? StoppedAtUtc { get; set; }
    public List<SponsorSessionEventDto> Events { get; } = new();

    public SponsorSessionStatusDto Snapshot()
        => new(
            SponsorSessionId,
            UserId,
            GroupId,
            ProjectId,
            ParticipantCodexCode,
            RequestedLaneType,
            RequestedLaneRole,
            Visibility,
            Status,
            Consented,
            FleetLaneId,
            BoostCampaignId,
            BoostCodeId,
            DeviceAuthVerificationUri,
            DeviceAuthUserCode,
            CreatedAtUtc,
            UpdatedAtUtc,
            ConsentedAtUtc,
            ActivatedAtUtc,
            StoppedAtUtc,
            Events.ToArray(),
            AuthorizationTier,
            TierSource,
            AuthorizedAtUtc,
            !string.IsNullOrWhiteSpace(FleetCredentialHandle));
}

internal sealed record CommunityStoreSnapshot(
    IReadOnlyList<HubUserDto> Users,
    IReadOnlyList<GroupDto> Groups,
    IReadOnlyList<JoinCodeDto> JoinCodes,
    IReadOnlyList<BoostCampaignDto> Campaigns,
    IReadOnlyList<BoostCodeDto> BoostCodes,
    IReadOnlyList<SponsorSessionStateSnapshot> SponsorSessions,
    IReadOnlyList<LinkedIdentityDto>? LinkedIdentities,
    IReadOnlyList<ChannelLinkDto>? ChannelLinks,
    IReadOnlyList<ContributionReceiptDto> Receipts,
    IReadOnlyList<LedgerEntryDto> LedgerEntries,
    IReadOnlyList<RewardJournalEntryDto> RewardEntries,
    IReadOnlyList<EntitlementGrantDto> EntitlementEntries,
    IReadOnlyList<BadgeDto> Badges,
    IReadOnlyList<HubUserExperienceDto>? UserExperience = null,
    IReadOnlyList<ParticipationOperatorNotificationReceipt>? ParticipationNotificationReceipts = null,
    IReadOnlyList<BlackLedgerNewsDeliveryReceipt>? BlackLedgerNewsDeliveryReceipts = null,
    IReadOnlyList<BlackLedgerInboxEntry>? BlackLedgerInboxEntries = null,
    IReadOnlyList<BlackLedgerAdvisoryVoteReceipt>? BlackLedgerAdvisoryVoteReceipts = null,
    IReadOnlyList<BlackLedgerAdvisoryMailReceipt>? BlackLedgerAdvisoryMailReceipts = null,
    IReadOnlyList<BlackLedgerDispatch>? BlackLedgerDispatches = null,
    IReadOnlyList<DispatchDraft>? BlackLedgerDispatchDrafts = null,
    IReadOnlyList<DispatchGateReceipt>? BlackLedgerDispatchGateReceipts = null,
    IReadOnlyList<DispatchApprovalReceipt>? BlackLedgerDispatchApprovalReceipts = null,
    IReadOnlyList<DispatchPublicationReceipt>? BlackLedgerDispatchPublicationReceipts = null,
    IReadOnlyList<HeyyScamChatConversationState>? HeyyScamChatConversations = null,
    IReadOnlyList<HeyyScamChatDigestReceipt>? HeyyScamChatDigestReceipts = null,
    IReadOnlyList<HeyyScamChatApprovalReceipt>? HeyyScamChatApprovalReceipts = null,
    IReadOnlyList<HeyyScamChatOperatorSummaryReceipt>? HeyyScamChatOperatorSummaryReceipts = null,
    IReadOnlyList<ExecutiveAssistantChannelConversationState>? ExecutiveAssistantChannelConversations = null,
    IReadOnlyList<ExecutiveAssistantChannelMessageState>? ExecutiveAssistantChannelMessages = null,
    IReadOnlyList<ImportantWorkItemProjection>? ImportantWorkItems = null,
    IReadOnlyList<RunnerDossierProjection>? Dossiers = null,
    IReadOnlyList<CrewProjection>? Crews = null,
    IReadOnlyList<CampaignProjection>? CampaignSpines = null,
    IReadOnlyList<RunProjection>? Runs = null,
    IReadOnlyList<RosterTransferProjection>? RosterTransfers = null,
    IReadOnlyList<DossierMovementReceiptProjection>? DossierMovements = null,
    IReadOnlyList<GovernedPrepLaunchProjection>? PrepLaunches = null,
    IReadOnlyList<TravelPrefetchReceiptProjection>? TravelPrefetchReceipts = null,
    IReadOnlyList<AftermathRecapPackageProjection>? AftermathPackages = null,
    IReadOnlyList<CampaignAdoptionProjection>? CampaignAdoptions = null,
    IReadOnlyList<RunnerGoalProjection>? RunnerGoals = null,
    IReadOnlyList<ResolutionReportApprovalProjection>? ResolutionReportApprovals = null,
    IReadOnlyList<WorldTickProjection>? WorldTicks = null,
    IReadOnlyList<PlayerSafeNewsProjection>? PlayerSafeNews = null,
    IReadOnlyList<OpenRunListingProjection>? OpenRuns = null,
    IReadOnlyList<OpenRunJoinRequestProjection>? OpenRunJoinRequests = null,
    IReadOnlyList<OpenRunRosterEntryProjection>? OpenRunRoster = null,
    IReadOnlyList<OpenRunScheduleReceiptProjection>? OpenRunSchedules = null,
    IReadOnlyList<OpenRunMeetingHandoffProjection>? OpenRunMeetingHandoffs = null,
    IReadOnlyList<OpenRunCloseoutProjection>? OpenRunCloseouts = null,
    IReadOnlyList<WorkspaceRestoreProjection>? RestoreSummaries = null,
    BlackLedgerFactionOnboardingState? BlackLedgerFactionOnboarding = null,
    IReadOnlyList<PlaySessionBinding>? PlaySessions = null,
    IReadOnlyList<PlaySessionParticipant>? PlayParticipants = null,
    IReadOnlyList<PlaySessionInvite>? PlayInvites = null,
    IReadOnlyList<PlaySessionExchange>? PlayExchanges = null,
    IReadOnlyList<PlaySessionGrant>? PlayGrants = null,
    DateTimeOffset? PlayAuthorizationTimeHighWaterUtc = null,
    IReadOnlyList<RunnerTicketDto>? RunnerTickets = null,
    IReadOnlyList<ChronicleProjectDto>? ChronicleProjects = null,
    IReadOnlyList<CampaignCollaborationInviteState>? CampaignCollaborationInvites = null,
    IReadOnlyList<CampaignCharacterBindingState>? CampaignCharacterBindings = null,
    IReadOnlyList<CampaignSharedSheetAuditState>? CampaignSharedSheetAudit = null,
    IReadOnlyList<CampaignRunsiteState>? CampaignRunsites = null,
    IReadOnlyList<CampaignCreationIdempotencyState>? CampaignCreations = null,
    IReadOnlyList<CampaignInviteCreationIdempotencyState>? CampaignInviteCreations = null,
    IReadOnlyList<CampaignRunsiteDraftIdempotencyState>? CampaignRunsiteDraftCommands = null,
    IReadOnlyList<CampaignRunsitePublishIdempotencyState>? CampaignRunsitePublishCommands = null,
    IReadOnlyList<CampaignRedemptionIdempotencyState>? CampaignRedemptions = null,
    IReadOnlyList<CampaignSheetEditIdempotencyState>? CampaignSheetEdits = null,
    IReadOnlyList<CampaignGmAuthorityAuditState>? CampaignGmAuthorityAudit = null,
    IReadOnlyList<CampaignGmAuthorityIdempotencyState>? CampaignGmAuthorityCommands = null,
    IReadOnlyList<CampaignTeardownIdempotencyState>? CampaignTeardowns = null,
    HubArtifactStoreBackupPackage? CampaignArtifactRegistry = null,
    IReadOnlyDictionary<string, CampaignInviteAttemptWindow>? CampaignInviteAttempts = null,
    IReadOnlyList<RunnerBriefSnapshot>? RunnerBriefs = null,
    IReadOnlyList<RunnerGrantReviewBinding>? RunnerGrantReviews = null,
    IReadOnlyDictionary<string, string>? AccountIncarnations = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<CommunityAccountErasureCheckpoint>? AccountErasureCheckpoints = null);

internal sealed record CampaignCollaborationTransactionSnapshot(
    IReadOnlyList<HubUserDto> Users,
    IReadOnlyList<GroupDto> Groups,
    IReadOnlyList<RunnerDossierProjection> Dossiers,
    IReadOnlyList<CrewProjection> Crews,
    IReadOnlyList<CampaignProjection> Campaigns,
    IReadOnlyList<RunProjection> Runs,
    IReadOnlyList<CampaignCollaborationInviteState> Invites,
    IReadOnlyList<KeyValuePair<string, string>> InviteCodeIndex,
    IReadOnlyList<CampaignCharacterBindingState> CharacterBindings,
    IReadOnlyList<CampaignSharedSheetAuditState> SheetAudit,
    IReadOnlyList<KeyValuePair<string, CampaignRunsiteState>> Runsites,
    IReadOnlyList<KeyValuePair<string, CampaignCreationIdempotencyState>> CampaignCreations,
    IReadOnlyList<KeyValuePair<string, CampaignInviteCreationIdempotencyState>> InviteCreations,
    IReadOnlyList<KeyValuePair<string, CampaignRunsiteDraftIdempotencyState>> RunsiteDraftCommands,
    IReadOnlyList<KeyValuePair<string, CampaignRunsitePublishIdempotencyState>> RunsitePublishCommands,
    IReadOnlyList<KeyValuePair<string, CampaignRedemptionIdempotencyState>> Redemptions,
    IReadOnlyList<KeyValuePair<string, CampaignSheetEditIdempotencyState>> SheetEdits,
    IReadOnlyList<CampaignGmAuthorityAuditState> GmAuthorityAudit,
    IReadOnlyList<KeyValuePair<string, CampaignGmAuthorityIdempotencyState>> GmAuthorityCommands,
    IReadOnlyList<KeyValuePair<string, CampaignTeardownIdempotencyState>> Teardowns,
    IReadOnlyList<KeyValuePair<string, WorkspaceRestoreProjection>> RestoreProjections,
    IReadOnlyList<KeyValuePair<string, HubUserExperienceDto>> UserExperience);

public sealed record ImportantWorkItemProjection(
    string ItemId,
    string Kind,
    string Scope,
    string Summary,
    string Detail,
    string Status,
    string Priority,
    string? UserId,
    string? SubjectId,
    string? Source,
    string? Link,
    IReadOnlyList<string> Tags,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

internal sealed record SponsorSessionStateSnapshot(
    string SponsorSessionId,
    string UserId,
    string GroupId,
    string ProjectId,
    string? ParticipantCodexCode,
    string RequestedLaneType,
    string RequestedLaneRole,
    string Visibility,
    string Status,
    bool Consented,
    string? FleetLaneId,
    string? FleetCredentialHandle,
    string? BoostCampaignId,
    string? BoostCodeId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ConsentedAtUtc,
    DateTimeOffset? ActivatedAtUtc,
    DateTimeOffset? StoppedAtUtc,
    IReadOnlyList<SponsorSessionEventDto> Events,
    string AuthorizationTier = "unknown",
    string TierSource = "unknown",
    DateTimeOffset? AuthorizedAtUtc = null)
{
    public static SponsorSessionStateSnapshot FromState(SponsorSessionState state)
        => new(
            state.SponsorSessionId,
            state.UserId,
            state.GroupId,
            state.ProjectId,
            state.ParticipantCodexCode,
            state.RequestedLaneType,
            state.RequestedLaneRole,
            state.Visibility,
            state.Status,
            state.Consented,
            state.FleetLaneId,
            state.FleetCredentialHandle,
            state.BoostCampaignId,
            state.BoostCodeId,
            state.CreatedAtUtc,
            state.UpdatedAtUtc,
            state.ConsentedAtUtc,
            state.ActivatedAtUtc,
            state.StoppedAtUtc,
            state.Events.ToArray(),
            state.AuthorizationTier,
            state.TierSource,
            state.AuthorizedAtUtc);

    public SponsorSessionState ToState()
    {
        var state = new SponsorSessionState
        {
            SponsorSessionId = SponsorSessionId,
            UserId = UserId,
            GroupId = GroupId,
            ProjectId = ProjectId,
            ParticipantCodexCode = AccountService.NormalizeOptional(ParticipantCodexCode),
            RequestedLaneType = RequestedLaneType,
            RequestedLaneRole = RequestedLaneRole,
            Visibility = Visibility,
            Status = Status,
            Consented = Consented,
            FleetLaneId = FleetLaneId,
            FleetCredentialHandle = FleetCredentialHandle,
            BoostCampaignId = BoostCampaignId,
            BoostCodeId = BoostCodeId,
            CreatedAtUtc = CreatedAtUtc,
            UpdatedAtUtc = UpdatedAtUtc,
            ConsentedAtUtc = ConsentedAtUtc,
            AuthorizedAtUtc = AuthorizedAtUtc,
            ActivatedAtUtc = ActivatedAtUtc,
            StoppedAtUtc = StoppedAtUtc,
            AuthorizationTier = SponsorStatusPolicy.NormalizeAuthorizationTier(AuthorizationTier),
            TierSource = SponsorStatusPolicy.NormalizeTierSource(TierSource),
        };
        if (Events is not null)
        {
            state.Events.AddRange(Events);
        }

        return state;
    }
}
