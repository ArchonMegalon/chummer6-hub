using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Chummer.Run.Api.Services;
using Chummer.Run.Api.Services.Community;
using Chummer.Run.Contracts.Privacy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chummer.Tests;

public sealed class AccountErasureJournalStoreTests
{
    private static readonly DateTimeOffset Baseline = new(2026, 8, 12, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Completed_entry_carries_restore_fence_and_prunes_after_audit_retention()
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        string subjectKey = new('a', 64);
        AccountErasureJournalEntry entry = store.Begin(subjectKey, new string('b', 64), Baseline);
        store.RecordComponent(subjectKey, Component("community", 4, 'c'), Baseline, entry.OperationId);
        store.MarkIdentityPending(subjectKey, "subject-private", Baseline, entry.OperationId);

        AccountErasureJournalEntry completed = store.Complete(
            subjectKey,
            Component("identity", 2, 'd'),
            Baseline,
            new string('e', 64), entry.OperationId);

        Assert.Equal(Baseline.AddDays(35), completed.RestoreFenceUntilUtc);
        Assert.Equal(Baseline.AddDays(365), completed.RetainUntilUtc);
        Assert.Equal(0, store.PruneExpired(Baseline.AddDays(366)));
        store = fixture.CreateStore();
        Assert.Equal(completed.OperationId, Assert.Single(store.GetCompletedAwaitingLocalCleanup()).OperationId);
        store.ConfirmCompletedLocalCleanup(completed, Baseline);
        store = fixture.CreateStore();
        Assert.Empty(store.GetCompletedAwaitingLocalCleanup());
        Assert.Equal(0, store.PruneExpired(Baseline.AddDays(365).AddTicks(-1)));
        Assert.Equal(1, store.PruneExpired(Baseline.AddDays(365)));
        Assert.Null(store.Find(subjectKey));
    }

    [Fact]
    public void Authenticated_journal_rejects_local_tampering()
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        store.Begin(new string('a', 64), null, Baseline);
        string payload = File.ReadAllText(store.StoragePath);
        File.WriteAllText(store.StoragePath, payload.Replace(new string('a', 64), new string('f', 64), StringComparison.Ordinal));

