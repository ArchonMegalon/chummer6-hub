using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Chummer.Control.Contracts.Support;
using Chummer.Run.Api.Services;
using Chummer.Run.Api.Services.Community;
using Chummer.Run.Api.Services.Support;
using Chummer.Run.Contracts.Community;
using Chummer.Run.Contracts.Identity;
using Chummer.Run.Contracts.Privacy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chummer.Tests;

public sealed class AccountErasureServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unsupported_primary_component_rejects_before_journal_or_any_erasure(bool primaryCommunity)
    {
        using var remote = new TeableRevisionStoreTests.Remote();
        using Fixture fixture = new(primaryCommunity ? remote : null);
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser { Unsupported = !primaryCommunity };
        var service = new AccountErasureService(
            fixture.Accounts, new CommunityAccountErasureService(fixture.Community), fixture.Support,
            auxiliary, hosted, identity, fixture.Journal, fixture.Configuration);
        byte[] support = File.ReadAllBytes(fixture.Support.StoragePath);
        int writes = remote.HeadPosts;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.EraseAsync("subject-delete", CancellationToken.None));

        Assert.False(hosted.Called);
        Assert.Equal(0, identityCalls);
        Assert.Equal(0, auxiliary.EraseCalls);
        Assert.False(File.Exists(fixture.Journal.StoragePath));
        Assert.Equal(support, File.ReadAllBytes(fixture.Support.StoragePath));
        Assert.Single(fixture.Support.CasesById);
        Assert.NotNull(fixture.Accounts.GetBySubject("subject-delete"));
        Assert.Equal(writes, remote.HeadPosts);
    }

    [Fact]
    public async Task Erase_completes_first_party_planes_before_revoking_identity()
    {
        using Fixture fixture = new();
        bool identityObservedLocalErasure = false;
        HubIdentityClient identity = fixture.CreateIdentityClient(request =>
        {
            Assert.Equal(HttpMethod.Delete, request.Method);
            Assert.Equal("identity-admin", request.Headers.GetValues("X-Identity-Admin-Key").Single());
            identityObservedLocalErasure = fixture.Community.UsersById.Count == 0
                                           && fixture.Support.CasesById.Count == 0;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new IdentitySubjectErasureResponse(
                    Erased: true,
                    SubjectKeySha256: new string('b', 64),
                    RevokedSessionCount: 2,
                    DeletedEmailTicketCount: 1,
                    ErasedAtUtc: DateTimeOffset.UtcNow))
            };
        });
        var hosted = new RecordingHostedBuildEraser();
        var service = new AccountErasureService(
            fixture.Accounts,
            new CommunityAccountErasureService(fixture.Community),
            fixture.Support,
            new EmptyAuxiliaryEraser(),
            hosted,
            identity,
            fixture.Journal,
            fixture.Configuration);

        CurrentAccountErasureResponse result =
            await service.EraseAsync("subject-delete", CancellationToken.None);

        Assert.True(result.Erased);
        Assert.True(hosted.Called);
        Assert.True(identityObservedLocalErasure);
        Assert.Equal(5, result.Components.Count);
        Assert.All(result.Components, static component => Assert.True(component.Completed));
        Assert.Equal(64, result.SubjectKeySha256.Length);
        Assert.Equal(64, result.UserKeySha256?.Length);
        Assert.Equal(64, result.ReceiptSha256.Length);
        Assert.Empty(fixture.Community.UsersById);
        Assert.Empty(fixture.Support.CasesById);
        Assert.NotNull(fixture.ReloadJournal().Find(result.SubjectKeySha256)?.LocalCleanupCompletedAtUtc);
        Assert.Empty(fixture.Journal.GetCompletedAwaitingLocalCleanup());
    }

    [Fact]
    public async Task Hosted_build_failure_leaves_local_account_and_identity_untouched()
    {
        using Fixture fixture = new();
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        var hosted = new FailingHostedBuildEraser();
        var service = new AccountErasureService(
            fixture.Accounts,
            new CommunityAccountErasureService(fixture.Community),
            fixture.Support,
            new EmptyAuxiliaryEraser(),
            hosted,
            identity,
            fixture.Journal,
            fixture.Configuration);

        await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.EraseAsync("subject-delete", CancellationToken.None));

        Assert.Equal(0, identityCalls);
        Assert.Single(fixture.Community.UsersById);
        Assert.Single(fixture.Support.CasesById);

        var restarted = fixture.CreateService(identity, hosted, journal: fixture.ReloadJournal());
        HubRequestAuthException conflict = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => restarted.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Contains("unknown outcome", conflict.Message, StringComparison.Ordinal);
        Assert.Equal(1, hosted.Calls);
        Assert.Equal(0, identityCalls);
    }

    [Fact]
    public async Task Lost_identity_response_is_not_replayed_after_restart_or_without_a_new_hub_profile()
    {
        using Fixture fixture = new();
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            // The upstream delete may have committed; a reused subject is not
            // proof that a later retry would still address that incarnation.
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        AccountErasureService service = fixture.CreateService(identity, hosted, auxiliary);
        await Assert.ThrowsAsync<HubRequestAuthException>(() => service.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Empty(fixture.Community.UsersById);
        PendingIdentityAccountErasure pending = Assert.Single(fixture.Journal.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddMinutes(2)));
        Assert.NotNull(pending.Entry.IdentityAttemptedAtUtc);
        Assert.NotNull(pending.Entry.IdentityReconciliationRequiredAtUtc);
        using (var restartedCommunity = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance))
        {
            Assert.Single(restartedCommunity.AccountErasureCheckpoints);
            Assert.Throws<HubRequestAuthException>(() => new AccountService(restartedCommunity).EnsureUser("subject-delete"));
        }

        AccountErasureJournalStore reloaded = fixture.ReloadJournal();
        service = fixture.CreateService(identity, hosted, auxiliary, reloaded);
        HubRequestAuthException recovery = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.RecoverPendingIdentityAsync(pending, CancellationToken.None));
        byte[] deferred = File.ReadAllBytes(fixture.Journal.StoragePath);
        HubRequestAuthException retry = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, recovery.StatusCode);
        Assert.Contains("incarnation-bound", recovery.Message, StringComparison.Ordinal);
        Assert.Equal(StatusCodes.Status409Conflict, retry.StatusCode);
        Assert.Equal(1, identityCalls);
        Assert.Equal(1, hosted.Calls);
        Assert.Equal(1, auxiliary.EraseCalls);
        Assert.Equal(1, reloaded.Find(pending.Entry.SubjectKeySha256)?.IdentityRecoveryAttempts);
        Assert.Equal(pending.Entry.IdentityAttemptedAtUtc, reloaded.Find(pending.Entry.SubjectKeySha256)?.IdentityAttemptedAtUtc);
        Assert.Equal(deferred, File.ReadAllBytes(fixture.Journal.StoragePath));
        string persisted = File.ReadAllText(fixture.Journal.StoragePath);
        Assert.DoesNotContain("subject-delete", persisted, StringComparison.Ordinal);
        Assert.DoesNotContain("delete@example.invalid", persisted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Even_unattempted_identity_recovery_requires_provider_incarnation_evidence()
    {
        using Fixture fixture = new();
        PendingIdentityAccountErasure pending = fixture.PreparePendingIdentity();
        int calls = 0;
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        AccountErasureJournalStore reloaded = fixture.ReloadJournal();
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            calls++;
            return IdentitySuccess();
        }), hosted, auxiliary, reloaded);

        HubRequestAuthException conflict = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.RecoverPendingIdentityAsync(pending, CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Contains("incarnation-bound", conflict.Message, StringComparison.Ordinal);
        Assert.Null(reloaded.Find(pending.Entry.SubjectKeySha256)?.IdentityAttemptedAtUtc);
        Assert.Equal(AccountErasureJournalStage.IdentityPending, reloaded.Find(pending.Entry.SubjectKeySha256)?.Stage);
        Assert.Equal(0, calls);
        Assert.Equal(0, hosted.Calls);
        Assert.Equal(0, auxiliary.EraseCalls);
        Assert.Equal(1, reloaded.Find(pending.Entry.SubjectKeySha256)?.IdentityRecoveryAttempts);
        Assert.Equal(pending.Entry.PendingSubjectCiphertext, reloaded.Find(pending.Entry.SubjectKeySha256)?.PendingSubjectCiphertext);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("new-user-id")]
    [InlineData("same-user-id-and-timestamps")]
    public async Task Completed_erasure_does_not_claim_to_erase_a_reused_subject(string recreation)
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        int identityCalls = 0;
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return IdentitySuccess();
        }), hosted, auxiliary);
        CurrentAccountErasureResponse first = await service.EraseAsync("subject-delete", CancellationToken.None);
        HubUserDto? recreated = recreation == "absent" ? null : fixture.Recreate(original, recreation == "same-user-id-and-timestamps");
        byte[] journal = File.ReadAllBytes(fixture.Journal.StoragePath);
        byte[] community = File.ReadAllBytes(fixture.Community.StoragePath);
        byte[] support = File.ReadAllBytes(fixture.Support.StoragePath);

        HubRequestAuthException conflict = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.EraseAsync("subject-delete", CancellationToken.None));

        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Contains("incarnation-bound", conflict.Message, StringComparison.Ordinal);
        Assert.Equal(first.ReceiptSha256, fixture.Journal.Find(first.SubjectKeySha256)?.ReceiptSha256);
        Assert.Equal(recreated, fixture.Accounts.GetBySubject("subject-delete"));
        Assert.Equal(1, identityCalls);
        Assert.Equal(1, hosted.Calls);
        Assert.Equal(1, auxiliary.EraseCalls);
        Assert.Equal(journal, File.ReadAllBytes(fixture.Journal.StoragePath));
        Assert.Equal(community, File.ReadAllBytes(fixture.Community.StoragePath));
        Assert.Equal(support, File.ReadAllBytes(fixture.Support.StoragePath));
    }

    [Fact]
    public async Task Recovery_of_the_same_completed_operation_is_a_read_only_no_op_after_recreation()
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        PendingIdentityAccountErasure? pending = null;
        int calls = 0;
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            calls++;
            pending = Assert.Single(fixture.Journal.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddMinutes(2)));
            return IdentitySuccess();
        }));
        CurrentAccountErasureResponse result = await service.EraseAsync("subject-delete", CancellationToken.None);
        HubUserDto recreated = fixture.Recreate(original, reuseIds: true);
        byte[] before = File.ReadAllBytes(fixture.Journal.StoragePath);

        await service.RecoverPendingIdentityAsync(Assert.IsType<PendingIdentityAccountErasure>(pending), CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal(recreated, fixture.Accounts.GetBySubject("subject-delete"));
        Assert.Equal(result.ReceiptSha256, fixture.Journal.Find(result.SubjectKeySha256)?.ReceiptSha256);
        Assert.Equal(before, File.ReadAllBytes(fixture.Journal.StoragePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_identity_does_not_delete_a_recreated_hub_account(bool reuseIds)
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        PendingIdentityAccountErasure pending = fixture.PreparePendingIdentity();
        HubUserDto recreated = fixture.Recreate(original, reuseIds);
        int identityCalls = 0;
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return IdentitySuccess();
        }), hosted, auxiliary);
        HubRequestAuthException recovery = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.RecoverPendingIdentityAsync(pending, CancellationToken.None));
        HubRequestAuthException retry = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, recovery.StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict, retry.StatusCode);
        Assert.Contains("incarnation-bound", recovery.Message, StringComparison.Ordinal);
        Assert.Equal(recreated, fixture.Accounts.GetBySubject("subject-delete"));
        Assert.Equal(0, identityCalls);
        Assert.Equal(0, hosted.Calls);
        Assert.Equal(0, auxiliary.EraseCalls);
        Assert.Equal(1, fixture.Journal.Find(pending.Entry.SubjectKeySha256)?.IdentityRecoveryAttempts);
        Assert.Null(fixture.Journal.Find(pending.Entry.SubjectKeySha256)?.IdentityAttemptedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Old_recovery_snapshot_cannot_resurrect_a_missing_or_replaced_operation(bool replacement)
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        PendingIdentityAccountErasure pending = fixture.PreparePendingIdentity();
        AccountErasureJournalEntry completed = fixture.Journal.Complete(pending.Entry.SubjectKeySha256,
            new AccountErasureComponentReceipt("identity", true, 1, new string('d', 64)),
            pending.Entry.StartedAtUtc, new string('e', 64), pending.Entry.OperationId);
        fixture.Journal.ConfirmCompletedLocalCleanup(completed, pending.Entry.StartedAtUtc);
        fixture.Journal.PruneExpired(pending.Entry.StartedAtUtc.AddDays(366));
        if (replacement)
        {
            fixture.Recreate(original, reuseIds: true);
            fixture.BeginForCurrentAccount(pending.Entry.StartedAtUtc);
        }
        int identityCalls = 0;
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return IdentitySuccess();
        }));
        byte[] before = File.ReadAllBytes(fixture.Journal.StoragePath);

        HubRequestAuthException conflict = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.RecoverPendingIdentityAsync(pending, CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Contains("superseded", conflict.Message, StringComparison.Ordinal);
        Assert.Equal(0, identityCalls);
        Assert.Equal(before, File.ReadAllBytes(fixture.Journal.StoragePath));
    }

    [Theory]
    [InlineData(AccountErasureJournalStage.Started)]
    [InlineData(AccountErasureJournalStage.IdentityPending)]
    [InlineData(AccountErasureJournalStage.Completed)]
    public async Task Legacy_journal_is_readable_but_cannot_authorize_subject_only_replay(AccountErasureJournalStage stage)
    {
        using Fixture fixture = new();
        AccountErasureJournalEntry entry;
        if (stage == AccountErasureJournalStage.Started)
            entry = fixture.BeginForCurrentAccount();
        else
        {
            entry = fixture.PreparePendingIdentity().Entry;
            if (stage == AccountErasureJournalStage.Completed)
                fixture.Journal.Complete(entry.SubjectKeySha256,
                    new AccountErasureComponentReceipt("identity", true, 1, new string('d', 64)),
                    DateTimeOffset.UtcNow, new string('e', 64), entry.OperationId);
        }
        AccountErasureLegacyJournal.Write(fixture.Journal.StoragePath, fixture.Configuration["CHUMMER_ACCOUNT_ERASURE_RECEIPT_HMAC_KEY"]!);
        AccountErasureJournalStore legacy = fixture.ReloadJournal();
        int identityCalls = 0;
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return IdentitySuccess();
        }), hosted, auxiliary, legacy);
        byte[] before = File.ReadAllBytes(legacy.StoragePath);

        HubRequestAuthException conflict = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        if (stage == AccountErasureJournalStage.IdentityPending)
        {
            PendingIdentityAccountErasure pending = Assert.Single(legacy.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddMinutes(2)));
            await Assert.ThrowsAsync<HubRequestAuthException>(() => service.RecoverPendingIdentityAsync(pending, CancellationToken.None));
        }
        Assert.Equal(0, identityCalls);
        Assert.Equal(0, hosted.Calls);
        Assert.Equal(0, auxiliary.EraseCalls);
        Assert.Equal(before, File.ReadAllBytes(legacy.StoragePath));
    }

    [Fact]
    public async Task Started_operation_rejects_recreated_ids_before_external_or_local_erasure()
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        fixture.BeginForCurrentAccount();
        new CommunityAccountErasureService(fixture.Community).Erase("subject-delete");
        HubUserDto recreated = fixture.Recreate(original, reuseIds: true);
        int identityCalls = 0;
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return IdentitySuccess();
        }), hosted, auxiliary);
        byte[] before = File.ReadAllBytes(fixture.Journal.StoragePath);

        HubRequestAuthException conflict = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Equal(recreated, fixture.Accounts.GetBySubject("subject-delete"));
        Assert.Equal(0, identityCalls);
        Assert.Equal(0, hosted.Calls);
        Assert.Equal(0, auxiliary.EraseCalls);
        Assert.Single(fixture.Support.CasesById);
        Assert.Equal(before, File.ReadAllBytes(fixture.Journal.StoragePath));
    }

    [Fact]
    public async Task Account_recreated_while_hosted_request_is_in_flight_is_not_locally_erased()
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        HubUserDto? recreated = null;
        int identityCalls = 0;
        var hosted = new RecordingHostedBuildEraser
        {
            OnErase = () =>
            {
                new CommunityAccountErasureService(fixture.Community).Erase("subject-delete");
                recreated = fixture.Recreate(original, reuseIds: true);
            }
        };
        var auxiliary = new EmptyAuxiliaryEraser();
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return IdentitySuccess();
        }), hosted, auxiliary);

        InvalidOperationException conflict = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Contains("incarnation changed", conflict.Message, StringComparison.Ordinal);
        Assert.NotNull(recreated);
        Assert.Equal(recreated, fixture.Accounts.GetBySubject("subject-delete"));
        Assert.Single(fixture.Support.CasesById);
        Assert.Equal(0, auxiliary.EraseCalls);
        Assert.Equal(0, identityCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Identity_in_flight_fences_profile_creation_and_survives_reload(bool upsert)
    {
        using Fixture fixture = new();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateAsyncIdentityClient(async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref identityCalls);
            entered.SetResult(true);
            await release.Task.WaitAsync(cancellationToken);
            return IdentitySuccess();
        });
        Task<CurrentAccountErasureResponse> erase = fixture.CreateService(identity).EraseAsync("subject-delete", CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var reloaded = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
            foreach (CommunityStore store in new[] { fixture.Community, reloaded })
            {
                var accounts = new AccountService(store);
                var links = new IdentityLinkService(store, accounts);
                HubRequestAuthException conflict = await Task.Run(() => Assert.Throws<HubRequestAuthException>(() =>
                {
                    if (upsert) accounts.UpsertProfile(new UpsertHubUserProfileRequest("SUBJECT-DELETE", "Replacement"));
                    else accounts.EnsureUserWithStatus("SUBJECT-DELETE", "Replacement");
                })).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
                Assert.Equal(StatusCodes.Status409Conflict, Assert.Throws<HubRequestAuthException>(() =>
                    links.LinkEmail(new("SUBJECT-DELETE", "replacement@example.invalid"))).StatusCode);
                Assert.Equal(StatusCodes.Status409Conflict, Assert.Throws<HubRequestAuthException>(() =>
                    links.LinkChannel(new("subject-delete", "telegram_official_bot", "replacement"))).StatusCode);
                Assert.Null(accounts.GetBySubject("subject-delete"));
            }
            Assert.Single(reloaded.AccountErasureCheckpoints);
            Assert.NotNull(fixture.Accounts.EnsureUser("unrelated-subject"));
            Assert.Equal(1, identityCalls);
        }
        finally
        {
            release.TrySetResult(true);
            await erase.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Empty(fixture.Community.AccountErasureCheckpoints);
        using var completed = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        Assert.Empty(completed.AccountErasureCheckpoints);
        Assert.NotNull(new AccountService(completed).EnsureUser("subject-delete", "New lifetime"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Confirmed_community_commit_repairs_only_local_journal_after_restart(bool failPendingTransition, bool queuedRecovery)
    {
        using Fixture fixture = new();
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { identityCalls++; return IdentitySuccess(); });
        fixture.FailLocalConfirmation(failPendingTransition);
        await Assert.ThrowsAsync<IOException>(() => fixture.CreateService(identity, hosted, auxiliary)
            .EraseAsync("subject-delete", CancellationToken.None));
        Assert.Empty(fixture.Community.UsersById);
        CommunityAccountErasureCheckpoint checkpoint = Assert.Single(fixture.Community.AccountErasureCheckpoints.Values);
        AccountErasureJournalEntry interrupted = fixture.ReloadJournal().Find(checkpoint.SubjectKeySha256)!;
        Assert.Equal(AccountErasureJournalStage.Started, interrupted.Stage);
        Assert.Equal(failPendingTransition, interrupted.Components.Any(component => component.Component == "community"));
        Assert.Null(interrupted.IdentityAttemptedAtUtc);

        using var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        var journal = fixture.ReloadJournal();
        var restarted = fixture.CreateService(identity, hosted, auxiliary, journal, community);
        PendingIdentityAccountErasure interruptedWork = Assert.Single(journal.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddMinutes(2)));
        Assert.Equal(AccountErasureJournalStage.Started, interruptedWork.Entry.Stage);
        HubRequestAuthException conflict = await Assert.ThrowsAsync<HubRequestAuthException>(() => queuedRecovery
            ? restarted.RecoverPendingIdentityAsync(interruptedWork, CancellationToken.None)
            : restarted.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Contains("reconciled", conflict.Message, StringComparison.Ordinal);
        AccountErasureJournalEntry reconciled = fixture.ReloadJournal().Find(checkpoint.SubjectKeySha256)!;
        Assert.Equal(AccountErasureJournalStage.IdentityPending, reconciled.Stage);
        Assert.Equal(checkpoint.OperationId, reconciled.OperationId);
        Assert.Equal(checkpoint.Component, Assert.Single(reconciled.Components, component => component.Component == "community"));
        Assert.Equal(4, reconciled.Components.Count);
        Assert.NotNull(reconciled.IdentityReconciliationRequiredAtUtc);
        Assert.Null(reconciled.IdentityAttemptedAtUtc);
        Assert.Throws<HubRequestAuthException>(() => new AccountService(community).EnsureUser("subject-delete"));
        PendingIdentityAccountErasure pending = Assert.Single(journal.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddMinutes(2)));
        await Assert.ThrowsAsync<HubRequestAuthException>(() => restarted.RecoverPendingIdentityAsync(pending, CancellationToken.None));
        byte[] before = File.ReadAllBytes(journal.StoragePath);
        await Assert.ThrowsAsync<HubRequestAuthException>(() => restarted.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(before, File.ReadAllBytes(journal.StoragePath));
        Assert.Equal(0, identityCalls);
        Assert.Equal(1, hosted.Calls);
        Assert.Equal(1, auxiliary.EraseCalls);
        Assert.DoesNotContain("subject-delete", File.ReadAllText(community.StoragePath), StringComparison.Ordinal);
        Assert.DoesNotContain("delete@example.invalid", File.ReadAllText(community.StoragePath), StringComparison.Ordinal);
        Assert.DoesNotContain("subject-delete", File.ReadAllText(journal.StoragePath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_fence_blocks_empty_startup_after_confirmation_failure_and_snapshot_loss(bool corrupt)
    {
        using Fixture fixture = new();
        CommunityAccountErasureCheckpoint checkpoint = await fixture.PrepareOtherPendingFence();
        Assert.Equal(AccountErasureJournalStage.Started, fixture.ReloadJournal().Find(checkpoint.SubjectKeySha256)?.Stage);
        Assert.False(File.Exists(fixture.Community.StoragePath + ".account-erasure-recovery"));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(fixture.PendingFencePath));
        using (var cold = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance))
        {
            Assert.Throws<HubRequestAuthException>(() => new AccountService(cold).EnsureUser("subject-pending"));
            Assert.NotNull(new AccountService(cold).EnsureUser("unrelated-subject"));
        }
        byte[] journal = File.ReadAllBytes(fixture.Journal.StoragePath);
        if (corrupt) File.WriteAllText(fixture.Community.StoragePath, "{");
        else File.Delete(fixture.Community.StoragePath);

        for (int attempt = 0; attempt < 2; attempt++)
            Assert.Throws<InvalidOperationException>(() =>
            {
                using var cold = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
                new AccountService(cold).EnsureUser("subject-pending");
            });

        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(fixture.PendingFencePath));
        Assert.Equal(journal, File.ReadAllBytes(fixture.Journal.StoragePath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(fixture.Community.StoragePath)!, "community.json.corrupt-*"));
        if (corrupt) Assert.Equal("{", File.ReadAllText(fixture.Community.StoragePath));
        else Assert.False(File.Exists(fixture.Community.StoragePath));
    }

    [Fact]
    public async Task Loading_an_existing_pending_checkpoint_backfills_independent_fence_evidence()
    {
        using Fixture fixture = new();
        CommunityAccountErasureCheckpoint checkpoint = await fixture.PrepareOtherPendingFence();
        byte[] snapshot = File.ReadAllBytes(fixture.Community.StoragePath);
        // A snapshot from an older writer can have fences without the sentinel.
        File.Delete(fixture.PendingFencePath);

        using var cold = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);

        Assert.Equal(checkpoint.OperationId, Assert.Single(cold.AccountErasureCheckpoints.Values).OperationId);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(fixture.PendingFencePath));
        Assert.Equal(snapshot, File.ReadAllBytes(cold.StoragePath));
        Assert.Throws<HubRequestAuthException>(() => new AccountService(cold).EnsureUser("subject-pending"));
        File.Delete(cold.StoragePath);
        Assert.Throws<InvalidOperationException>(() => new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Cold_cleanup_recovery_reconciles_pending_evidence_for_both_exact_states(bool committed, bool otherFence)
    {
        using Fixture fixture = new();
        CommunityAccountErasureCheckpoint? other = otherFence ? await fixture.PrepareOtherPendingFence() : null;
        string recoveryPath = fixture.Community.StoragePath + ".account-erasure-recovery";
        byte[] recovery = [];
        int commits = 0;
        fixture.Community.AccountErasurePersistenceFaultInjector = () =>
        {
            if (++commits != 2) return;
            using (var marker = new FileStream(recoveryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                recovery = new byte[marker.Length];
                marker.ReadExactly(recovery);
            }
            if (committed) fixture.Community.PersistLocked();
            throw new IOException("Cleanup interrupted");
        };
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { identityCalls++; return IdentitySuccess(); });
        var hosted = new RecordingHostedBuildEraser();
        if (committed)
            await Assert.ThrowsAsync<AggregateException>(() => fixture.CreateService(identity, hosted).EraseAsync("subject-delete", CancellationToken.None));
        else
            await Assert.ThrowsAsync<IOException>(() => fixture.CreateService(identity, hosted).EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(65, recovery.Length);
        Assert.Equal(1, identityCalls);
        byte[] snapshot = File.ReadAllBytes(fixture.Community.StoragePath);
        byte[] journal = File.ReadAllBytes(fixture.Journal.StoragePath);
        // Model a stopped writer's complete marker, including older snapshots
        // without evidence and a final release interrupted before sentinel removal.
        File.WriteAllBytes(recoveryPath, recovery);
        int pendingCount = (otherFence ? 1 : 0) + (committed ? 0 : 1);
        if (pendingCount > 0) File.Delete(fixture.PendingFencePath);
        else File.WriteAllBytes(fixture.PendingFencePath, [1]);

        using var cold = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);

        Assert.Equal(pendingCount, cold.AccountErasureCheckpoints.Count);
        Assert.False(File.Exists(recoveryPath));
        Assert.Equal(snapshot, File.ReadAllBytes(cold.StoragePath));
        Assert.Equal(journal, File.ReadAllBytes(fixture.Journal.StoragePath));
        if (other is not null)
        {
            Assert.Contains(other.OperationId, cold.AccountErasureCheckpoints.Keys);
            Assert.Throws<HubRequestAuthException>(() => new AccountService(cold).EnsureUser("subject-pending"));
        }
        if (!committed)
            Assert.Throws<HubRequestAuthException>(() => new AccountService(cold).EnsureUser("subject-delete"));
        Assert.Equal(pendingCount > 0, File.Exists(fixture.PendingFencePath));
        File.Delete(cold.StoragePath);
        if (pendingCount > 0)
        {
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(fixture.PendingFencePath));
            Assert.Throws<InvalidOperationException>(() => new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance));
        }
        else
        {
            using var fresh = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
            Assert.NotNull(new AccountService(fresh).EnsureUser("subject-delete"));
        }
        Assert.Equal(1, identityCalls);
        Assert.Equal(1, hosted.Calls);
    }

    [Theory]
    [InlineData("intact")]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("corrupt")]
    public async Task Failed_community_commit_rolls_back_checkpoint_and_does_not_confirm_a_delete(string baseline)
    {
        using Fixture fixture = new();
        CommunityAccountErasureCheckpoint otherPending = await fixture.PrepareOtherPendingFence();
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(fixture.PendingFencePath));
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        byte[] durableBaseline = File.ReadAllBytes(fixture.Community.StoragePath);
        int identityCalls = 0;
        var hosted = new RecordingHostedBuildEraser();
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { identityCalls++; return IdentitySuccess(); });
        fixture.Community.AccountErasurePersistenceFaultInjector = () =>
        {
            if (baseline == "missing") File.Delete(fixture.Community.StoragePath);
            if (baseline == "unreadable")
            {
                File.Delete(fixture.Community.StoragePath);
                // A directory cannot be read as a snapshot even by privileged test runners.
                Directory.CreateDirectory(fixture.Community.StoragePath);
            }
            if (baseline == "corrupt") File.WriteAllText(fixture.Community.StoragePath, "{");
            throw new IOException("Community commit failed");
        };
        if (baseline == "unreadable")
        {
            AggregateException failure = await Assert.ThrowsAsync<AggregateException>(() => fixture.CreateService(identity, hosted)
                .EraseAsync("subject-delete", CancellationToken.None));
            Assert.Equal(2, failure.InnerExceptions.Count);
            Assert.Equal("Community commit failed", Assert.IsType<IOException>(failure.InnerExceptions[0]).Message);
            AssertAccountLifetime(original, fixture.Community.UsersById[original.UserId]);
            CommunityAccountErasureCheckpoint restored = Assert.Single(fixture.Community.AccountErasureCheckpoints.Values);
            Assert.Equal(otherPending.OperationId, restored.OperationId);
            Assert.Equal(otherPending.SubjectFenceKeys.ToArray(), restored.SubjectFenceKeys.ToArray());
            PendingIdentityAccountErasure uncommittedFailure = Assert.Single(
                fixture.Journal.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddMinutes(2)),
                item => item.Entry.OperationId != otherPending.OperationId);
            Assert.Equal(AccountErasureJournalStage.Started, uncommittedFailure.Entry.Stage);
            Assert.DoesNotContain(uncommittedFailure.Entry.Components, component => component.Component == "community");
            Assert.Null(uncommittedFailure.Entry.IdentityAttemptedAtUtc);
            Assert.Throws<InvalidOperationException>(() => fixture.Community.Enter());
            Assert.Throws<InvalidOperationException>(() => new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance));
            // Removing the obstruction alone must not turn a failed rollback into
            // optional empty startup and drop the unrelated deletion fence.
            Directory.Delete(fixture.Community.StoragePath);
            Assert.Throws<InvalidOperationException>(() => new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance));
            Assert.Equal(0, identityCalls);
            return;
        }

        await Assert.ThrowsAsync<IOException>(() => fixture.CreateService(identity, hosted).EraseAsync("subject-delete", CancellationToken.None));
        // This reload must precede every repair/retry write by the original store.
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(fixture.PendingFencePath));
        using (var immediate = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance))
        {
            var accounts = new AccountService(immediate);
            AssertAccountLifetime(original, accounts.GetBySubject("subject-delete"));
            Assert.Equal(otherPending.OperationId, Assert.Single(immediate.AccountErasureCheckpoints.Values).OperationId);
            Assert.Equal(StatusCodes.Status409Conflict, Assert.Throws<HubRequestAuthException>(() =>
                accounts.EnsureUser("subject-pending")).StatusCode);
            Assert.Equal(durableBaseline, File.ReadAllBytes(immediate.StoragePath));
        }
        AssertAccountLifetime(original, fixture.Accounts.GetBySubject("subject-delete"));
        Assert.Equal(otherPending.OperationId, Assert.Single(fixture.Community.AccountErasureCheckpoints.Values).OperationId);
        PendingIdentityAccountErasure uncommitted = Assert.Single(fixture.Journal.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddMinutes(2)),
            item => item.Entry.OperationId != otherPending.OperationId);
        HubRequestAuthException rejected = await Assert.ThrowsAsync<HubRequestAuthException>(() => fixture.CreateService(identity, hosted)
            .RecoverPendingIdentityAsync(uncommitted, CancellationToken.None));
        Assert.Contains("intent alone", rejected.Message, StringComparison.Ordinal);
        Assert.Equal(AccountErasureJournalStage.Started, fixture.Journal.Find(uncommitted.Entry.SubjectKeySha256)?.Stage);
        Assert.Equal(0, identityCalls);
        // The restored baseline also remains usable for subsequent ordinary writes.
        fixture.Community.AccountErasurePersistenceFaultInjector = null;
        using (fixture.Community.Enter()) fixture.Community.PersistLocked();
        using var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        Assert.Equal(otherPending.OperationId, Assert.Single(community.AccountErasureCheckpoints.Values).OperationId);
        AssertAccountLifetime(original, new AccountService(community).EnsureUser("subject-delete"));
        Assert.Equal(0, identityCalls);
        var journal = fixture.ReloadJournal();
        var restarted = fixture.CreateService(identity, hosted, journal: journal, community: community);
        PendingIdentityAccountErasure prepared = Assert.Single(journal.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddHours(1)),
            item => item.Entry.OperationId != otherPending.OperationId);
        HubRequestAuthException recovery = await Assert.ThrowsAsync<HubRequestAuthException>(() => restarted.RecoverPendingIdentityAsync(prepared, CancellationToken.None));
        Assert.Contains("intent alone", recovery.Message, StringComparison.Ordinal);
        Assert.Null(journal.Find(prepared.Entry.SubjectKeySha256)?.IdentityReconciliationRequiredAtUtc);
        Assert.Equal(0, identityCalls);
        Assert.Equal(1, hosted.Calls);
        AssertAccountLifetime(original, new AccountService(community).GetBySubject("subject-delete"));
        CurrentAccountErasureResponse result = await restarted.EraseAsync("subject-delete", CancellationToken.None);
        Assert.True(result.Erased);
        Assert.Equal(1, hosted.Calls);
        Assert.Equal(1, identityCalls);
        using var completed = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        Assert.Null(new AccountService(completed).GetBySubject("subject-delete"));
        Assert.Equal(otherPending.OperationId, Assert.Single(completed.AccountErasureCheckpoints.Values).OperationId);
        Assert.Throws<HubRequestAuthException>(() => new AccountService(completed).EnsureUser("subject-pending"));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(fixture.PendingFencePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_reconciliation_preserves_an_imported_replacement_even_with_reused_ids(bool reuseIds)
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        int identityCalls = 0;
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { identityCalls++; return IdentitySuccess(); });
        fixture.FailLocalConfirmation(failPendingTransition: false);
        await Assert.ThrowsAsync<IOException>(() => fixture.CreateService(identity, hosted, auxiliary).EraseAsync("subject-delete", CancellationToken.None));
        // Model a restored/replaced lifetime, rather than bypassing the fence
        // through a normal account creation API.
        HubUserDto replacement = original with
        {
            UserId = reuseIds ? original.UserId : "usr-replacement",
            AccountIncarnationId = Guid.NewGuid().ToString("N"),
            DisplayName = "Replacement"
        };
        using (fixture.Community.Enter())
        {
            fixture.Community.UsersById.Add(replacement.UserId, replacement);
            fixture.Community.UserIdBySubjectId[replacement.SubjectId] = replacement.UserId;
            fixture.Community.PersistLocked();
        }
        byte[] before = File.ReadAllBytes(fixture.Journal.StoragePath);
        byte[] communityBefore = File.ReadAllBytes(fixture.Community.StoragePath);
        using var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        await Assert.ThrowsAsync<HubRequestAuthException>(() => fixture.CreateService(identity, hosted, auxiliary, fixture.ReloadJournal(), community)
            .EraseAsync("subject-delete", CancellationToken.None));
        AssertAccountLifetime(replacement, new AccountService(community).GetBySubject("subject-delete"));
        Assert.Equal(before, File.ReadAllBytes(fixture.Journal.StoragePath));
        Assert.Equal(communityBefore, File.ReadAllBytes(community.StoragePath));
        Assert.Equal(0, identityCalls);
        Assert.Equal(1, hosted.Calls);
        Assert.Equal(1, auxiliary.EraseCalls);
    }

    [Fact]
    public async Task Completed_identity_receipt_allows_only_fence_cleanup_after_release_write_failure()
    {
        using Fixture fixture = new();
        int commits = 0;
        fixture.Community.AccountErasurePersistenceFaultInjector = () =>
        {
            if (++commits == 2) throw new IOException("Fence release failed");
        };
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { identityCalls++; return IdentitySuccess(); });
        var hosted = new RecordingHostedBuildEraser();
        await Assert.ThrowsAsync<IOException>(() => fixture.CreateService(identity, hosted).EraseAsync("subject-delete", CancellationToken.None));
        CommunityAccountErasureCheckpoint checkpoint = Assert.Single(fixture.Community.AccountErasureCheckpoints.Values);
        AccountErasureJournalEntry completed = fixture.ReloadJournal().Find(checkpoint.SubjectKeySha256)!;
        Assert.Equal(AccountErasureJournalStage.Completed, completed.Stage);
        using var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        Assert.Throws<HubRequestAuthException>(() => new AccountService(community).EnsureUser("subject-delete"));
        await Assert.ThrowsAsync<HubRequestAuthException>(() => fixture.CreateService(identity, hosted, journal: fixture.ReloadJournal(), community: community)
            .EraseAsync("subject-delete", CancellationToken.None));
        Assert.Empty(community.AccountErasureCheckpoints);
        Assert.NotNull(new AccountService(community).EnsureUser("subject-delete"));
        Assert.Equal(completed.ReceiptSha256, fixture.ReloadJournal().Find(checkpoint.SubjectKeySha256)?.ReceiptSha256);
        Assert.Equal(1, identityCalls);
        Assert.Equal(1, hosted.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Completed_cleanup_survives_restart_and_failed_writes_before_pruning(bool failAcknowledgment, bool replacement)
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        int commits = 0;
        fixture.Community.AccountErasurePersistenceFaultInjector = () =>
        {
            if (++commits == 2) throw new IOException("Fence release failed");
        };
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { identityCalls++; return IdentitySuccess(); });
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        await Assert.ThrowsAsync<IOException>(() => fixture.CreateService(identity, hosted, auxiliary)
            .EraseAsync("subject-delete", CancellationToken.None));
        CommunityAccountErasureCheckpoint checkpoint = Assert.Single(fixture.Community.AccountErasureCheckpoints.Values);
        AccountErasureJournalEntry completed = fixture.ReloadJournal().Find(checkpoint.SubjectKeySha256)!;
        Assert.Null(completed.PendingSubjectCiphertext);
        Assert.Null(completed.LocalCleanupCompletedAtUtc);
        var time = new FixedTimeProvider(completed.RetainUntilUtc.AddDays(1));
        HubUserDto restored = original with { AccountIncarnationId = Guid.NewGuid().ToString("N"), DisplayName = "Replacement" };

        using (var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance))
        {
            if (replacement)
            {
                // Import a different lifetime with the original IDs and timestamps.
                using (community.Enter())
                {
                    community.UsersById.Add(restored.UserId, restored);
                    community.UserIdBySubjectId[restored.SubjectId] = restored.UserId;
                    community.PersistLocked();
                }
            }
            var journal = fixture.ReloadJournal();
            if (failAcknowledgment)
                journal.PersistenceFaultInjector = entry =>
                {
                    if (entry.LocalCleanupCompletedAtUtc is not null) throw new IOException("Cleanup acknowledgment failed");
                };
            else
                community.AccountErasurePersistenceFaultInjector = () => throw new IOException("Cleanup commit failed");
            using var worker = new AccountErasureRecoveryWorker(journal,
                fixture.CreateService(identity, hosted, auxiliary, journal, community), time,
                NullLogger<AccountErasureRecoveryWorker>.Instance);

            await worker.RecoverDueAsync(CancellationToken.None);

            AccountErasureJournalEntry retained = fixture.ReloadJournal().Find(checkpoint.SubjectKeySha256)!;
            Assert.NotNull(retained);
            Assert.Equal(completed.ReceiptSha256, retained.ReceiptSha256);
            Assert.Null(retained.LocalCleanupCompletedAtUtc);
            Assert.DoesNotContain("subject-delete", File.ReadAllText(journal.StoragePath), StringComparison.Ordinal);
            Assert.DoesNotContain("delete@example.invalid", File.ReadAllText(journal.StoragePath), StringComparison.Ordinal);
            Assert.Equal(failAcknowledgment ? 0 : 1, community.AccountErasureCheckpoints.Count);
            Assert.Equal(!failAcknowledgment, File.Exists(fixture.PendingFencePath));
            Assert.Equal(0, journal.PruneExpired(time.GetUtcNow()));
            if (replacement) AssertAccountLifetime(restored, new AccountService(community).GetBySubject(restored.SubjectId));
            if (!failAcknowledgment)
                Assert.Throws<HubRequestAuthException>(() => new AccountService(community).EnsureUser("subject-delete"));
        }

        // A second cold start can finish either half of the local-only cleanup.
        using var reloaded = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        var recoveredJournal = fixture.ReloadJournal();
        using var recoveredWorker = new AccountErasureRecoveryWorker(recoveredJournal,
            fixture.CreateService(identity, hosted, auxiliary, recoveredJournal, reloaded), time,
            NullLogger<AccountErasureRecoveryWorker>.Instance);
        await recoveredWorker.RecoverDueAsync(CancellationToken.None);
        Assert.Empty(reloaded.AccountErasureCheckpoints);
        Assert.False(File.Exists(fixture.PendingFencePath));
        Assert.Null(fixture.ReloadJournal().Find(checkpoint.SubjectKeySha256));
        using var durable = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        Assert.Empty(durable.AccountErasureCheckpoints);
        if (replacement) AssertAccountLifetime(restored, new AccountService(durable).EnsureUser("subject-delete"));
        else Assert.NotEqual(original.AccountIncarnationId, new AccountService(durable).EnsureUser("subject-delete").AccountIncarnationId);
        Assert.Equal(1, identityCalls);
        Assert.Equal(1, hosted.Calls);
        Assert.Equal(1, auxiliary.EraseCalls);
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("subject")]
    [InlineData("user")]
    [InlineData("incarnation")]
    [InlineData("receipt")]
    public async Task Completed_cleanup_retains_evidence_when_local_checkpoint_binding_disagrees(string mismatch)
    {
        using Fixture fixture = new();
        int commits = 0;
        fixture.Community.AccountErasurePersistenceFaultInjector = () =>
        {
            if (++commits == 2) throw new IOException("Fence release failed");
        };
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { identityCalls++; return IdentitySuccess(); });
        var hosted = new RecordingHostedBuildEraser();
        await Assert.ThrowsAsync<IOException>(() => fixture.CreateService(identity, hosted).EraseAsync("subject-delete", CancellationToken.None));
        CommunityAccountErasureCheckpoint original = Assert.Single(fixture.Community.AccountErasureCheckpoints.Values);
        CommunityAccountErasureCheckpoint damaged = mismatch switch
        {
            "operation" => original with { OperationId = Guid.NewGuid().ToString("N") },
            "subject" => original with { SubjectKeySha256 = new string('1', 64) },
            "user" => original with { UserKeySha256 = new string('2', 64) },
            "incarnation" => original with { AccountIncarnationKeySha256 = new string('3', 64) },
            _ => original with { Component = original.Component with { ReceiptSha256 = new string('4', 64) } }
        };
        using (fixture.Community.Enter())
        {
            fixture.Community.AccountErasureCheckpoints.Clear();
            fixture.Community.AccountErasureCheckpoints.Add(damaged.OperationId, damaged);
            fixture.Community.PersistLocked();
        }
        using var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        var journal = fixture.ReloadJournal();
        AccountErasureJournalEntry completed = Assert.Single(journal.GetCompletedAwaitingLocalCleanup());
        byte[] before = File.ReadAllBytes(journal.StoragePath);
        byte[] communityBefore = File.ReadAllBytes(community.StoragePath);
        using var worker = new AccountErasureRecoveryWorker(journal,
            fixture.CreateService(identity, hosted, journal: journal, community: community),
            new FixedTimeProvider(completed.RetainUntilUtc.AddDays(1)), NullLogger<AccountErasureRecoveryWorker>.Instance);
        await worker.RecoverDueAsync(CancellationToken.None);
        Assert.Equal(before, File.ReadAllBytes(journal.StoragePath));
        Assert.Equal(communityBefore, File.ReadAllBytes(community.StoragePath));
        Assert.Single(community.AccountErasureCheckpoints);
        Assert.Throws<HubRequestAuthException>(() => new AccountService(community).EnsureUser("subject-delete"));
        Assert.Equal(1, identityCalls);
        Assert.Equal(1, hosted.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_completed_cleanup_never_releases_an_unbound_checkpoint(bool checkpointRemains)
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        int commits = 0;
        fixture.Community.AccountErasurePersistenceFaultInjector = () =>
        {
            if (checkpointRemains && ++commits == 2) throw new IOException("Fence release failed");
        };
        int calls = 0;
        var hosted = new RecordingHostedBuildEraser();
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { calls++; return IdentitySuccess(); });
        var service = fixture.CreateService(identity, hosted);
        if (checkpointRemains)
            await Assert.ThrowsAsync<IOException>(() => service.EraseAsync("subject-delete", CancellationToken.None));
        else
            await service.EraseAsync("subject-delete", CancellationToken.None);
        HubUserDto? replacement = checkpointRemains ? null : fixture.Recreate(original, reuseIds: true);
        AccountErasureLegacyJournal.Write(fixture.Journal.StoragePath, fixture.Configuration["CHUMMER_ACCOUNT_ERASURE_RECEIPT_HMAC_KEY"]!);
        using var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        var journal = fixture.ReloadJournal();
        AccountErasureJournalEntry legacy = Assert.Single(journal.GetCompletedAwaitingLocalCleanup());
        Assert.Null(legacy.OperationId);
        Assert.Null(legacy.AccountIncarnationKeySha256);
        byte[] before = File.ReadAllBytes(community.StoragePath);
        using var worker = new AccountErasureRecoveryWorker(journal,
            fixture.CreateService(identity, hosted, journal: journal, community: community),
            new FixedTimeProvider(legacy.RetainUntilUtc.AddDays(1)), NullLogger<AccountErasureRecoveryWorker>.Instance);
        await worker.RecoverDueAsync(CancellationToken.None);
        Assert.Equal(before, File.ReadAllBytes(community.StoragePath));
        if (checkpointRemains)
        {
            Assert.Null(fixture.ReloadJournal().Find(legacy.SubjectKeySha256)?.LocalCleanupCompletedAtUtc);
            Assert.Single(journal.GetCompletedAwaitingLocalCleanup());
            Assert.Single(community.AccountErasureCheckpoints);
        }
        else
        {
            Assert.Null(fixture.ReloadJournal().Find(legacy.SubjectKeySha256));
            AssertAccountLifetime(replacement!, new AccountService(community).GetBySubject("subject-delete"));
        }
        Assert.Equal(1, calls);
        Assert.Equal(1, hosted.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("operation")]
    [InlineData("incarnation")]
    public async Task Missing_or_mismatched_checkpoint_cannot_authorize_local_reconciliation(string damage)
    {
        using Fixture fixture = new();
        int calls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { calls++; return IdentitySuccess(); });
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        fixture.FailLocalConfirmation(failPendingTransition: false);
        await Assert.ThrowsAsync<IOException>(() => fixture.CreateService(identity, hosted, auxiliary).EraseAsync("subject-delete", CancellationToken.None));
        CommunityAccountErasureCheckpoint original = Assert.Single(fixture.Community.AccountErasureCheckpoints.Values);
        using (fixture.Community.Enter())
        {
            fixture.Community.AccountErasureCheckpoints.Clear();
            if (damage != "missing")
            {
                CommunityAccountErasureCheckpoint changed = damage == "operation"
                    ? original with { OperationId = Guid.NewGuid().ToString("N") }
                    : original with { AccountIncarnationKeySha256 = new string('0', 64) };
                fixture.Community.AccountErasureCheckpoints.Add(changed.OperationId, changed);
            }
            fixture.Community.PersistLocked();
        }
        byte[] before = File.ReadAllBytes(fixture.Journal.StoragePath);
        using var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        await Assert.ThrowsAsync<HubRequestAuthException>(() => fixture.CreateService(identity, hosted, auxiliary, fixture.ReloadJournal(), community)
            .EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(before, File.ReadAllBytes(fixture.Journal.StoragePath));
        Assert.Equal(0, calls);
        Assert.Equal(1, hosted.Calls);
        Assert.Equal(1, auxiliary.EraseCalls);
    }

    [Fact]
    public async Task Failed_identity_completion_write_retains_no_replay_fence_and_records_uncertainty()
    {
        using Fixture fixture = new();
        int identityCalls = 0;
        HubIdentityClient identity = fixture.CreateIdentityClient(_ => { identityCalls++; return IdentitySuccess(); });
        var hosted = new RecordingHostedBuildEraser();
        fixture.Journal.PersistenceFaultInjector = entry =>
        {
            if (entry.Stage == AccountErasureJournalStage.Completed) throw new IOException("Completion write failed");
        };
        await Assert.ThrowsAsync<IOException>(() => fixture.CreateService(identity, hosted).EraseAsync("subject-delete", CancellationToken.None));
        var journal = fixture.ReloadJournal();
        PendingIdentityAccountErasure pending = Assert.Single(journal.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddMinutes(2)));
        Assert.NotNull(pending.Entry.IdentityAttemptedAtUtc);
        Assert.NotNull(pending.Entry.IdentityReconciliationRequiredAtUtc);
        Assert.Equal(AccountErasureJournalStage.IdentityPending, pending.Entry.Stage);
        using var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        Assert.Throws<HubRequestAuthException>(() => new AccountService(community).UpsertProfile(new UpsertHubUserProfileRequest("subject-delete", "Replacement")));
        var restarted = fixture.CreateService(identity, hosted, journal: journal, community: community);
        await Assert.ThrowsAsync<HubRequestAuthException>(() => restarted.RecoverPendingIdentityAsync(pending, CancellationToken.None));
        await Assert.ThrowsAsync<HubRequestAuthException>(() => restarted.EraseAsync("subject-delete", CancellationToken.None));
        Assert.Equal(1, identityCalls);
        Assert.Equal(1, hosted.Calls);
        Assert.Single(community.AccountErasureCheckpoints);
    }

    [Fact]
    public async Task Pending_fence_covers_linked_principals_and_fails_closed_when_its_key_changes()
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        using (fixture.Community.Enter())
        {
            fixture.Community.UsersById[original.UserId] = original with { LinkedPrincipals = [original.SubjectId, "linked-subject"] };
            fixture.Community.UserIdBySubjectId["linked-subject"] = original.UserId;
            fixture.Community.PersistLocked();
        }
        await Assert.ThrowsAsync<HubRequestAuthException>(() => fixture.CreateService(
            fixture.CreateIdentityClient(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))
            .EraseAsync("subject-delete", CancellationToken.None));
        using var community = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
        var accounts = new AccountService(community);
        Assert.Throws<HubRequestAuthException>(() => accounts.EnsureUser("LINKED-SUBJECT"));
        Assert.Throws<HubRequestAuthException>(() => accounts.UpsertProfile(new UpsertHubUserProfileRequest("linked-subject", "Replacement")));
        string before = File.ReadAllText(community.StoragePath);
        Assert.DoesNotContain("linked-subject", before, StringComparison.Ordinal);
        fixture.Configuration["CHUMMER_ACCOUNT_ERASURE_RECEIPT_HMAC_KEY"] = Convert.ToBase64String(Enumerable.Repeat((byte)0x3c, 32).ToArray());
        Assert.Throws<InvalidOperationException>(() => accounts.EnsureUser("subject-delete"));
        Assert.Equal(before, File.ReadAllText(community.StoragePath));
    }

    private static HttpResponseMessage IdentitySuccess()
        => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new IdentitySubjectErasureResponse(
                true, new string('c', 64), 1, 0, DateTimeOffset.UtcNow))
        };

    private static void AssertAccountLifetime(HubUserDto expected, HubUserDto? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.UserId, actual.UserId);
        Assert.Equal(expected.SubjectId, actual.SubjectId);
        Assert.Equal(expected.AccountIncarnationId, actual.AccountIncarnationId);
        Assert.Equal(expected.DisplayName, actual.DisplayName);
        Assert.Equal(expected.CreatedAtUtc, actual.CreatedAtUtc);
        Assert.Equal(expected.UpdatedAtUtc, actual.UpdatedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bound_started_operation_resumes_without_repeating_a_receipted_hosted_delete(bool hostedCompleted)
    {
        using Fixture fixture = new();
        AccountErasureJournalEntry entry = fixture.BeginForCurrentAccount();
        if (hostedCompleted)
        {
            fixture.Journal.MarkExternalAttempt(entry.SubjectKeySha256, entry.OperationId!, false, DateTimeOffset.UtcNow);
            fixture.Journal.RecordComponent(entry.SubjectKeySha256,
                new AccountErasureComponentReceipt("hosted_build_workspaces", true, 7, new string('a', 64)),
                DateTimeOffset.UtcNow, entry.OperationId);
        }
        fixture.Accounts.UpsertProfile(new UpsertHubUserProfileRequest("subject-delete", "Updated"));
        int identityCalls = 0;
        var hosted = new RecordingHostedBuildEraser();
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return IdentitySuccess();
        }), hosted, journal: fixture.ReloadJournal());

        CurrentAccountErasureResponse result = await service.EraseAsync("subject-delete", CancellationToken.None);

        Assert.True(result.Erased);
        Assert.Equal(1, identityCalls);
        Assert.Equal(hostedCompleted ? 0 : 1, hosted.Calls);
        Assert.Equal(hostedCompleted ? 7 : 3, Assert.Single(result.Components, component => component.Component == "hosted_build_workspaces").RecordsRemoved);
        Assert.Equal(entry.OperationId, fixture.ReloadJournal().Find(entry.SubjectKeySha256)?.OperationId);
        Assert.Empty(fixture.Community.UsersById);
        Assert.Empty(fixture.Support.CasesById);
    }

    [Fact]
    public async Task Missing_current_account_does_not_create_an_unbound_erasure_or_delete_by_email()
    {
        using Fixture fixture = new();
        new CommunityAccountErasureService(fixture.Community).Erase("subject-delete");
        HubUserDto keeper = fixture.Accounts.EnsureUser("different-subject", "Keeper", "delete@example.invalid");
        int identityCalls = 0;
        var hosted = new RecordingHostedBuildEraser();
        var auxiliary = new EmptyAuxiliaryEraser();
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ =>
        {
            identityCalls++;
            return IdentitySuccess();
        }), hosted, auxiliary);

        HubRequestAuthException conflict = await Assert.ThrowsAsync<HubRequestAuthException>(
            () => service.EraseAsync("subject-delete", CancellationToken.None));

        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.False(File.Exists(fixture.Journal.StoragePath));
        Assert.Equal(keeper, fixture.Accounts.GetBySubject("different-subject"));
        Assert.Single(fixture.Support.CasesById);
        Assert.Equal(0, hosted.Calls);
        Assert.Equal(0, auxiliary.EraseCalls);
        Assert.Equal(0, identityCalls);
    }

    [Fact]
    public async Task First_erasure_of_a_legacy_account_persists_its_binding_before_hosted_dispatch()
    {
        using Fixture fixture = new();
        HubUserDto original = fixture.Accounts.GetBySubject("subject-delete")!;
        fixture.Community.UsersById[original.UserId] = original with { AccountIncarnationId = null };
        fixture.Community.PersistLocked();
        var hosted = new RecordingHostedBuildEraser
        {
            OnErase = () =>
            {
                var reloaded = new CommunityStore(fixture.Configuration, NullLogger<CommunityStore>.Instance);
                HubUserDto? durable = new AccountService(reloaded).GetBySubject("subject-delete");
                Assert.False(string.IsNullOrWhiteSpace(durable?.AccountIncarnationId));
                Assert.Equal(original.UserId, durable?.UserId);
            }
        };
        AccountErasureService service = fixture.CreateService(fixture.CreateIdentityClient(_ => IdentitySuccess()), hosted);

        CurrentAccountErasureResponse result = await service.EraseAsync("subject-delete", CancellationToken.None);

        Assert.True(result.Erased);
        Assert.Equal(1, hosted.Calls);
        Assert.NotNull(fixture.Journal.Find(result.SubjectKeySha256)?.AccountIncarnationKeySha256);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly IDataProtectionProvider _dataProtection = new EphemeralDataProtectionProvider();
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "chummer-account-erasure-tests",
            Guid.NewGuid().ToString("N"));

        public Fixture(TeableRevisionStoreTests.Remote? primary = null)
        {
            Directory.CreateDirectory(_directory);
            Configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CHUMMER_COMMUNITY_STORE_PATH"] = Path.Combine(_directory, "community.json"),
                    ["CHUMMER_COMMUNITY_STORAGE_PROVIDER"] = primary is null ? "local" : "teable",
                    ["CHUMMER_SUPPORT_STORE_PATH"] = Path.Combine(_directory, "support.json"),
                    ["CHUMMER_ACCOUNT_ERASURE_JOURNAL_PATH"] = Path.Combine(_directory, "account-erasure-journal.json"),
                    ["IDENTITY_SERVICE_BASE_URL"] = "https://identity.test",
                    ["IDENTITY_ADMIN_KEY"] = "identity-admin",
                    ["CHUMMER_ACCOUNT_ERASURE_RECEIPT_HMAC_KEY"] = Convert.ToBase64String(Enumerable.Repeat((byte)0x5a, 32).ToArray())
                })
                .Build();
            Community = new CommunityStore(Configuration, NullLogger<CommunityStore>.Instance, primary?.Store());
            Support = new SupportStore(Configuration, NullLogger<SupportStore>.Instance);
            Accounts = new AccountService(Community);
            Journal = new AccountErasureJournalStore(
                Configuration,
                _dataProtection,
                NullLogger<AccountErasureJournalStore>.Instance);
            HubUserDto user = Accounts.EnsureUser("subject-delete", "Delete Me", "delete@example.invalid");
            Support.CasesById["case-delete"] = new SupportCaseProjection(
                "case-delete", "cluster-delete", "account", "open", "Private request", "Private summary",
                "Private detail", "chummer6-hub", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                "account", ReporterUserId: user.UserId, ReporterSubjectId: user.SubjectId);
            Support.CaseIdByClusterKey["cluster-delete"] = "case-delete";
            Support.PersistLocked();
        }

        public IConfiguration Configuration { get; }
        public CommunityStore Community { get; }
        public SupportStore Support { get; }
        public AccountService Accounts { get; }
        public AccountErasureJournalStore Journal { get; }
        public string PendingFencePath => Community.StoragePath + ".account-erasure-pending";

        public AccountErasureJournalStore ReloadJournal()
            => new(Configuration, _dataProtection, NullLogger<AccountErasureJournalStore>.Instance);

        public AccountErasureService CreateService(
            HubIdentityClient identity,
            IHostedBuildAccountErasureClient? hosted = null,
            IAccountAuxiliaryDataErasureService? auxiliary = null,
            AccountErasureJournalStore? journal = null,
            CommunityStore? community = null)
            => new(community is null ? Accounts : new AccountService(community),
                new CommunityAccountErasureService(community ?? Community), Support,
                auxiliary ?? new EmptyAuxiliaryEraser(), hosted ?? new RecordingHostedBuildEraser(),
                identity, journal ?? Journal, Configuration);

        public void FailLocalConfirmation(bool failPendingTransition)
        {
            Journal.PersistenceFaultInjector = entry =>
            {
                if (failPendingTransition ? entry.Stage == AccountErasureJournalStage.IdentityPending
                    : entry.Components.Any(component => component.Component == "community"))
                    throw new IOException("Local journal confirmation failed");
            };
        }

        public async Task<CommunityAccountErasureCheckpoint> PrepareOtherPendingFence()
        {
            Accounts.EnsureUser("subject-pending", "Pending", "pending@example.invalid");
            FailLocalConfirmation(failPendingTransition: false);
            try
            {
                var hosted = new RecordingHostedBuildEraser { ExpectedSubject = "subject-pending" };
                await Assert.ThrowsAsync<IOException>(() => CreateService(CreateIdentityClient(_ => IdentitySuccess()), hosted)
                    .EraseAsync("subject-pending", CancellationToken.None));
                Assert.Equal(1, hosted.Calls);
            }
            finally { Journal.PersistenceFaultInjector = null; }
            return Assert.Single(Community.AccountErasureCheckpoints.Values);
        }

        public AccountErasureJournalEntry BeginForCurrentAccount(DateTimeOffset? startedAt = null)
        {
            HubUserDto user = Accounts.GetBySubject("subject-delete")!;
            string Hash(params string[] parts) => Convert.ToHexString(HMACSHA256.HashData(
                Convert.FromBase64String(Configuration["CHUMMER_ACCOUNT_ERASURE_RECEIPT_HMAC_KEY"]!),
                Encoding.UTF8.GetBytes("chummer.account-erasure.v1\0" + string.Join('\0', parts)))).ToLowerInvariant();
            return Journal.Begin(Hash("subject", user.SubjectId), Hash("user", user.UserId),
                startedAt ?? DateTimeOffset.UtcNow, Hash("account-incarnation", user.UserId, user.AccountIncarnationId!));
        }

        public PendingIdentityAccountErasure PreparePendingIdentity()
        {
            HubUserDto account = Accounts.GetBySubject("subject-delete")!;
            AccountErasureJournalEntry entry = BeginForCurrentAccount();
            Journal.MarkExternalAttempt(entry.SubjectKeySha256, entry.OperationId!, false, DateTimeOffset.UtcNow);
            Support.EraseReporter(account.UserId, account.SubjectId);
            new CommunityAccountErasureService(Community).Erase("subject-delete");
            foreach (string component in new[] { "hosted_build_workspaces", "support", "first_party_auxiliary_stores", "community" })
                Journal.RecordComponent(entry.SubjectKeySha256,
                    new AccountErasureComponentReceipt(component, true, 0, new string('a', 64)),
                    DateTimeOffset.UtcNow, entry.OperationId);
            Journal.MarkIdentityPending(entry.SubjectKeySha256, "subject-delete", DateTimeOffset.UtcNow, entry.OperationId);
            return Assert.Single(Journal.GetPendingIdentityDue(DateTimeOffset.UtcNow.AddMinutes(2)));
        }

        public HubUserDto Recreate(HubUserDto original, bool reuseIds)
        {
            HubUserDto recreated = Accounts.EnsureUser(original.SubjectId, "Recreated", "delete@example.invalid");
            Assert.NotEqual(original.AccountIncarnationId, recreated.AccountIncarnationId);
            if (reuseIds)
            {
                Community.UsersById.Remove(recreated.UserId);
                recreated = recreated with
                {
                    UserId = original.UserId,
                    CreatedAtUtc = original.CreatedAtUtc,
                    UpdatedAtUtc = original.UpdatedAtUtc
                };
                Community.UsersById[recreated.UserId] = recreated;
                Community.UserIdBySubjectId[recreated.SubjectId] = recreated.UserId;
                Community.PersistLocked();
            }
            return recreated;
        }

        public HubIdentityClient CreateIdentityClient(Func<HttpRequestMessage, HttpResponseMessage> response)
            => new(
                new HttpClient(new DelegateHandler(response)),
                Configuration,
                NullLogger<HubIdentityClient>.Instance,
                new HubIdentitySubjectCache());

        public HubIdentityClient CreateAsyncIdentityClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response)
            => new(new HttpClient(new AsyncDelegateHandler(response)), Configuration,
                NullLogger<HubIdentityClient>.Instance, new HubIdentitySubjectCache());

        public void Dispose()
        {
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch
            {
                // Best-effort cleanup for test temp files.
            }
        }
    }

    private sealed class RecordingHostedBuildEraser : IHostedBuildAccountErasureClient
    {
        public string ExpectedSubject { get; init; } = "subject-delete";
        public int Calls { get; private set; }
        public bool Called => Calls > 0;
        public Action? OnErase { get; init; }

        public Task<HostedBuildAccountErasureResult> EraseOwnerWorkspacesAsync(
            string subjectId,
            CancellationToken cancellationToken)
        {
            Assert.Equal(ExpectedSubject, subjectId);
            Calls++;
            OnErase?.Invoke();
            return Task.FromResult(new HostedBuildAccountErasureResult(true, 3, new string('a', 64)));
        }
    }

    private sealed class FailingHostedBuildEraser : IHostedBuildAccountErasureClient
    {
        public int Calls { get; private set; }
        public Task<HostedBuildAccountErasureResult> EraseOwnerWorkspacesAsync(
            string subjectId,
            CancellationToken cancellationToken)
        {
            Calls++;
            throw new HubRequestAuthException(StatusCodes.Status503ServiceUnavailable, "hosted build unavailable");
        }
    }

    private sealed class EmptyAuxiliaryEraser : IAccountAuxiliaryDataErasureService
    {
        public bool Unsupported { get; init; }
        public int EraseCalls { get; private set; }
        public void EnsureAccountErasureSupported()
        {
            if (Unsupported) throw new InvalidOperationException("Synthetic historical erasure is unavailable.");
        }

        public AccountAuxiliaryDataErasureResult Erase(string? userId, string subjectId)
        {
            EraseCalls++;
            EnsureAccountErasureSupported();
            return new(0, new Dictionary<string, int>(StringComparer.Ordinal));
        }
    }

    private sealed class AsyncDelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => response(request, cancellationToken);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(response(request));
    }
}
