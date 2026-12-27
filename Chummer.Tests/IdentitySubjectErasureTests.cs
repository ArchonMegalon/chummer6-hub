using Chummer.Run.Contracts.Identity;
using Chummer.Run.Identity.Controllers;
using Chummer.Run.Identity.Services;
using Chummer.Storage.Teable;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Chummer.Tests;

public sealed class IdentitySubjectErasureTests
{
    [Fact]
    public void Incarnation_is_durable_and_survives_profile_and_role_updates()
    {
        using var fixture = new LocalProviderFixture();
        var service = fixture.Open();
        service.IssueSession(new("subject.one", "First name", "one@example.invalid"));
        var handle = service.GetSubjectIncarnation("subject.one");
        Assert.Equal(2, handle.ContractVersion);
        Assert.NotEqual(Guid.Empty, handle.IncarnationId);
        Assert.Equal(64, handle.SubjectKeySha256.Length);
        Assert.Equal(handle.IncarnationId, fixture.Snapshot()["subjects"]![0]!["incarnationId"]!.GetValue<Guid>());

        service.SetRoles("subject.one", new(["player", "gm"]));
        service.IssueSession(new("subject.one", "Updated name", "one@example.invalid"));
        Assert.Equal(handle, fixture.Open().GetSubjectIncarnation("SUBJECT.ONE"));
    }

    [Fact]
    public void Lost_response_receipt_survives_restart_and_recreation_without_erasing_new_owner()
    {
        using var fixture = new LocalProviderFixture();
        var service = fixture.Open();
        var original = service.IssueSession(new("subject.one", "Private name", "private@example.invalid"));
        var second = service.IssueSession(new("subject.one", "Private name", "private@example.invalid"));
        var handle = service.GetSubjectIncarnation("subject.one");
        var request = new IdentitySubjectErasureRequest(Guid.NewGuid(), handle.IncarnationId);
        service.EraseSubject("subject.one", request); // Simulate a lost HTTP response.

        var restarted = fixture.Open();
        var receipt = restarted.GetSubjectErasureReceipt("subject.one", request.OperationId, request.IncarnationId);
        Assert.Equal(2, receipt.ContractVersion);
        Assert.Equal(handle.SubjectKeySha256, receipt.SubjectKeySha256);
        Assert.Equal(request.OperationId, receipt.OperationId);
        Assert.Null(restarted.GetSubject("subject.one"));
        Assert.False(restarted.Introspect(new(original.AccessToken)).Active);
        Assert.False(restarted.Introspect(new(second.AccessToken)).Active);
        Assert.Empty(fixture.Snapshot()["subjects"]!.AsArray());
        Assert.Empty(fixture.Snapshot()["sessions"]!.AsArray());
        Assert.Empty(fixture.Snapshot()["emailTickets"]!.AsArray());

        string retained = fixture.Snapshot()["erasureReceipts"]!.ToJsonString();
        Assert.DoesNotContain("subject.one", retained);
        Assert.DoesNotContain("Private name", retained);
        Assert.DoesNotContain("private@example.invalid", retained);
        Assert.DoesNotContain(original.AccessToken, retained);
        Assert.DoesNotContain(original.RefreshToken, retained);
        Assert.Equal(5, fixture.Snapshot()["erasureReceipts"]![0]!.AsObject().Count);

        var recreated = restarted.IssueSession(new("subject.one", "New owner", "new@example.invalid"));
        var newHandle = restarted.GetSubjectIncarnation("subject.one");
        Assert.NotEqual(handle.IncarnationId, newHandle.IncarnationId);
        var afterRecreation = fixture.Open();
        Assert.Equal(receipt, afterRecreation.GetSubjectErasureReceipt("subject.one", request.OperationId, request.IncarnationId));
        Assert.Equal(receipt, afterRecreation.EraseSubject("subject.one", request));
        Assert.True(afterRecreation.Introspect(new(recreated.AccessToken)).Active);
        Assert.Equal(newHandle, afterRecreation.GetSubjectIncarnation("subject.one"));
    }