        Assert.Throws<InvalidDataException>(() => fixture.CreateStore());
    }

    [Fact]
    public void Begin_is_idempotent_only_for_the_same_bound_live_incarnation()
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        string subjectKey = new('a', 64);
        string userKey = new('b', 64);
        string incarnationKey = new('c', 64);
        AccountErasureJournalEntry entry = store.Begin(subjectKey, userKey, Baseline, incarnationKey);

        Assert.Equal(entry, store.Begin(subjectKey, userKey, Baseline.AddMinutes(1), incarnationKey));
        AccountErasureJournalEntry reloaded = Assert.IsType<AccountErasureJournalEntry>(fixture.CreateStore().Find(subjectKey));
        Assert.Equal(entry.OperationId, reloaded.OperationId);
        Assert.Equal(entry.AccountIncarnationKeySha256, reloaded.AccountIncarnationKeySha256);
        byte[] before = File.ReadAllBytes(store.StoragePath);
        Assert.Throws<InvalidOperationException>(() => store.Begin(subjectKey, userKey, Baseline, new string('d', 64)));
        Assert.Throws<InvalidOperationException>(() => store.Begin(subjectKey, new string('e', 64), Baseline, incarnationKey));
        Assert.Throws<InvalidOperationException>(() => store.Begin(subjectKey, null, Baseline));
        Assert.Equal(before, File.ReadAllBytes(store.StoragePath));
    }

    [Fact]
    public void Completed_receipt_is_not_reused_for_a_live_account_even_with_the_same_ids()
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        string subjectKey = new('a', 64);
        string userKey = new('b', 64);
        AccountErasureJournalEntry entry = store.Begin(subjectKey, userKey, Baseline, new string('c', 64));
        store.MarkIdentityPending(subjectKey, "subject-private", Baseline, entry.OperationId);
        AccountErasureJournalEntry completed = store.Complete(
            subjectKey, Component("identity", 1, 'd'), Baseline, new string('e', 64), entry.OperationId);

        byte[] before = File.ReadAllBytes(store.StoragePath);
        Assert.Throws<InvalidOperationException>(() => store.Begin(subjectKey, userKey, Baseline, new string('c', 64)));
        Assert.Throws<InvalidOperationException>(() => store.Begin(subjectKey, userKey, Baseline, new string('f', 64)));
        Assert.Equal(completed, store.Begin(subjectKey, null, Baseline));
        Assert.Equal(completed, store.Complete(subjectKey, Component("identity", 0, 'd'), Baseline, new string('f', 64), entry.OperationId));
        Assert.Equal(before, File.ReadAllBytes(store.StoragePath));
    }

    [Fact]
    public void Old_operation_cannot_mutate_replacement_after_pruning_even_with_identical_start_time()
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        string subjectKey = new('a', 64);
        string userKey = new('b', 64);
        AccountErasureJournalEntry old = store.Begin(subjectKey, userKey, Baseline, new string('c', 64));
        store.MarkIdentityPending(subjectKey, "subject-private", Baseline, old.OperationId);
        AccountErasureJournalEntry completed = store.Complete(subjectKey, Component("identity", 1, 'd'), Baseline, new string('e', 64), old.OperationId);
        store.ConfirmCompletedLocalCleanup(completed, Baseline);
        Assert.Equal(1, store.PruneExpired(Baseline.AddDays(365)));
        AccountErasureJournalEntry current = store.Begin(subjectKey, userKey, Baseline, new string('c', 64));
        Assert.NotEqual(old.OperationId, current.OperationId);
        byte[] before = File.ReadAllBytes(store.StoragePath);

        Assert.Throws<InvalidOperationException>(() => store.RecordComponent(subjectKey, Component("community", 1, 'd'), Baseline, old.OperationId));
        Assert.Throws<InvalidOperationException>(() => store.MarkIdentityPending(subjectKey, "subject-private", Baseline, old.OperationId));
        Assert.Throws<InvalidOperationException>(() => store.Complete(subjectKey, Component("identity", 1, 'd'), Baseline, new string('e', 64), old.OperationId));
        Assert.Throws<InvalidOperationException>(() => store.MarkExternalAttempt(subjectKey, old.OperationId!, false, Baseline));
        Assert.Throws<InvalidOperationException>(() => store.ConfirmCompletedLocalCleanup(completed, Baseline));
        Assert.Throws<InvalidOperationException>(() => store.RecordComponent(subjectKey, Component("community", 1, 'd'), Baseline));
        Assert.Equal(before, File.ReadAllBytes(store.StoragePath));
        Assert.Equal(current, store.Find(subjectKey));

        store.MarkIdentityPending(subjectKey, "subject-private", Baseline, current.OperationId);
        before = File.ReadAllBytes(store.StoragePath);
        store.DelayIdentityRecovery(subjectKey, Baseline, old.OperationId);
        store.DelayIdentityRecovery(subjectKey, Baseline);
        Assert.Equal(before, File.ReadAllBytes(store.StoragePath));
        store.DelayIdentityRecovery(subjectKey, Baseline, current.OperationId);
        Assert.Equal(1, fixture.CreateStore().Find(subjectKey)?.IdentityRecoveryAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void External_attempt_is_durable_and_cannot_be_dispatched_twice(bool identity)
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        string subjectKey = new('a', 64);
        AccountErasureJournalEntry entry = store.Begin(subjectKey, new string('b', 64), Baseline, new string('c', 64));
        if (identity) store.MarkIdentityPending(subjectKey, "subject-private", Baseline, entry.OperationId);
        store.MarkExternalAttempt(subjectKey, entry.OperationId!, identity, Baseline);

        AccountErasureJournalStore reloaded = fixture.CreateStore();
        AccountErasureJournalEntry durable = Assert.IsType<AccountErasureJournalEntry>(reloaded.Find(subjectKey));
        Assert.Equal(Baseline, identity ? durable.IdentityAttemptedAtUtc : durable.HostedBuildAttemptedAtUtc);
        byte[] before = File.ReadAllBytes(store.StoragePath);
        Assert.Throws<InvalidOperationException>(() => reloaded.MarkExternalAttempt(subjectKey, entry.OperationId!, identity, Baseline.AddMinutes(1)));
        Assert.Equal(before, File.ReadAllBytes(store.StoragePath));
    }

    [Fact]
    public void Failed_dispatch_marker_write_does_not_authorize_dispatch_or_leave_an_in_memory_commit()
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        string subjectKey = new('a', 64);
        AccountErasureJournalEntry entry = store.Begin(subjectKey, new string('b', 64), Baseline, new string('c', 64));
        string saved = store.StoragePath + ".saved";
        File.Move(store.StoragePath, saved);
        Directory.CreateDirectory(store.StoragePath);
        try
        {
            Exception? failure = Record.Exception(() => store.MarkExternalAttempt(subjectKey, entry.OperationId!, false, Baseline));
            Assert.True(failure is IOException or UnauthorizedAccessException);
            Assert.Null(store.Find(subjectKey)?.HostedBuildAttemptedAtUtc);
        }
        finally
        {
            Directory.Delete(store.StoragePath);
            File.Move(saved, store.StoragePath);
        }

        Assert.Null(fixture.CreateStore().Find(subjectKey)?.HostedBuildAttemptedAtUtc);
        store.MarkExternalAttempt(subjectKey, entry.OperationId!, false, Baseline);
        Assert.NotNull(fixture.CreateStore().Find(subjectKey)?.HostedBuildAttemptedAtUtc);
    }

    [Fact]
    public void Reconciled_local_checkpoint_is_durable_and_never_authorizes_identity_dispatch()
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        CommunityAccountErasureCheckpoint checkpoint = PrepareLocalCheckpoint(store);
        AccountErasureJournalEntry reconciled = store.ReconcileConfirmedLocalDeletion(checkpoint, "subject-private", Baseline);
        AccountErasureJournalStore reloaded = fixture.CreateStore();
        AccountErasureJournalEntry durable = reloaded.Find(checkpoint.SubjectKeySha256)!;
        Assert.Equal(AccountErasureJournalStage.IdentityPending, durable.Stage);
        Assert.Equal(Baseline, durable.IdentityReconciliationRequiredAtUtc);
        Assert.Null(durable.IdentityAttemptedAtUtc);
        Assert.Equal(checkpoint.Component, Assert.Single(durable.Components, component => component.Component == "community"));
        Assert.Equal("subject-private", Assert.Single(reloaded.GetPendingIdentityDue(Baseline.AddMinutes(2))).SubjectId);
        byte[] before = File.ReadAllBytes(store.StoragePath);
        Assert.Throws<InvalidOperationException>(() => reloaded.MarkExternalAttempt(
            durable.SubjectKeySha256, durable.OperationId!, identity: true, Baseline.AddMinutes(2)));
        Assert.Equal(before, File.ReadAllBytes(store.StoragePath));
        Assert.Equal(reconciled.OperationId, durable.OperationId);
    }

    [Fact]
    public void Failed_local_reconciliation_write_leaves_the_started_operation_and_checkpoint_retryable()
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        CommunityAccountErasureCheckpoint checkpoint = PrepareLocalCheckpoint(store);
        byte[] before = File.ReadAllBytes(store.StoragePath);
        store.PersistenceFaultInjector = _ => throw new IOException("Reconciliation write failed");
        Assert.Throws<IOException>(() => store.ReconcileConfirmedLocalDeletion(checkpoint, "subject-private", Baseline));
        Assert.Equal(AccountErasureJournalStage.Started, store.Find(checkpoint.SubjectKeySha256)?.Stage);
        Assert.Null(store.Find(checkpoint.SubjectKeySha256)?.IdentityReconciliationRequiredAtUtc);
        Assert.Equal(before, File.ReadAllBytes(store.StoragePath));
        AccountErasureJournalStore reloaded = fixture.CreateStore();
        Assert.Equal(AccountErasureJournalStage.Started, Assert.Single(reloaded.GetPendingIdentityDue(Baseline.AddMinutes(2))).Entry.Stage);
        Assert.Equal(AccountErasureJournalStage.IdentityPending,
            reloaded.ReconcileConfirmedLocalDeletion(checkpoint, "subject-private", Baseline).Stage);
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("incarnation")]
    [InlineData("user")]
    [InlineData("subject")]
    [InlineData("prior-receipt")]
    [InlineData("community-receipt")]
    public void Local_reconciliation_rejects_mismatched_bindings_or_receipts(string mismatch)
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        CommunityAccountErasureCheckpoint checkpoint = PrepareLocalCheckpoint(store, omitSupport: mismatch == "prior-receipt");
        if (mismatch == "community-receipt")
            store.RecordComponent(checkpoint.SubjectKeySha256, Component("community", 9, 'f'), Baseline, checkpoint.OperationId);
        checkpoint = mismatch switch
        {
            "operation" => checkpoint with { OperationId = Guid.NewGuid().ToString("N") },
            "incarnation" => checkpoint with { AccountIncarnationKeySha256 = new string('f', 64) },
            "user" => checkpoint with { UserKeySha256 = new string('f', 64) },
            _ => checkpoint
        };
        byte[] before = File.ReadAllBytes(store.StoragePath);
        Assert.Throws<InvalidOperationException>(() => store.ReconcileConfirmedLocalDeletion(
            checkpoint, mismatch == "subject" ? "replacement-subject" : "subject-private", Baseline));
        Assert.Equal(before, File.ReadAllBytes(store.StoragePath));
        Assert.Null(fixture.CreateStore().Find(checkpoint.SubjectKeySha256)?.IdentityReconciliationRequiredAtUtc);
    }

    private static CommunityAccountErasureCheckpoint PrepareLocalCheckpoint(AccountErasureJournalStore store, bool omitSupport = false)
    {
        byte[] key = Convert.FromBase64String(Fixture.HmacKey);
        string subjectKey = AccountErasureService.Hash(key, "subject", "subject-private");
        AccountErasureJournalEntry entry = store.Begin(subjectKey, new string('b', 64), Baseline, new string('c', 64));
        store.MarkExternalAttempt(subjectKey, entry.OperationId!, identity: false, Baseline);
        foreach (string component in new[] { "hosted_build_workspaces", "support", "first_party_auxiliary_stores" })
        {
            if (component == "support" && omitSupport) continue;
            store.RecordComponent(subjectKey, Component(component, 1, 'a'), Baseline, entry.OperationId);
        }
        store.PrepareLocalDeletion(subjectKey, "subject-private", entry.OperationId!, Baseline);
        return new CommunityAccountErasureCheckpoint(entry.OperationId!, subjectKey, entry.UserKeySha256!,
            entry.AccountIncarnationKeySha256!, AccountErasureService.Hash(key, "community-fence-key"),
            [AccountErasureService.Hash(key, "community-subject-fence", "SUBJECT-PRIVATE")], Component("community", 4, 'd'));
    }

    [Theory]
    [InlineData(AccountErasureJournalStage.Started)]
    [InlineData(AccountErasureJournalStage.IdentityPending)]
    [InlineData(AccountErasureJournalStage.Completed)]
    public void Authenticated_legacy_v1_rows_load_without_inventing_incarnation_or_operation_evidence(AccountErasureJournalStage stage)
    {
        using Fixture fixture = new();
        AccountErasureJournalStore store = fixture.CreateStore();
        string subjectKey = new('a', 64);
        AccountErasureJournalEntry entry = store.Begin(subjectKey, new string('b', 64), Baseline, new string('c', 64));
        if (stage != AccountErasureJournalStage.Started)
            store.MarkIdentityPending(subjectKey, "subject-private", Baseline, entry.OperationId);
        if (stage == AccountErasureJournalStage.Completed)
            store.Complete(subjectKey, Component("identity", 1, 'd'), Baseline, new string('e', 64), entry.OperationId);
        AccountErasureLegacyJournal.Write(store.StoragePath, Fixture.HmacKey);
        byte[] before = File.ReadAllBytes(store.StoragePath);

        AccountErasureJournalStore reloaded = fixture.CreateStore();
        AccountErasureJournalEntry legacy = Assert.IsType<AccountErasureJournalEntry>(reloaded.Find(subjectKey));
        Assert.Equal(stage, legacy.Stage);
        Assert.Null(legacy.OperationId);
        Assert.Null(legacy.AccountIncarnationKeySha256);
        Assert.Null(legacy.IdentityAttemptedAtUtc);
        Assert.Throws<InvalidOperationException>(() => reloaded.Begin(subjectKey, new string('b', 64), Baseline, new string('c', 64)));
        Assert.Equal(before, File.ReadAllBytes(store.StoragePath));
        if (stage == AccountErasureJournalStage.IdentityPending)
            Assert.Equal("subject-private", Assert.Single(reloaded.GetPendingIdentityDue(Baseline.AddMinutes(2))).SubjectId);
    }

    [Fact]
    public void Production_requires_explicit_journal_path_separate_from_mutable_stores()
    {
        IConfiguration missing = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Production",
                ["CHUMMER_ACCOUNT_ERASURE_RECEIPT_HMAC_KEY"] = Fixture.HmacKey
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() => new AccountErasureJournalStore(
            missing,
            new EphemeralDataProtectionProvider(),
            NullLogger<AccountErasureJournalStore>.Instance));

        string sharedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "shared.json");
        IConfiguration shared = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Production",
                ["CHUMMER_ACCOUNT_ERASURE_RECEIPT_HMAC_KEY"] = Fixture.HmacKey,
                ["CHUMMER_ACCOUNT_ERASURE_JOURNAL_PATH"] = sharedPath,
                ["CHUMMER_COMMUNITY_STORE_PATH"] = sharedPath
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() => new AccountErasureJournalStore(
            shared,
            new EphemeralDataProtectionProvider(),
            NullLogger<AccountErasureJournalStore>.Instance));
    }

    private static AccountErasureComponentReceipt Component(string name, int count, char digest)
        => new(name, true, count, new string(digest, 64));

    private sealed class Fixture : IDisposable
    {
        internal static readonly string HmacKey = Convert.ToBase64String(
            Enumerable.Repeat((byte)0x5a, 32).ToArray());
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "chummer-account-erasure-journal-tests",
            Guid.NewGuid().ToString("N"));
        private readonly IDataProtectionProvider _dataProtection = new EphemeralDataProtectionProvider();

        public Fixture()
        {
            Directory.CreateDirectory(_directory);
            Configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CHUMMER_ACCOUNT_ERASURE_JOURNAL_PATH"] = Path.Combine(_directory, "journal.json"),
                    ["CHUMMER_ACCOUNT_ERASURE_RECEIPT_HMAC_KEY"] = HmacKey
                })
                .Build();
        }

        public IConfiguration Configuration { get; }

        public AccountErasureJournalStore CreateStore()
            => new(Configuration, _dataProtection, NullLogger<AccountErasureJournalStore>.Instance);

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

