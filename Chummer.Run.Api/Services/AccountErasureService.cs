using System.Security.Cryptography;
using System.Text;
using Chummer.Run.Api.Services.Community;
using Chummer.Run.Api.Services.Support;
using Chummer.Run.Contracts.Community;
using Chummer.Run.Contracts.Identity;
using Chummer.Run.Contracts.Privacy;

namespace Chummer.Run.Api.Services;

public interface IAccountErasureService
{
    Task<CurrentAccountErasureResponse> EraseAsync(
        string subjectId,
        CancellationToken cancellationToken);
}

public sealed class AccountErasureService : IAccountErasureService
{
    private const string ReceiptKeyConfig = "CHUMMER_ACCOUNT_ERASURE_RECEIPT_HMAC_KEY";
    private readonly AccountService _accounts;
    private readonly CommunityAccountErasureService _community;
    private readonly SupportStore _support;
    private readonly IAccountAuxiliaryDataErasureService _auxiliary;
    private readonly IHostedBuildAccountErasureClient _hostedBuild;
    private readonly HubIdentityClient _identity;
    private readonly AccountErasureJournalStore _journal;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _timeProvider;

    public AccountErasureService(
        AccountService accounts,
        CommunityAccountErasureService community,
        SupportStore support,
        IAccountAuxiliaryDataErasureService auxiliary,
        IHostedBuildAccountErasureClient hostedBuild,
        HubIdentityClient identity,
        AccountErasureJournalStore journal,
        IConfiguration configuration,
        TimeProvider? timeProvider = null)
    {
        _accounts = accounts;
        _community = community;
        _support = support;
        _auxiliary = auxiliary;
        _hostedBuild = hostedBuild;
        _identity = identity;
        _journal = journal;
        _configuration = configuration;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<CurrentAccountErasureResponse> EraseAsync(
        string subjectId,
        CancellationToken cancellationToken)
    {
        string normalizedSubject = string.IsNullOrWhiteSpace(subjectId)
            ? throw new ArgumentException("subjectId is required.", nameof(subjectId))
            : subjectId.Trim();
        _support.EnsureAccountErasureSupported();
        // Reject a known unsupported storage mode before the journal, external
        // workspace deletion or any local deletion. Component-level guards alone
        // are too late when only part of the deployment has moved to Teable.
        _community.EnsureAccountErasureSupported();
        _auxiliary.EnsureAccountErasureSupported();
        byte[] hmacKey = ResolveReceiptKey();
        try
        {
            string subjectKey = Hash(hmacKey, "subject", normalizedSubject);
            AccountErasureJournalEntry? previous = _journal.Find(subjectKey);
            // A subject-only command cannot distinguish a retry from a new Identity
            // incarnation, even when no Hub profile has been recreated yet.
            if (previous?.Stage == AccountErasureJournalStage.Completed)
            {
                _community.ReleaseCompletedFence(previous);
                throw Conflict("A completed erasure cannot authorize another subject-only request. An incarnation-bound erasure contract is required.");
            }
            if (previous?.Stage == AccountErasureJournalStage.IdentityPending)
                throw Conflict("Pending Identity erasure requires an incarnation-bound provider contract before recovery.");

            if (previous is not null && _community.WithConfirmedLocalDeletion(previous, checkpoint =>
                    _journal.ReconcileConfirmedLocalDeletion(checkpoint, normalizedSubject, _timeProvider.GetUtcNow())))
                throw Conflict("Confirmed local deletion was reconciled. Identity erasure requires an incarnation-bound provider contract before recovery.");

            HubUserDto? account = previous is null
                ? _accounts.GetAccountForNewErasure(normalizedSubject)
                : _accounts.GetBySubject(normalizedSubject);
            if (account is null || string.IsNullOrWhiteSpace(account.AccountIncarnationId))
                throw Conflict("Account erasure cannot establish the current account incarnation.");

            string userKey = Hash(hmacKey, "user", account.UserId);
            string incarnationKey = Hash(hmacKey, "account-incarnation", account.UserId, account.AccountIncarnationId);
            if (previous is not null
                && (previous.OperationId is null
                    || previous.UserKeySha256 != userKey
                    || previous.AccountIncarnationKeySha256 != incarnationKey))
                throw Conflict("The pending erasure belongs to an unknown or different account incarnation.");

            AccountErasureJournalEntry journalEntry = _journal.Begin(
                subjectKey, userKey, _timeProvider.GetUtcNow(), incarnationKey);
            if (!journalEntry.Components.Any(static component => component.Component == "hosted_build_workspaces"))
            {
                if (journalEntry.HostedBuildAttemptedAtUtc is not null)
                    throw Conflict("Hosted Build erasure has an unknown outcome and cannot be replayed by subject.");
                journalEntry = _journal.MarkExternalAttempt(
                    subjectKey, journalEntry.OperationId!, identity: false, _timeProvider.GetUtcNow());
                HostedBuildAccountErasureResult hosted =
                    await _hostedBuild.EraseOwnerWorkspacesAsync(normalizedSubject, cancellationToken);
                RequireReceipt(hosted.ReceiptSha256, "Hosted Build");
                journalEntry = _journal.RecordComponent(
                    subjectKey,
                    new AccountErasureComponentReceipt(
                        Component: "hosted_build_workspaces",
                        Completed: true,
                        RecordsRemoved: hosted.WorkspaceRowsRemoved,
                        ReceiptSha256: hosted.ReceiptSha256.ToLowerInvariant()),
                    _timeProvider.GetUtcNow(), journalEntry.OperationId);
            }

            _accounts.EraseAccountIncarnation(account, () =>
            {
                SupportReporterErasureResult support = _support.EraseReporter(account.UserId, normalizedSubject);
                journalEntry = _journal.RecordComponent(
                    subjectKey,
                    new AccountErasureComponentReceipt(
                        Component: "support",
                        Completed: true,
                        RecordsRemoved: support.CasesRemoved + support.IndexRecordsRemoved,
                        ReceiptSha256: Hash(
                            hmacKey,
                            "support",
                            support.CasesRemoved.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            support.IndexRecordsRemoved.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                    _timeProvider.GetUtcNow(), journalEntry.OperationId);

                AccountAuxiliaryDataErasureResult auxiliary = _auxiliary.Erase(account.UserId, normalizedSubject);
                journalEntry = _journal.RecordComponent(
                    subjectKey,
                    new AccountErasureComponentReceipt(
                        Component: "first_party_auxiliary_stores",
                        Completed: true,
                        RecordsRemoved: auxiliary.RecordsRemoved,
                        ReceiptSha256: Hash(
                            hmacKey,
                            "auxiliary",
                            string.Join('|', auxiliary.RecordsRemovedByComponent
                                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                                .Select(static pair => $"{pair.Key}:{pair.Value}")))),
                    _timeProvider.GetUtcNow(), journalEntry.OperationId);

                // Queue only local reconciliation before the commit. Recovery
                // still needs the atomic Community checkpoint, never this intent alone.
                journalEntry = _journal.PrepareLocalDeletion(
                    subjectKey, normalizedSubject, journalEntry.OperationId!, _timeProvider.GetUtcNow());
                CommunityAccountErasureCheckpoint checkpoint = _community.EraseForOperation(
                    normalizedSubject, account, journalEntry, community =>
                        CreateCommunityReceipt(community, hmacKey));
                journalEntry = _journal.RecordComponent(
                    subjectKey,
                    checkpoint.Component,
                    _timeProvider.GetUtcNow(), journalEntry.OperationId);

                journalEntry = _journal.MarkIdentityPending(
                    subjectKey, normalizedSubject, _timeProvider.GetUtcNow(), journalEntry.OperationId);
            });
            return await DispatchIdentityAsync(journalEntry, normalizedSubject, hmacKey, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hmacKey);
        }
    }

    internal Task RecoverPendingIdentityAsync(
        PendingIdentityAccountErasure pending,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        cancellationToken.ThrowIfCancellationRequested();
        byte[] hmacKey = ResolveReceiptKey();
        try
        {
            string subjectKey = Hash(hmacKey, "subject", pending.SubjectId);
            if (!FixedDigestEquals(subjectKey, pending.Entry.SubjectKeySha256))
            {
                throw new CryptographicException("Pending Identity erasure subject binding is invalid.");
            }

            AccountErasureJournalEntry? current = _journal.Find(subjectKey);
            if (pending.Entry.OperationId is null || current is null || current.OperationId != pending.Entry.OperationId
                || (pending.Entry.Stage != AccountErasureJournalStage.IdentityPending
                    && !(pending.Entry.Stage == AccountErasureJournalStage.Started && pending.Entry.LocalDeletionPreparedAtUtc is not null)))
                throw Conflict("The queued erasure operation is missing, legacy, or superseded.");
            if (current.Stage == AccountErasureJournalStage.Completed)
            {
                _community.ReleaseCompletedFence(current);
                return Task.CompletedTask;
            }
            if (current.Stage == AccountErasureJournalStage.Started)
            {
                if (current.LocalDeletionPreparedAtUtc is null)
                    throw Conflict("Local erasure has no durable preparation.");
                if (_community.WithConfirmedLocalDeletion(current, checkpoint =>
                        _journal.ReconcileConfirmedLocalDeletion(checkpoint, pending.SubjectId, _timeProvider.GetUtcNow())))
                    throw Conflict("Confirmed local deletion was reconciled. Identity erasure requires an incarnation-bound provider contract before recovery.");
                _journal.DelayIdentityRecovery(subjectKey, _timeProvider.GetUtcNow(), current.OperationId);
                throw Conflict("Local deletion is not confirmed; recovery cannot erase an account from intent alone.");
            }

            // Even an unattempted Hub operation cannot establish that Identity
            // has not independently removed and recreated this deterministic ID.
            // Keep the durable row for reconciliation; never guess from absence
            // of a Hub profile or from the outcome of an earlier HTTP request.
            _journal.DelayIdentityRecovery(subjectKey, _timeProvider.GetUtcNow(), current.OperationId);
            throw Conflict("Pending Identity erasure requires an incarnation-bound provider contract before recovery.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hmacKey);
        }
    }

    internal void RecoverCompletedLocalCleanup(AccountErasureJournalEntry expected)
    {
        AccountErasureJournalEntry? current = _journal.Find(expected.SubjectKeySha256);
        if (current is null || !AccountErasureJournalStore.SameCompletion(current, expected))
            throw Conflict("The completed erasure operation is missing or superseded.");
        // This path uses no raw subject and never dispatches remote deletion or
        // removes account data. A failed acknowledgment leaves cleanup retryable.
        _community.ReleaseCompletedFence(current);
        _journal.ConfirmCompletedLocalCleanup(current, _timeProvider.GetUtcNow());
    }

    private async Task<CurrentAccountErasureResponse> DispatchIdentityAsync(
        AccountErasureJournalEntry entry,
        string subjectId,
        byte[] hmacKey,
        CancellationToken cancellationToken)
    {
        if (entry.OperationId is null || entry.AccountIncarnationKeySha256 is null
            || entry.Stage != AccountErasureJournalStage.IdentityPending)
            throw Conflict("The pending Identity erasure has no reliable incarnation binding.");
        if (entry.IdentityAttemptedAtUtc is not null || entry.IdentityReconciliationRequiredAtUtc is not null)
            throw Conflict("Identity erasure has an unknown outcome and cannot be replayed by subject.");

        if (!_community.WithConfirmedLocalDeletion(entry, _ => entry = _journal.MarkExternalAttempt(
                entry.SubjectKeySha256, entry.OperationId!, identity: true, _timeProvider.GetUtcNow())))
            throw Conflict("Identity dispatch requires the operation's durable local erasure fence.");
        try
        {
            IdentitySubjectErasureResponse identity = await _identity.EraseSubjectAsync(subjectId, cancellationToken);
            return CompleteIdentity(entry, identity, hmacKey);
        }
        catch
        {
            // A timeout, cancellation or failed receipt write cannot prove that
            // Identity did not commit. Retain the fence and never replay by subject.
            _journal.RequireIdentityReconciliation(entry, _timeProvider.GetUtcNow());
            throw;
        }
    }

    private static HubRequestAuthException Conflict(string detail)
        => new(StatusCodes.Status409Conflict, detail);

    private CurrentAccountErasureResponse CompleteIdentity(
        AccountErasureJournalEntry journalEntry,
        IdentitySubjectErasureResponse identity,
        byte[] hmacKey)
    {
        DateTimeOffset erasedAtUtc = _timeProvider.GetUtcNow();
        var identityComponent = new AccountErasureComponentReceipt(
            Component: "identity",
            Completed: true,
            RecordsRemoved: identity.RevokedSessionCount + identity.DeletedEmailTicketCount + (identity.Erased ? 1 : 0),
            ReceiptSha256: Hash(
                hmacKey,
                "identity",
                identity.SubjectKeySha256,
                identity.RevokedSessionCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                identity.DeletedEmailTicketCount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        AccountErasureComponentReceipt[] components = [.. journalEntry.Components, identityComponent];
        string receiptSha256 = Hash(
            hmacKey,
            "account-erasure",
            journalEntry.SubjectKeySha256,
            journalEntry.UserKeySha256 ?? "none",
            journalEntry.OperationId ?? "legacy",
            journalEntry.AccountIncarnationKeySha256 ?? "unknown",
            erasedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            string.Join('|', components.Select(static component =>
                $"{component.Component}:{component.RecordsRemoved}:{component.ReceiptSha256}")));
        AccountErasureJournalEntry completed = _journal.Complete(
            journalEntry.SubjectKeySha256,
            identityComponent,
            erasedAtUtc,
            receiptSha256,
            journalEntry.OperationId);
        RecoverCompletedLocalCleanup(completed);
        return ToResponse(completed);
    }

    private static CurrentAccountErasureResponse ToResponse(AccountErasureJournalEntry entry)
    {
        if (entry.Stage != AccountErasureJournalStage.Completed
            || entry.CompletedAtUtc is null
            || entry.ReceiptSha256 is null)
        {
            throw new InvalidOperationException("Account-erasure journal entry is not complete.");
        }

        return new CurrentAccountErasureResponse(
            Erased: true,
            SubjectKeySha256: entry.SubjectKeySha256,
            UserKeySha256: entry.UserKeySha256,
            Components: entry.Components,
            ErasedAtUtc: entry.CompletedAtUtc.Value,
            ReceiptSha256: entry.ReceiptSha256);
    }

    private byte[] ResolveReceiptKey()
    {
        string? configured = _configuration[ReceiptKeyConfig];
        if (string.IsNullOrWhiteSpace(configured))
        {
            throw new HubRequestAuthException(
                StatusCodes.Status503ServiceUnavailable,
                "Account erasure is unavailable right now. Try again later.");
        }

        string normalized = configured.Trim();
        byte[] key;
        try
        {
            key = Convert.FromBase64String(normalized);
        }
        catch (FormatException)
        {
            key = Encoding.UTF8.GetBytes(normalized);
        }

        if (key.Length < 32)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new HubRequestAuthException(
                StatusCodes.Status503ServiceUnavailable,
                "Account erasure is unavailable right now. Try again later.");
        }

        return key;
    }

    private static AccountErasureComponentReceipt CreateCommunityReceipt(CommunityAccountErasureResult community, byte[] key)
        => new("community", true, community.RecordsRemoved,
            Hash(key, "community",
                community.RecordsRemoved.ToString(System.Globalization.CultureInfo.InvariantCulture),
                community.OwnedGroupsRemoved.ToString(System.Globalization.CultureInfo.InvariantCulture),
                community.PlayAuthorizationRecordsRemoved.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    internal static string Hash(byte[] key, params string[] parts)
    {
        string value = "chummer.account-erasure.v1\0" + string.Join('\0', parts);
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        byte[] digest = HMACSHA256.HashData(key, bytes);
        try
        {
            return Convert.ToHexString(digest).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    private static bool FixedDigestEquals(string left, string right)
    {
        byte[] leftBytes = Encoding.ASCII.GetBytes(left);
        byte[] rightBytes = Encoding.ASCII.GetBytes(right);
        try
        {
            return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(leftBytes);
            CryptographicOperations.ZeroMemory(rightBytes);
        }
    }
    private static void RequireReceipt(string receiptSha256, string component)
    {
        if (receiptSha256.Length != 64 || receiptSha256.Any(static value => !Uri.IsHexDigit(value)))
        {
            throw new HubRequestAuthException(
                StatusCodes.Status503ServiceUnavailable,
                $"{component} account erasure returned an invalid receipt.");
        }
    }
}
