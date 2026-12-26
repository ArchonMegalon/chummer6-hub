using Chummer.Campaign.Contracts;
using Chummer.Run.Api.Services.Community;
using Chummer.Run.Contracts.Community;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chummer.Tests;

public sealed class CommunityAccountErasureTests
{
    private static readonly DateTimeOffset Baseline = new(2026, 8, 12, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Account_incarnation_survives_updates_and_reload_but_changes_on_recreation(bool profileCreation)
    {
        using Fixture fixture = new();
        var accounts = new AccountService(fixture.Store);
        HubUserDto original = profileCreation
            ? accounts.UpsertProfile(new UpsertHubUserProfileRequest("subject-delete", "Original"))
            : accounts.EnsureUser("subject-delete", "Original", "same@example.invalid");
        Assert.False(string.IsNullOrWhiteSpace(original.AccountIncarnationId));
        string json = System.Text.Json.JsonSerializer.Serialize(original, System.Text.Json.JsonSerializerOptions.Web);
        Assert.DoesNotContain("accountIncarnationId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(original.AccountIncarnationId, json, StringComparison.Ordinal);
        Assert.Equal(original.AccountIncarnationId, accounts.EnsureUser("subject-delete", "Updated").AccountIncarnationId);
        Assert.Equal(original.AccountIncarnationId, accounts.UpsertProfile(new UpsertHubUserProfileRequest("subject-delete", "Profile")).AccountIncarnationId);
        Assert.Equal(original.AccountIncarnationId, accounts.UpdateGroupMemberships(original.UserId, []).AccountIncarnationId);
        Assert.Equal(original.AccountIncarnationId, new AccountService(fixture.Reload()).GetBySubject("subject-delete")?.AccountIncarnationId);

        fixture.Service.Erase(original.SubjectId);
        HubUserDto recreated = profileCreation
            ? accounts.UpsertProfile(new UpsertHubUserProfileRequest("subject-delete", "Recreated"))
            : accounts.EnsureUser("subject-delete", "Recreated", "same@example.invalid");
        Assert.NotEqual(original.AccountIncarnationId, recreated.AccountIncarnationId);
        Assert.Equal(recreated.AccountIncarnationId, new AccountService(fixture.Reload()).GetBySubject("subject-delete")?.AccountIncarnationId);
    }

    [Fact]
    public void Legacy_account_is_not_assigned_an_incarnation_on_read_but_new_erasure_persists_one()
    {
        using Fixture fixture = new();
        HubUserDto legacy = User("user-legacy", "subject-legacy", []);
        fixture.Store.UsersById[legacy.UserId] = legacy;
        fixture.Store.UserIdBySubjectId[legacy.SubjectId] = legacy.UserId;
        fixture.Store.PersistLocked();
        Assert.DoesNotContain("accountIncarnationId", File.ReadAllText(fixture.StoragePath), StringComparison.Ordinal);
        var accounts = new AccountService(fixture.Reload());
        Assert.Null(accounts.GetBySubject(legacy.SubjectId)?.AccountIncarnationId);

        HubUserDto initialized = Assert.IsType<HubUserDto>(accounts.GetAccountForNewErasure(legacy.SubjectId));

        Assert.Equal(legacy.UserId, initialized.UserId);
        Assert.Equal(legacy.CreatedAtUtc, initialized.CreatedAtUtc);
        Assert.Equal(legacy.UpdatedAtUtc, initialized.UpdatedAtUtc);
        Assert.False(string.IsNullOrWhiteSpace(initialized.AccountIncarnationId));
        Assert.Equal(initialized.AccountIncarnationId, accounts.GetAccountForNewErasure(legacy.SubjectId)?.AccountIncarnationId);
        Assert.Equal(initialized.AccountIncarnationId, new AccountService(fixture.Reload()).GetBySubject(legacy.SubjectId)?.AccountIncarnationId);
    }

    [Fact]
    public void Erase_removes_owned_and_personal_graph_but_preserves_unrelated_members()
    {
        using Fixture fixture = new();
        HubUserDto erasedUser = User("user-delete", "subject-delete", ["group-owned", "group-shared"]);
        HubUserDto keeper = User("user-keep", "subject-keep", ["group-owned", "group-shared"]);
        fixture.Store.UsersById[erasedUser.UserId] = erasedUser;
        fixture.Store.UsersById[keeper.UserId] = keeper;
        fixture.Store.UserIdBySubjectId[erasedUser.SubjectId] = erasedUser.UserId;
        fixture.Store.UserIdBySubjectId[keeper.SubjectId] = keeper.UserId;
        fixture.Store.GroupsById["group-owned"] = Group(
            "group-owned",
            erasedUser.UserId,
            [Membership("member-owner", "group-owned", erasedUser.UserId), Membership("member-keeper", "group-owned", keeper.UserId)]);
        fixture.Store.GroupsById["group-shared"] = Group(
            "group-shared",
            keeper.UserId,
            [Membership("member-delete", "group-shared", erasedUser.UserId), Membership("member-shared-owner", "group-shared", keeper.UserId)]);
        fixture.Store.LinkedIdentities.Add(new LinkedIdentityDto(
            "link-delete", erasedUser.UserId, "google", "login", "provider-subject", "Email", "verified", "oauth", true,
            Baseline, Baseline, Baseline));
        fixture.Store.UserExperienceByUserId[erasedUser.UserId] = new HubUserExperienceDto(
            erasedUser.UserId, [], false, false, false, null, Baseline);
        fixture.Store.DossiersById["dossier-delete"] = new RunnerDossierProjection(
            "dossier-delete", "Ghost", "Ghost", "active", erasedUser.UserId, null, null, null, null,
            new RuleEnvironmentRef("sr5", "1", "core", "fingerprint", [], [], []), null, [], [], [], Baseline, Baseline);
        fixture.Store.PlaySessionsById["session-delete"] = new PlaySessionBinding(
            "session-delete", "campaign-shared", "run-shared", "group-shared", PlaySessionStatuses.Active, 1,
            erasedUser.UserId, Baseline, Baseline);
        fixture.Store.PlayParticipantsById["participant-delete"] = new PlaySessionParticipant(
            "participant-delete", "session-delete", erasedUser.UserId, PlaySessionRoles.GameMaster,
            PlaySessionParticipantSources.ExplicitParticipant, erasedUser.UserId, PlaySessionStatuses.Active, 1,
            erasedUser.UserId, Baseline, Baseline);
        fixture.Store.PersistLocked();

        CommunityAccountErasureResult result = fixture.Service.Erase(erasedUser.SubjectId);

        Assert.True(result.Erased);
        Assert.Equal(1, result.OwnedGroupsRemoved);
        Assert.Equal(1, result.SharedMembershipsRemoved);
        Assert.Equal(2, result.PlayAuthorizationRecordsRemoved);
        Assert.DoesNotContain(erasedUser.UserId, fixture.Store.UsersById.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(erasedUser.SubjectId, fixture.Store.UserIdBySubjectId.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("group-owned", fixture.Store.GroupsById.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Single(fixture.Store.GroupsById["group-shared"].Memberships);
        Assert.Equal(keeper.UserId, fixture.Store.GroupsById["group-shared"].Memberships[0].UserId);
        Assert.DoesNotContain("group-owned", fixture.Store.UsersById[keeper.UserId].GroupIds, StringComparer.OrdinalIgnoreCase);
        Assert.Empty(fixture.Store.LinkedIdentities);
        Assert.Empty(fixture.Store.DossiersById);
        Assert.Empty(fixture.Store.PlaySessionsById);
        Assert.Empty(fixture.Store.PlayParticipantsById);

        CommunityStore reloaded = fixture.Reload();
        Assert.Single(reloaded.UsersById);
        Assert.Single(reloaded.GroupsById);
        Assert.Single(reloaded.GroupsById["group-shared"].Memberships);

        CommunityAccountErasureResult repeated = fixture.Service.Erase(erasedUser.SubjectId);
        Assert.False(repeated.Erased);
        Assert.Equal(0, repeated.RecordsRemoved);
    }

    [Fact]
    public void Erase_restores_the_validated_snapshot_when_persistence_fails()
    {
        using Fixture fixture = new();
        HubUserDto erasedUser = User("user-delete", "subject-delete", ["group-owned"]);
        fixture.Store.UsersById[erasedUser.UserId] = erasedUser;
        fixture.Store.UserIdBySubjectId[erasedUser.SubjectId] = erasedUser.UserId;
        fixture.Store.GroupsById["group-owned"] = Group(
            "group-owned",
            erasedUser.UserId,
            [Membership("member-owner", "group-owned", erasedUser.UserId)]);
        fixture.Store.AccountErasurePersistenceFaultInjector =
            () => throw new IOException("simulated durable write failure");

        Assert.Throws<IOException>(() => fixture.Service.Erase(erasedUser.SubjectId));

        Assert.Contains(erasedUser.UserId, fixture.Store.UsersById.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("group-owned", fixture.Store.GroupsById.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(erasedUser.UserId, fixture.Store.UserIdBySubjectId[erasedUser.SubjectId]);
        CommunityStore reloaded = fixture.Reload();
        Assert.Contains(erasedUser.UserId, reloaded.UsersById.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("group-owned", reloaded.GroupsById.Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_new_store_without_a_snapshot_still_supports_erasure_and_account_creation()
    {
        using Fixture fixture = new();
        Assert.False(File.Exists(fixture.StoragePath));
        Assert.False(fixture.Service.Erase("absent-subject").Erased);
        Assert.Empty(fixture.Store.AccountErasureCheckpoints);
        HubUserDto created = new AccountService(fixture.Store).EnsureUser("new-subject");
        using CommunityStore reloaded = fixture.Reload();
        Assert.Equal(created.UserId, new AccountService(reloaded).GetBySubject("new-subject")?.UserId);
    }

    [Fact]
    public void Intact_erasure_baseline_does_not_require_a_second_write_to_roll_back()
    {
        using Fixture fixture = new();
        HubUserDto original = new AccountService(fixture.Store).EnsureUser("subject-delete");
        byte[] before = File.ReadAllBytes(fixture.StoragePath);
        var failure = new IOException("Precommit failed");
        fixture.Store.AccountErasurePersistenceFaultInjector = () =>
        {
            Directory.CreateDirectory(fixture.StoragePath + ".tmp");
            throw failure;
        };

        Assert.Same(failure, Assert.Throws<IOException>(() => fixture.Service.Erase(original.SubjectId)));

        using CommunityStore immediate = fixture.Reload();
        Assert.Equal(original.AccountIncarnationId, new AccountService(immediate).GetBySubject(original.SubjectId)?.AccountIncarnationId);
        Assert.Equal(before, File.ReadAllBytes(fixture.StoragePath));
        Assert.True(Directory.Exists(fixture.StoragePath + ".tmp"));
        Assert.False(File.Exists(fixture.StoragePath + ".account-erasure-recovery"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unpublished_marker_failure_keeps_an_intact_store_usable(bool removeTemporaryMarker)
    {
        using Fixture fixture = new();
        HubUserDto original = new AccountService(fixture.Store).EnsureUser("subject-delete");
        byte[] before = File.ReadAllBytes(fixture.StoragePath);
        var failure = new IOException("Marker publication failed");
        fixture.Store.AccountErasureMarkerPublicationFaultInjector = () =>
        {
            if (!removeTemporaryMarker) throw failure;
            File.Delete(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(fixture.StoragePath)!,
                "community.json.account-erasure-recovery.*.tmp")));
        };

        IOException error = Assert.ThrowsAny<IOException>(() => fixture.Service.Erase(original.SubjectId));

        if (!removeTemporaryMarker) Assert.Same(failure, error);
        Assert.Equal(before, File.ReadAllBytes(fixture.StoragePath));
        Assert.Equal(new[] { fixture.StoragePath }, Directory.GetFiles(Path.GetDirectoryName(fixture.StoragePath)!));
        Assert.Equal(original.AccountIncarnationId,
            new AccountService(fixture.Store).GetBySubject(original.SubjectId)?.AccountIncarnationId);
        using (CommunityStore cold = fixture.Reload())
            Assert.Equal(original.AccountIncarnationId,
                new AccountService(cold).GetBySubject(original.SubjectId)?.AccountIncarnationId);
        Assert.NotNull(new AccountService(fixture.Store).EnsureUser("unrelated-subject"));
        fixture.Store.AccountErasureMarkerPublicationFaultInjector = null;
        Assert.True(fixture.Service.Erase(original.SubjectId).Erased);
        using CommunityStore completed = fixture.Reload();
        Assert.Null(new AccountService(completed).GetBySubject(original.SubjectId));
        Assert.NotNull(new AccountService(completed).GetBySubject("unrelated-subject"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("changed")]
    [InlineData("orphan-marker")]
    public void Unpublished_marker_failure_keeps_uncertain_stores_fenced(string outcome)
    {
        using Fixture fixture = new();
        HubUserDto original = new AccountService(fixture.Store).EnsureUser("subject-delete");
        using CommunityStore otherWriter = fixture.Reload();
        byte[]? changed = null;
        var failure = new IOException("Marker publication failed");
        fixture.Store.AccountErasureMarkerPublicationFaultInjector = () =>
        {
            if (outcome == "missing") File.Delete(fixture.StoragePath);
            if (outcome == "corrupt") File.WriteAllText(fixture.StoragePath, "{");
            if (outcome == "changed") new AccountService(otherWriter).EnsureUser("unrelated-subject");
            if (outcome == "orphan-marker") File.WriteAllBytes(fixture.StoragePath + ".account-erasure-recovery", [2]);
            if (File.Exists(fixture.StoragePath)) changed = File.ReadAllBytes(fixture.StoragePath);
            throw failure;
        };

        AggregateException error = Assert.Throws<AggregateException>(() => fixture.Service.Erase(original.SubjectId));

        Assert.Same(failure, error.InnerExceptions[0]);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Enter());
        Assert.Throws<InvalidOperationException>(() => new AccountService(fixture.Store).EnsureUser("new-subject"));
        if (changed is null) Assert.False(File.Exists(fixture.StoragePath));
        else Assert.Equal(changed, File.ReadAllBytes(fixture.StoragePath));
        if (outcome == "orphan-marker")
        {
            Assert.Throws<InvalidOperationException>(() => fixture.Reload());
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(fixture.StoragePath + ".account-erasure-recovery"));
        }
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(fixture.StoragePath)!, "*.account-erasure-recovery.*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interrupted_erasure_marker_blocks_optional_startup_without_copying_account_data(bool corrupt)
    {
        using Fixture fixture = new();
        HubUserDto original = new AccountService(fixture.Store).EnsureUser("subject-delete", "Private name", "delete@example.invalid");
        fixture.Store.AccountErasurePersistenceFaultInjector = () =>
        {
            Assert.Equal(65, new FileInfo(fixture.StoragePath + ".account-erasure-recovery").Length);
            if (corrupt) File.WriteAllText(fixture.StoragePath, "{");
            else File.Delete(fixture.StoragePath);
            // Model a cold reader before the failing writer has a chance to repair.
            Assert.Throws<InvalidOperationException>(() => fixture.Reload());
            // Fail the real snapshot write, even on privileged test runners.
            Directory.CreateDirectory(fixture.StoragePath + ".tmp");
        };

        Exception? error = Record.Exception(() => fixture.Service.Erase(original.SubjectId));
        Assert.True(error is IOException or UnauthorizedAccessException);

        using CommunityStore immediate = fixture.Reload();
        Assert.Equal(original.AccountIncarnationId, new AccountService(immediate).GetBySubject(original.SubjectId)?.AccountIncarnationId);
        Assert.Equal(new[] { fixture.StoragePath }, Directory.GetFiles(Path.GetDirectoryName(fixture.StoragePath)!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Erasure_rollback_does_not_overwrite_a_different_valid_durable_snapshot(bool alreadyCommitted)
    {
        using Fixture fixture = new();
        HubUserDto original = new AccountService(fixture.Store).EnsureUser("subject-delete");
        using CommunityStore otherWriter = fixture.Reload();
        byte[]? changed = null;
        var failure = new IOException("Commit outcome is not the baseline");
        fixture.Store.AccountErasurePersistenceFaultInjector = () =>
        {
            if (alreadyCommitted) fixture.Store.PersistLocked();
            else new AccountService(otherWriter).EnsureUser("unrelated-subject", "Unrelated change");
            changed = File.ReadAllBytes(fixture.StoragePath);
            throw failure;
        };

        AggregateException error = Assert.Throws<AggregateException>(() => fixture.Service.Erase(original.SubjectId));

        Assert.Same(failure, error.InnerExceptions[0]);
        Assert.IsType<InvalidDataException>(error.InnerExceptions[1]);
        Assert.Equal(changed, File.ReadAllBytes(fixture.StoragePath));
        if (alreadyCommitted)
        {
            using CommunityStore committed = fixture.Reload();
            Assert.Null(new AccountService(committed).GetBySubject(original.SubjectId));
            Assert.False(File.Exists(fixture.StoragePath + ".account-erasure-recovery"));
            Assert.Equal(changed, File.ReadAllBytes(fixture.StoragePath));
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => fixture.Reload());
        }
        Assert.Throws<InvalidOperationException>(() => new AccountService(fixture.Store).EnsureUser("new-subject"));
        string snapshot = File.ReadAllText(fixture.StoragePath);
        if (alreadyCommitted) Assert.DoesNotContain(original.SubjectId, snapshot, StringComparison.Ordinal);
        else Assert.Contains("unrelated-subject", snapshot, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(fixture.StoragePath)!, "*.erasure-rollback-*.tmp"));
    }

    [Theory]
    [InlineData("intact")]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("truncated-marker")]
    public void Cold_recovery_requires_an_exact_durable_snapshot_and_a_complete_idle_marker(string outcome)
    {
        using Fixture fixture = new();
        HubUserDto original = new AccountService(fixture.Store).EnsureUser("subject-delete", "Private name", "delete@example.invalid");
        byte[] before = File.ReadAllBytes(fixture.StoragePath);
        string path = fixture.StoragePath + ".account-erasure-recovery";
        byte[] recovery = [];
        fixture.Store.AccountErasurePersistenceFaultInjector = () =>
        {
            using var marker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            recovery = new byte[marker.Length];
            marker.ReadExactly(recovery);
            Assert.Equal(65, recovery.Length);
            Assert.Throws<InvalidOperationException>(() => fixture.Reload());
            throw new IOException("Synthetic interruption");
        };
        Assert.Throws<IOException>(() => fixture.Service.Erase(original.SubjectId));
        Assert.Equal(before, File.ReadAllBytes(fixture.StoragePath));
        // Model a stopped process which left the precommit marker behind.
        File.WriteAllBytes(path, outcome == "truncated-marker" ? recovery[..32] : recovery);
        if (outcome == "missing") File.Delete(fixture.StoragePath);
        if (outcome == "corrupt") File.WriteAllText(fixture.StoragePath, "{");
        if (outcome != "intact")
        {
            Assert.Throws<InvalidOperationException>(() => fixture.Reload());
            Assert.True(File.Exists(path));
            if (outcome == "missing") Assert.False(File.Exists(fixture.StoragePath));
            if (outcome == "corrupt") Assert.Equal("{", File.ReadAllText(fixture.StoragePath));
            return;
        }

        using CommunityStore restored = fixture.Reload();
        Assert.Equal(original.AccountIncarnationId, new AccountService(restored).GetBySubject(original.SubjectId)?.AccountIncarnationId);
        Assert.Equal(before, File.ReadAllBytes(fixture.StoragePath));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Recovery_marker_cleanup_failure_does_not_roll_back_a_successful_erasure()
    {
        using Fixture fixture = new();
        HubUserDto original = new AccountService(fixture.Store).EnsureUser("subject-delete", "Private name", "delete@example.invalid");
        string markerPath = fixture.StoragePath + ".account-erasure-recovery";
        fixture.Store.AccountErasurePersistenceFaultInjector = () =>
        {
            File.Delete(markerPath);
            Directory.CreateDirectory(markerPath);
        };

        Exception? error = Record.Exception(() => fixture.Service.Erase(original.SubjectId));

        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Empty(fixture.Store.UsersById);
        Assert.DoesNotContain(original.SubjectId, File.ReadAllText(fixture.StoragePath), StringComparison.Ordinal);
        Assert.DoesNotContain("delete@example.invalid", File.ReadAllText(fixture.StoragePath), StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => fixture.Reload());
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Enter());
        // Explicitly acknowledge the cleanup obstruction after verifying the
        // immediate restart fails closed; the committed snapshot stays erased.
        Directory.Delete(markerPath);
        using CommunityStore reconciled = fixture.Reload();
        Assert.Null(new AccountService(reconciled).GetBySubject(original.SubjectId));
    }

    [Fact]
    public void Corrupt_snapshot_without_an_erasure_marker_keeps_optional_startup_semantics()
    {
        using Fixture fixture = new();
        File.WriteAllText(fixture.StoragePath, "{");

        using CommunityStore reloaded = fixture.Reload();

        Assert.Empty(reloaded.UsersById);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(fixture.StoragePath)!, "community.json.corrupt-*"));
        Assert.NotNull(new AccountService(reloaded).EnsureUser("new-subject"));
        Assert.False(File.Exists(fixture.StoragePath + ".account-erasure-recovery"));
    }

    private static HubUserDto User(string userId, string subjectId, IReadOnlyList<string> groups)
        => new(
            userId, subjectId, userId, userId, "private", "UTC", "", [subjectId], groups, Baseline, Baseline);

    private static GroupMembershipDto Membership(string membershipId, string groupId, string userId)
        => new(membershipId, groupId, userId, "member", Baseline);

    private static GroupDto Group(
        string groupId,
        string ownerUserId,
        IReadOnlyList<GroupMembershipDto> memberships)
        => new(groupId, "campaign", groupId, "private", ownerUserId, [], memberships, Baseline, Baseline);

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "chummer-community-erasure-tests",
            Guid.NewGuid().ToString("N"));

        public Fixture()
        {
            Directory.CreateDirectory(_directory);
            Configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CHUMMER_COMMUNITY_STORE_PATH"] = StoragePath
                })
                .Build();
            Store = new CommunityStore(Configuration, NullLogger<CommunityStore>.Instance);
            Service = new CommunityAccountErasureService(Store);
        }

        public IConfiguration Configuration { get; }
        public string StoragePath => Path.Combine(_directory, "community.json");
        public CommunityStore Store { get; }
        public CommunityAccountErasureService Service { get; }

        public CommunityStore Reload()
            => new(Configuration, NullLogger<CommunityStore>.Instance);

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
}