// Reproduce the pre-incarnation v1 wire shape and its authenticated payload;
// merely round-tripping today's record would not prove old-file compatibility.
internal static class AccountErasureLegacyJournal
{
    private sealed record LegacyEntry(
        string SubjectKeySha256,
        string? UserKeySha256,
        AccountErasureJournalStage Stage,
        IReadOnlyList<AccountErasureComponentReceipt> Components,
        string? PendingSubjectCiphertext,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset UpdatedAtUtc,
        DateTimeOffset? IdentityRetryNotBeforeUtc,
        int IdentityRecoveryAttempts,
        DateTimeOffset? CompletedAtUtc,
        DateTimeOffset? RestoreFenceUntilUtc,
        DateTimeOffset RetainUntilUtc,
        string? ReceiptSha256);

    internal static void Write(string path, string base64Key)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };
        JsonObject envelope = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        // A JSON DOM re-emits timestamps as escaped strings. The old writer used
        // typed DateTimeOffset values, including the literal offset separator.
        var entries = envelope["entries"]!.Deserialize<LegacyEntry[]>(options)!;
        envelope["entries"] = JsonSerializer.SerializeToNode(entries, options);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            contract = "chummer.account-erasure-journal/v1",
            version = 1,
            entries
        }, options);
        envelope["hmacSha256"] = Convert.ToHexString(HMACSHA256.HashData(Convert.FromBase64String(base64Key), payload)).ToLowerInvariant();
        File.WriteAllText(path, envelope.ToJsonString(options));
    }
}