    [Fact]
    public void Stale_operation_or_incarnation_cannot_be_rebound_to_another_owner()
    {
        using var fixture = new LocalProviderFixture();
        var service = fixture.Open();
        service.IssueSession(new("subject.one", "One", null));
        var original = service.GetSubjectIncarnation("subject.one");
        Guid operation = Guid.NewGuid();
        service.EraseSubject("subject.one", new(operation, original.IncarnationId));
        var recreated = service.IssueSession(new("subject.one", "New owner", null));
        var current = service.GetSubjectIncarnation("subject.one");
        service.IssueSession(new("subject.two", "Two", null));
        var other = service.GetSubjectIncarnation("subject.two");

        Assert.Throws<IdentityErasureConflictException>(() => service.EraseSubject("subject.one", new(operation, current.IncarnationId)));
        Assert.Throws<IdentityErasureConflictException>(() => service.EraseSubject("subject.one", new(Guid.NewGuid(), original.IncarnationId)));
        Assert.Throws<IdentityErasureConflictException>(() => service.EraseSubject("subject.two", new(operation, other.IncarnationId)));
        Assert.Throws<IdentityErasureConflictException>(() => service.GetSubjectErasureReceipt("subject.two", operation, original.IncarnationId));
        Assert.Throws<IdentityErasureConflictException>(() => service.GetSubjectErasureReceipt("subject.one", operation, current.IncarnationId));
        Assert.True(service.Introspect(new(recreated.AccessToken)).Active);
        Assert.Single(fixture.Snapshot()["erasureReceipts"]!.AsArray());
    }

    [Fact]
    public void Recreation_by_another_provider_instance_fences_a_stale_writer()
    {
        using var fixture = new LocalProviderFixture();
        var stale = fixture.Open();
        stale.IssueSession(new("subject.one", "Original", null));
        var handle = stale.GetSubjectIncarnation("subject.one");
        var winner = fixture.Open();
        winner.EraseSubject("subject.one");
        var recreated = winner.IssueSession(new("subject.one", "Replacement", null));

        Assert.Throws<InvalidDataException>(() => stale.EraseSubject("subject.one", new(Guid.NewGuid(), handle.IncarnationId)));
        Assert.Throws<InvalidOperationException>(() => stale.GetSubjectIncarnation("subject.one"));
        var fresh = fixture.Open();
        Assert.Throws<IdentityErasureConflictException>(() => fresh.EraseSubject("subject.one", new(Guid.NewGuid(), handle.IncarnationId)));
        Assert.True(fresh.Introspect(new(recreated.AccessToken)).Active);
    }

    [Fact]
    public void Email_ownership_rebinding_invalidates_a_previously_obtained_handle()
    {
        using var fixture = new LocalProviderFixture();
        var service = fixture.Open();
        service.IssueSession(new("subject.one", "Original", "original@example.invalid"));
        var handle = service.GetSubjectIncarnation("subject.one");
        service.IssueSession(new("subject.one", "Replacement", "replacement@example.invalid"));
        Assert.NotEqual(handle.IncarnationId, service.GetSubjectIncarnation("subject.one").IncarnationId);
        Assert.Throws<IdentityErasureConflictException>(() => service.EraseSubject("subject.one", new(Guid.NewGuid(), handle.IncarnationId)));
    }

    [Fact]
    public void Missing_subject_or_receipt_never_proves_completion()
    {
        using var fixture = new LocalProviderFixture();
        var service = fixture.Open();
        service.IssueSession(new("subject.one", "One", null));
        var handle = service.GetSubjectIncarnation("subject.one");
        Guid operation = Guid.NewGuid();
        Assert.Throws<KeyNotFoundException>(() => service.GetSubjectErasureReceipt("subject.one", operation, handle.IncarnationId));
        service.EraseSubject("subject.one"); // V1 cannot produce v2 evidence.
        Assert.Throws<KeyNotFoundException>(() => service.GetSubjectIncarnation("subject.one"));
        Assert.Throws<KeyNotFoundException>(() => service.GetSubjectErasureReceipt("subject.one", operation, handle.IncarnationId));
        Assert.Throws<IdentityErasureConflictException>(() => service.EraseSubject("subject.one", new(operation, handle.IncarnationId)));
        Assert.Throws<ArgumentException>(() => service.EraseSubject("subject.one", new(Guid.Empty, handle.IncarnationId)));
        Assert.Throws<ArgumentException>(() => service.GetSubjectErasureReceipt("subject.one", operation, Guid.Empty));
        Assert.Empty(fixture.Snapshot()["erasureReceipts"]!.AsArray());
    }

