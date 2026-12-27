using Chummer.Run.Contracts.Identity;
using Chummer.Run.Identity.Controllers;
using Chummer.Run.Identity.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Chummer.Tests;

public sealed class IdentityAdminRouteAuthorizationTests
{
    private const string ConfiguredKey = "test-admin-key-a";

    [Theory]
    [InlineData(ConfiguredKey, null)]
    [InlineData(ConfiguredKey, "short-key")]
    [InlineData(ConfiguredKey, "test-admin-key-b")]
    [InlineData(null, ConfiguredKey)]
    public void All_erasure_v2_routes_reject_unauthorized_callers_before_service_access(string? configured, string? supplied)
    {
        var identity = new FakeIdentityAccessService();
        var controller = BuildController(identity, configured, supplied);
        var request = new IdentitySubjectErasureRequest(Guid.NewGuid(), Guid.NewGuid());

        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.GetSubjectIncarnation("subject.test").Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.EraseSubjectExact("subject.test", request).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.GetSubjectErasureReceipt("subject.test", request.OperationId, request.IncarnationId).Result).StatusCode);
        Assert.Equal(0, identity.ErasureV2CallCount);
    }

    [Fact]
    public void All_erasure_v2_routes_accept_the_exact_admin_key()
    {
        var identity = new FakeIdentityAccessService();
        var controller = BuildController(identity, ConfiguredKey, ConfiguredKey);
        var request = new IdentitySubjectErasureRequest(Guid.NewGuid(), Guid.NewGuid());
        Assert.IsType<OkObjectResult>(controller.GetSubjectIncarnation("subject.test").Result);
        Assert.IsType<OkObjectResult>(controller.EraseSubjectExact("subject.test", request).Result);
        Assert.IsType<OkObjectResult>(controller.GetSubjectErasureReceipt("subject.test", request.OperationId, request.IncarnationId).Result);
        Assert.Equal(3, identity.ErasureV2CallCount);
    }

    [Theory]
    [InlineData("unsupported", 501)]
    [InlineData("conflict", 409)]
    [InlineData("missing", 404)]
    [InlineData("interrupted", 503)]
    [InlineData("invalidEvidence", 503)]
    [InlineData("uncertain", 503)]
    public void Erasure_v2_errors_never_return_success_or_expose_storage_details(string failure, int expectedStatus)
    {
        const string privateDetail = "private-storage-path-and-subject";
        var identity = new FakeIdentityAccessService
        {
            ErasureFailure = failure switch
            {
                "unsupported" => new NotSupportedException(privateDetail),
                "conflict" => new IdentityErasureConflictException(),
                "missing" => new KeyNotFoundException(privateDetail),
                "interrupted" => new IOException(privateDetail),
                "invalidEvidence" => new InvalidDataException(privateDetail),
                _ => new InvalidOperationException(privateDetail)
            }
        };
        var controller = BuildController(identity, ConfiguredKey, ConfiguredKey);
        var request = new IdentitySubjectErasureRequest(Guid.NewGuid(), Guid.NewGuid());
        IActionResult[] results = [
            controller.GetSubjectIncarnation("subject.test").Result!,
            controller.EraseSubjectExact("subject.test", request).Result!,
            controller.GetSubjectErasureReceipt("subject.test", request.OperationId, request.IncarnationId).Result!
        ];
        foreach (var result in results)
        {
            if (result is ObjectResult body)
            {
                Assert.Equal(expectedStatus, body.StatusCode);
                Assert.DoesNotContain(privateDetail, System.Text.Json.JsonSerializer.Serialize(body.Value));
            }
            else Assert.Equal(expectedStatus, Assert.IsType<StatusCodeResult>(result).StatusCode);
        }
    }

    [Fact]
    public void Null_erasure_request_is_rejected_after_authorization()
    {
        var identity = new FakeIdentityAccessService();
        var controller = BuildController(identity, ConfiguredKey, ConfiguredKey);
        Assert.IsType<BadRequestObjectResult>(controller.EraseSubjectExact("subject.test", null).Result);
        Assert.Equal(0, identity.ErasureV2CallCount);
    }

    [Fact]
    public void IssueSessionAcceptsEqualAdminKey()
    {
        var identity = new FakeIdentityAccessService();
        IdentityController controller = BuildController(identity, ConfiguredKey, ConfiguredKey);

        ActionResult<IdentitySessionIssueResponse> result = controller.IssueSession(BuildRequest());

        Assert.IsType<CreatedAtActionResult>(result.Result);
        Assert.Equal(1, identity.IssueSessionCallCount);
    }

    [Fact]
    public void IssueSessionRejectsUnequalSameLengthAdminKeyBeforeCallingService()
    {
        var identity = new FakeIdentityAccessService();
        IdentityController controller = BuildController(identity, ConfiguredKey, "test-admin-key-b");

        ActionResult<IdentitySessionIssueResponse> result = controller.IssueSession(BuildRequest());

        AssertForbiddenWithoutServiceCall(result, identity);
    }

    [Fact]
    public void IssueSessionRejectsUnequalLengthAdminKeyBeforeCallingService()
    {
        var identity = new FakeIdentityAccessService();
        IdentityController controller = BuildController(identity, ConfiguredKey, "short-key");

        ActionResult<IdentitySessionIssueResponse> result = controller.IssueSession(BuildRequest());

        AssertForbiddenWithoutServiceCall(result, identity);
    }

    [Fact]
    public void IssueSessionRejectsMissingConfiguredAdminKeyBeforeCallingService()
    {
        var identity = new FakeIdentityAccessService();
        IdentityController controller = BuildController(identity, configuredKey: null, suppliedKey: ConfiguredKey);

        ActionResult<IdentitySessionIssueResponse> result = controller.IssueSession(BuildRequest());

        AssertForbiddenWithoutServiceCall(result, identity);
    }

    [Fact]
    public void IssueSessionRejectsMissingAdminKeyHeaderBeforeCallingService()
    {
        var identity = new FakeIdentityAccessService();
        IdentityController controller = BuildController(identity, ConfiguredKey, suppliedKey: null);

        ActionResult<IdentitySessionIssueResponse> result = controller.IssueSession(BuildRequest());

        AssertForbiddenWithoutServiceCall(result, identity);
    }

    [Fact]
    public async Task ContactRequiresTheInternalKey()
    {
        var controller = BuildController(new FakeIdentityAccessService(), ConfiguredKey, null);
        var message = new ContactMessage(Guid.NewGuid(), "sender@example.test", "Question", "A private message");

        var result = await controller.SendContact(message, CancellationToken.None);

        Assert.Equal(403, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    private static IdentitySessionIssueRequest BuildRequest()
        => new("subject.test", "Test Subject", null);

    private static IdentityController BuildController(
        FakeIdentityAccessService identity,
        string? configuredKey,
        string? suppliedKey)
    {
        var settings = new Dictionary<string, string?>();
        if (configuredKey is not null)
        {
            settings["IDENTITY_ADMIN_KEY"] = configuredKey;
        }

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        var controller = new IdentityController(
            identity,
            new FakeEmailDeliveryService(),
            configuration)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        if (suppliedKey is not null)
        {
            controller.ControllerContext.HttpContext.Request.Headers["X-Identity-Admin-Key"] = suppliedKey;
        }

        return controller;
    }

    private static void AssertForbiddenWithoutServiceCall(
        ActionResult<IdentitySessionIssueResponse> result,
        FakeIdentityAccessService identity)
    {
        ObjectResult problem = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, problem.StatusCode);
        Assert.Equal(0, identity.IssueSessionCallCount);
    }

    private sealed class FakeIdentityAccessService : IIdentityAccessService
    {
        public int IssueSessionCallCount { get; private set; }
        public int ErasureV2CallCount { get; private set; }
        public Exception? ErasureFailure { get; init; }

        private void RecordErasureCall()
        {
            ErasureV2CallCount++;
            if (ErasureFailure is not null) throw ErasureFailure;
        }

        public IdentitySubjectIncarnationResponse GetSubjectIncarnation(string subjectId)
        {
            RecordErasureCall();
            return new(2, new string('a', 64), Guid.NewGuid());
        }

        public IdentitySubjectErasureReceipt EraseSubject(string subjectId, IdentitySubjectErasureRequest request)
        {
            RecordErasureCall();
            return new(2, request.OperationId, new string('a', 64), request.IncarnationId, DateTimeOffset.UtcNow);
        }

        public IdentitySubjectErasureReceipt GetSubjectErasureReceipt(string subjectId, Guid operationId, Guid incarnationId)
        {
            RecordErasureCall();
            return new(2, operationId, new string('a', 64), incarnationId, DateTimeOffset.UtcNow);
        }

        public IdentitySessionIssueResponse IssueSession(IdentitySessionIssueRequest request)
        {
            IssueSessionCallCount++;
            var now = DateTimeOffset.UtcNow;
            return new IdentitySessionIssueResponse(
                SessionId: "session.test",
                SubjectId: request.SubjectId,
                DisplayName: request.DisplayName ?? request.SubjectId,
                Email: request.Email,
                Roles: Array.Empty<string>(),
                AccessToken: "test-access-token",
                RefreshToken: "test-refresh-token",
                IssuedAtUtc: now,
                ExpiresAtUtc: now.AddMinutes(5));
        }

        public EmailAuthStartResponse StartEmailEntry(EmailAuthStartRequest request) => throw new NotSupportedException();

        public IdentitySessionIssueResponse CompleteEmailEntry(EmailAuthCompleteRequest request) => throw new NotSupportedException();

        public IdentitySessionRevokeResponse RevokeSession(IdentitySessionRevokeRequest request) => throw new NotSupportedException();

        public IdentitySubjectErasureResponse EraseSubject(string subjectId) => throw new NotSupportedException();

        public IdentitySubjectResponse SetRoles(string subjectId, IdentityRoleSetRequest request) => throw new NotSupportedException();

        public IdentitySubjectResponse? GetSubject(string subjectId) => throw new NotSupportedException();

        public IdentityIntrospectionResponse Introspect(IdentityIntrospectionRequest request) => throw new NotSupportedException();
    }

    private sealed class FakeEmailDeliveryService : IIdentityEmailDeliveryService
    {
        public IdentityEmailDeliveryResult DeliverMagicLink(
            string email,
            string displayName,
            string ticketId,
            string? nextPath,
            DateTimeOffset expiresAtUtc)
            => throw new NotSupportedException();

        public IdentityEmailDeliveryStatusResponse GetStatus() => throw new NotSupportedException();

        public void RecordStartGuardrailBlock(string email, string deliveryMode, string previewNote)
            => throw new NotSupportedException();

        public IdentityEmailWebhookAckResponse RecordEmailitWebhook(System.Text.Json.JsonElement payload)
            => throw new NotSupportedException();
    }
}
