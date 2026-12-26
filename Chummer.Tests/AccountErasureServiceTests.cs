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
        fixture.Journal.Complete(pending.Entry.SubjectKeySha256,
            new AccountErasureComponentReceipt("identity", true, 1, new string('d', 64)),
            pending.Entry.StartedAtUtc, new string('e', 64), pending.Entry.OperationId);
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

    private static HttpResponseMessage IdentitySuccess()
        => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new IdentitySubjectErasureResponse(
                true, new string('c', 64), 1, 0, DateTimeOffset.UtcNow))
        };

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

        public AccountErasureJournalStore ReloadJournal()
            => new(Configuration, _dataProtection, NullLogger<AccountErasureJournalStore>.Instance);

        public AccountErasureService CreateService(
            HubIdentityClient identity,
            IHostedBuildAccountErasureClient? hosted = null,
            IAccountAuxiliaryDataErasureService? auxiliary = null,
            AccountErasureJournalStore? journal = null)
            => new(Accounts, new CommunityAccountErasureService(Community), Support,
                auxiliary ?? new EmptyAuxiliaryEraser(), hosted ?? new RecordingHostedBuildEraser(),
                identity, journal ?? Journal, Configuration);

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
        public int Calls { get; private set; }
        public bool Called => Calls > 0;
        public Action? OnErase { get; init; }

        public Task<HostedBuildAccountErasureResult> EraseOwnerWorkspacesAsync(
            string subjectId,
            CancellationToken cancellationToken)
        {
            Assert.Equal("subject-delete", subjectId);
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

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(response(request));
    }
}