    [Fact]
    public void Legacy_migration_persists_incarnation_before_exposing_it()
    {
        using var fixture = new LocalProviderFixture();
        File.WriteAllText(fixture.StorePath, """
            {"subjects":[{"subjectId":"legacy","displayName":"Legacy","roles":["player"],"updatedAtUtc":"2026-01-01T00:00:00Z"}],
             "sessions":[],"emailTickets":[]}
            """);
        var service = fixture.Open();
        var handle = service.GetSubjectIncarnation("legacy");
        Assert.Equal(2, fixture.Snapshot()["erasureContractVersion"]!.GetValue<int>());
        Assert.Equal(handle.IncarnationId, fixture.Snapshot()["subjects"]![0]!["incarnationId"]!.GetValue<Guid>());
        Assert.Equal(handle, fixture.Open().GetSubjectIncarnation("legacy"));
    }

    [Theory]
    [InlineData("erasureContractVersion")]
    [InlineData("storeOwnerId")]
    [InlineData("erasureReceipts")]
    [InlineData("incarnationId")]
    [InlineData("unsupportedVersion")]
    [InlineData("changedOwner")]
    public void Missing_or_mixed_version_evidence_fails_closed_after_restart(string damage)
    {
        using var fixture = new LocalProviderFixture();
        var service = fixture.Open();
        service.IssueSession(new("subject.one", "One", null));
        JsonObject snapshot = fixture.Snapshot();
        if (damage == "incarnationId") snapshot["subjects"]![0]!.AsObject().Remove(damage);
        else if (damage == "unsupportedVersion") snapshot["erasureContractVersion"] = 999;
        else if (damage == "changedOwner") snapshot["storeOwnerId"] = Guid.NewGuid();
        else snapshot.Remove(damage);
        File.WriteAllText(fixture.StorePath, snapshot.ToJsonString());

        Assert.Throws<InvalidDataException>(() => fixture.Open());
        Assert.Throws<InvalidDataException>(() => service.GetSubjectIncarnation("subject.one"));
    }

    [Fact]
    public void Two_operations_cannot_both_claim_the_same_erased_incarnation()
    {
        using var fixture = new LocalProviderFixture();
        var service = fixture.Open();
        service.IssueSession(new("subject.one", "One", null));
        var subject = service.GetSubjectIncarnation("subject.one");
        service.EraseSubject("subject.one", new IdentitySubjectErasureRequest(Guid.NewGuid(), subject.IncarnationId));

        var snapshot = fixture.Snapshot();
        var receipts = snapshot["erasureReceipts"]!.AsArray();
        var duplicate = receipts.Single()!.DeepClone();
        duplicate["operationId"] = Guid.NewGuid();
        receipts.Add(duplicate);
        File.WriteAllText(fixture.StorePath, snapshot.ToJsonString());

        Assert.Throws<InvalidDataException>(() => fixture.Open());
    }

    [Fact]
    public void Interrupted_snapshot_is_neither_a_receipt_nor_permission_to_retry()
    {
        using var fixture = new LocalProviderFixture();
        var service = fixture.Open();
        service.IssueSession(new("subject.one", "One", null));
        var handle = service.GetSubjectIncarnation("subject.one");
        Guid operation = Guid.NewGuid();
        // A staged deletion was never renamed over the authoritative snapshot.
        JsonObject staged = fixture.Snapshot();
        staged["subjects"] = new JsonArray();
        staged["sessions"] = new JsonArray();
        staged["erasureReceipts"] = JsonSerializer.SerializeToNode(new[]
        {
            new IdentitySubjectErasureReceipt(2, operation, handle.SubjectKeySha256, handle.IncarnationId, DateTimeOffset.UtcNow)
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllText(fixture.StorePath + ".tmp", staged.ToJsonString());

        Assert.Throws<InvalidDataException>(() => service.GetSubjectErasureReceipt("subject.one", operation, handle.IncarnationId));
        Assert.Throws<InvalidOperationException>(() => service.EraseSubject("subject.one", new(operation, handle.IncarnationId)));
        Assert.Throws<InvalidDataException>(() => fixture.Open());
        Assert.Single(fixture.Snapshot()["subjects"]!.AsArray());
        Assert.Empty(fixture.Snapshot()["erasureReceipts"]!.AsArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_protocol_fence_or_authoritative_snapshot_is_not_remigrated(bool deleteSnapshot)
    {
        using var fixture = new LocalProviderFixture();
        fixture.Open();
        File.Delete(deleteSnapshot ? fixture.StorePath : fixture.StorePath + ".erasure-v2");
        Assert.Throws<InvalidDataException>(() => fixture.Open());
    }

    private sealed class LocalProviderFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"identity-erasure-v2-{Guid.NewGuid():N}");
        public string StorePath { get; }
        public LocalProviderFixture()
        {
            Directory.CreateDirectory(_root);
            StorePath = Path.Combine(_root, "identity.json");
        }
        public IdentityAccessService Open() => new(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CHUMMER_IDENTITY_STORE_PATH"] = StorePath
            }).Build(), NullLogger<IdentityAccessService>.Instance, new NoopIdentityEmailDeliveryService());
        public JsonObject Snapshot() => JsonNode.Parse(File.ReadAllText(StorePath))!.AsObject();
        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Remote_append_only_provider_rejects_v2_without_dispatching_erasure_or_lookup()
    {
        using var fixture = new LocalProviderFixture();
        using var handler = new EmptyTeableHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://synthetic.invalid/") };
        using var store = new TeableRevisionStore(client, "tbl" + new string('a', 16), "synthetic-token");
        var service = new IdentityAccessService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CHUMMER_IDENTITY_STORAGE_PROVIDER"] = "teable",
                ["CHUMMER_IDENTITY_STORE_PATH"] = fixture.StorePath
            }).Build(), NullLogger<IdentityAccessService>.Instance, new NoopIdentityEmailDeliveryService(), store);
        int initialReads = handler.ReadCount;
        var request = new IdentitySubjectErasureRequest(Guid.NewGuid(), Guid.NewGuid());

        Assert.Throws<NotSupportedException>(() => service.GetSubjectIncarnation("subject.one"));
        Assert.Throws<NotSupportedException>(() => service.EraseSubject("subject.one", request));
        Assert.Throws<NotSupportedException>(() => service.GetSubjectErasureReceipt("subject.one", request.OperationId, request.IncarnationId));
        Assert.Equal(initialReads, handler.ReadCount);
        Assert.False(File.Exists(fixture.StorePath));
    }

    private sealed class EmptyTeableHandler : HttpMessageHandler
    {
        public int ReadCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            ReadCount++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"records\":[]}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public void Downlevel_provider_is_unsupported_and_never_falls_back_to_legacy_erasure()
    {
        var service = new RecordingIdentityAccessService();
        var controller = new IdentityController(service, new NoopIdentityEmailDeliveryService(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["IDENTITY_ADMIN_KEY"] = "synthetic-key"
            }).Build())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Headers["X-Identity-Admin-Key"] = "synthetic-key";
        var request = new IdentitySubjectErasureRequest(Guid.NewGuid(), Guid.NewGuid());

        Assert.Equal(501, Assert.IsType<StatusCodeResult>(controller.GetSubjectIncarnation("subject.one").Result).StatusCode);
        Assert.Equal(501, Assert.IsType<StatusCodeResult>(controller.EraseSubjectExact("subject.one", request).Result).StatusCode);
        Assert.Equal(501, Assert.IsType<StatusCodeResult>(controller.GetSubjectErasureReceipt("subject.one", request.OperationId, request.IncarnationId).Result).StatusCode);
        Assert.Equal(0, service.EraseCallCount);
    }

    [Fact]
    public void EraseSubject_revokes_all_sessions_removes_subject_and_is_idempotent()
    {
        string stateRoot = Path.Combine(Path.GetTempPath(), $"chummer-identity-erasure-{Guid.NewGuid():N}");
        try
        {
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CHUMMER_STATE_ROOT"] = stateRoot
                })
                .Build();
            var service = new IdentityAccessService(
                configuration,
                NullLogger<IdentityAccessService>.Instance);
            IdentitySessionIssueResponse first = service.IssueSession(new(
                "subject.erase-me",
                "Erase Me",
                "erase@example.invalid"));
            IdentitySessionIssueResponse second = service.IssueSession(new(
                "subject.erase-me",
                "Erase Me",
                "erase@example.invalid"));

            IdentitySubjectErasureResponse erased = service.EraseSubject("subject.erase-me");

            Assert.True(erased.Erased);
            Assert.Equal(2, erased.RevokedSessionCount);
            Assert.Equal(64, erased.SubjectKeySha256.Length);
            Assert.Null(service.GetSubject("subject.erase-me"));
            Assert.False(service.Introspect(new(first.AccessToken)).Active);
            Assert.False(service.Introspect(new(second.AccessToken)).Active);

            IdentitySubjectErasureResponse repeated = service.EraseSubject("subject.erase-me");
            Assert.False(repeated.Erased);
            Assert.Equal(erased.SubjectKeySha256, repeated.SubjectKeySha256);
            Assert.Equal(0, repeated.RevokedSessionCount);
        }
        finally
        {
            if (Directory.Exists(stateRoot))
            {
                Directory.Delete(stateRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void EraseSubject_controller_requires_the_internal_admin_key()
    {
        var service = new RecordingIdentityAccessService();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["IDENTITY_ADMIN_KEY"] = "expected-admin-key"
            })
            .Build();
        var controller = new IdentityController(
            service,
            new NoopIdentityEmailDeliveryService(),
            configuration)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        ActionResult<IdentitySubjectErasureResponse> denied = controller.EraseSubject("subject.private");

        Assert.IsType<ObjectResult>(denied.Result);
        Assert.Equal(0, service.EraseCallCount);

        controller.Request.Headers["X-Identity-Admin-Key"] = "expected-admin-key";
        ActionResult<IdentitySubjectErasureResponse> accepted = controller.EraseSubject("subject.private");
        Assert.IsType<OkObjectResult>(accepted.Result);
        Assert.Equal(1, service.EraseCallCount);
    }

    private sealed class RecordingIdentityAccessService : IIdentityAccessService
    {
        public int EraseCallCount { get; private set; }

        public IdentitySubjectErasureResponse EraseSubject(string subjectId)
        {
            EraseCallCount++;
            return new(true, new string('a', 64), 1, 0, DateTimeOffset.UtcNow);
        }

        public IdentitySessionIssueResponse IssueSession(IdentitySessionIssueRequest request) => throw new NotSupportedException();
        public EmailAuthStartResponse StartEmailEntry(EmailAuthStartRequest request) => throw new NotSupportedException();
        public IdentitySessionIssueResponse CompleteEmailEntry(EmailAuthCompleteRequest request) => throw new NotSupportedException();
        public IdentitySessionRevokeResponse RevokeSession(IdentitySessionRevokeRequest request) => throw new NotSupportedException();
        public IdentitySubjectResponse SetRoles(string subjectId, IdentityRoleSetRequest request) => throw new NotSupportedException();
        public IdentitySubjectResponse? GetSubject(string subjectId) => throw new NotSupportedException();
        public IdentityIntrospectionResponse Introspect(IdentityIntrospectionRequest request) => throw new NotSupportedException();
    }

    private sealed class NoopIdentityEmailDeliveryService : IIdentityEmailDeliveryService
    {
        public IdentityEmailDeliveryResult DeliverMagicLink(string email, string displayName, string ticketId, string? nextPath, DateTimeOffset expiresAtUtc)
            => throw new NotSupportedException();

        public IdentityEmailDeliveryStatusResponse GetStatus()
            => new([], [], DateTimeOffset.UtcNow);

        public IdentityEmailWebhookAckResponse RecordEmailitWebhook(System.Text.Json.JsonElement payload)
            => throw new NotSupportedException();

        public void RecordStartGuardrailBlock(string email, string deliveryMode, string previewNote)
        {
        }
    }
}
