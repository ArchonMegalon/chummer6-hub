using Chummer.Run.AI.Services.Avatar;
using Chummer.Run.Contracts.Avatar;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Chummer.BuildGhost.ToughTongue.Tests;

[TestClass]
public sealed class AvatarRuleAnswerValidatorTests
{
    private const string CorePackageDigest = "sha256:9999999999999999999999999999999999999999999999999999999999999999";

    [TestMethod]
    public void ExactResolvedAnswerIsAccepted()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request);

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        Assert.IsEmpty(failures, string.Join(',', failures));
    }

    [TestMethod]
    public void UnknownDirectApplyActionAndDigestRewriteAreRejected()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request) with
        {
            AllowedActions =
            [
                new AvatarAllowedAction(
                    "apply-character-directly",
                    "chummer.apply_character",
                    "chummer://workspace/ws-1/apply",
                    false)
            ]
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        CollectionAssert.Contains(failures.ToArray(), "action-type-forbidden");
    }

    [TestMethod]
    public void StaleWorkspaceAndInventedAnchorReferenceAreRejected()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request) with
        {
            WorkspaceRevision = request.WorkspaceRevision - 1,
            CalculationSteps =
            [
                new AvatarCalculationStep("step-1", "Agility + skill", "12 dice", ["invented-page-999"])
            ]
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        CollectionAssert.Contains(failures.ToArray(), "workspace-revision-drift");
        CollectionAssert.Contains(failures.ToArray(), "calculation-anchor-reference-invalid");
    }

    [TestMethod]
    public void Answer_is_bound_to_the_exact_question_and_gateway_operation()
    {
        AvatarRuleAuthorityRequest original = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(original);
        AvatarRuleAuthorityRequest differentUnsigned = original with
        {
            Question = "How much karma remains?",
            GatewayOperationDigest = Sha('9'),
            RequestDigest = string.Empty
        };
        AvatarRuleAuthorityRequest different = differentUnsigned with
        {
            RequestDigest = AvatarRuleAuthorityRequestDigest.Compute(differentUnsigned)
        };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, different);

        CollectionAssert.Contains(failures.ToArray(), "authority-request-digest-drift");
    }

    [TestMethod]
    public void Answer_is_bound_to_the_exact_resealed_core_package_authority()
    {
        AvatarRuleAuthorityRequest original = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(original);
        AvatarRuleAuthorityRequest differentUnsigned = original with
        {
            CorePackageDigest = Sha('8'),
            RequestDigest = string.Empty
        };
        AvatarRuleAuthorityRequest different = differentUnsigned with
        {
            RequestDigest = AvatarRuleAuthorityRequestDigest.Compute(differentUnsigned)
        };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, different);

        CollectionAssert.Contains(failures.ToArray(), "authority-request-digest-drift");
    }

    [TestMethod]
    public void Every_resolved_calculation_step_requires_a_current_source_anchor()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request) with
        {
            CalculationSteps = [new AvatarCalculationStep("step-1", "Agility + skill", "12 dice", [])]
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        CollectionAssert.Contains(failures.ToArray(), "calculation-anchor-reference-invalid");
    }

    [TestMethod]
    public void Resolved_answer_rejects_unpaged_anchor_with_matching_route_and_recomputed_digest()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request);
        AvatarSourceAnchor unpaged = answer.SourceAnchors[0] with
        {
            Page = null,
            LocalSourceRoute = "chummer://sources/sr5-core"
        };
        answer = answer with
        {
            SourceAnchors = [unpaged],
            AllowedActions = [answer.AllowedActions[0] with { Route = unpaged.LocalSourceRoute }]
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        CollectionAssert.AreEqual(new[] { "source-page-required" }, failures.ToArray());
    }

    [TestMethod]
    public void Paged_anchor_cannot_cover_an_unpaged_resolved_step()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request);
        AvatarSourceAnchor unpaged = answer.SourceAnchors[0] with
        {
            AnchorId = "anchor-unpaged",
            Page = null,
            LocalSourceRoute = "chummer://sources/sr5-core"
        };
        answer = answer with
        {
            SourceAnchors = [answer.SourceAnchors[0], unpaged],
            CalculationSteps = [answer.CalculationSteps[0] with { SourceAnchorIds = [unpaged.AnchorId] }],
            AllowedActions = [answer.AllowedActions[0] with { Route = unpaged.LocalSourceRoute }]
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        CollectionAssert.AreEqual(new[] { "source-page-required" }, failures.ToArray());
    }

    [TestMethod]
    public void Unresolved_answer_retains_nonpaged_diagnostic_anchor()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request);
        AvatarSourceAnchor unpaged = answer.SourceAnchors[0] with
        {
            Page = null,
            LocalSourceRoute = "chummer://sources/sr5-core"
        };
        answer = answer with
        {
            Status = AvatarGatewayStatuses.Unresolved,
            SpokenAnswer = "A page-backed answer is unavailable for the current context.",
            ShortAnswer = "Rule answer unresolved.",
            CalculationSteps = [],
            AppliesToCurrentCharacter = false,
            SourceAnchors = [unpaged],
            AllowedActions = [answer.AllowedActions[0] with { Route = unpaged.LocalSourceRoute }],
            UncertaintyReason = "No page-backed source is available."
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        Assert.IsEmpty(failures, string.Join(',', failures));
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Unresolved_answers_reject_applicability_and_calculations_even_with_a_valid_digest(
        bool appliesToCharacter, bool hasCalculation)
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope grounded = ValidAnswer(request);
        AvatarRuleAnswerEnvelope answer = grounded with
        {
            Status = AvatarGatewayStatuses.Unresolved,
            UncertaintyReason = "The applicable rule is not established.",
            AppliesToCurrentCharacter = appliesToCharacter,
            CalculationSteps = hasCalculation ? grounded.CalculationSteps : []
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };
        List<string> expectedFailures = [];
        if (appliesToCharacter) expectedFailures.Add("unresolved-character-applicability-forbidden");
        if (hasCalculation) expectedFailures.Add("unresolved-calculation-steps-forbidden");

        CollectionAssert.AreEquivalent(
            expectedFailures, AvatarRuleAnswerValidator.Validate(answer, request).ToArray());

        // Exercise the real typed HTTP client with an in-memory response only.
        AvatarRuleAuthorityException exception = await InvokeInvalidResponse(
            request, JsonSerializer.Serialize(answer), "application/json");
        foreach (string failure in expectedFailures) StringAssert.Contains(exception.Reason, failure);
    }

    [TestMethod]
    [DataRow(AvatarGatewayStatuses.Resolved)]
    [DataRow(AvatarGatewayStatuses.Unresolved)]
    public async Task Authority_client_returns_immutable_validated_collections(string status)
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request) with { Assumptions = ["Fixture assumption."] };
        if (status == AvatarGatewayStatuses.Unresolved)
        {
            AvatarSourceAnchor diagnostic = answer.SourceAnchors[0] with
            {
                Page = null,
                LocalSourceRoute = "chummer://sources/sr5-core"
            };
            answer = AvatarRuleAnswerValidator.SafeFailure(request, status) with
            {
                SourceAnchors = [diagnostic],
                AllowedActions = [answer.AllowedActions[0] with { Route = diagnostic.LocalSourceRoute }]
            };
        }
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };
        using HttpClient http = new(new StaticResponseHandler(JsonSerializer.Serialize(answer), "application/json"));
        AvatarRuleAuthorityClient client = new(http, AuthorityConfiguration());

        AvatarRuleAnswerEnvelope result = await client.ResolveAsync(request, CancellationToken.None);

        Assert.AreEqual(JsonSerializer.Serialize(answer), JsonSerializer.Serialize(result));
        Assert.IsEmpty(AvatarRuleAnswerValidator.Validate(result, request));
        AssertImmutable(result.CalculationSteps);
        AssertImmutable(result.Assumptions);
        AssertImmutable(result.SourceAnchors);
        AssertImmutable(result.AllowedActions);
        foreach (AvatarCalculationStep step in result.CalculationSteps) AssertImmutable(step.SourceAnchorIds);
        Assert.AreEqual(result.AnswerDigest, AvatarRuleAnswerDigest.Compute(result));
    }

    [TestMethod]
    [DataRow(AvatarGatewayStatuses.Unresolved)]
    [DataRow(AvatarGatewayStatuses.Forbidden)]
    [DataRow(AvatarGatewayStatuses.Unavailable)]
    [DataRow(AvatarGatewayStatuses.Stale)]
    [DataRow(AvatarGatewayStatuses.Conflict)]
    [DataRow(AvatarGatewayStatuses.Resolved)]
    public async Task Authority_client_presents_only_status_owned_diagnostics_for_unsuccessful_answers(string status)
    {
        foreach (string locale in new[] { "de-AT", "en-US" })
        {
            AvatarRuleAuthorityRequest request = Request() with { Locale = locale };
            request = request with { RequestDigest = AvatarRuleAuthorityRequestDigest.Compute(request) };
            AvatarRuleAnswerEnvelope answer = ValidAnswer(request);
            if (status != AvatarGatewayStatuses.Resolved)
            {
                // Ordinary, correctly bound JSON: only the prose contradicts the
                // unsuccessful status; the existing terminal checks all pass.
                answer = answer with
                {
                    Status = status,
                    SpokenAnswer = "Your recoil compensation is three points. Reload the current context.",
                    ShortAnswer = "Your recoil compensation is 3.",
                    Assumptions = ["Your equipment adds two points of recoil compensation."],
                    UncertaintyReason = "Your base compensation is one point.",
                    AppliesToCurrentCharacter = false,
                    CalculationSteps = [],
                    SourceAnchors = status == AvatarGatewayStatuses.Unresolved ? answer.SourceAnchors : [],
                    AllowedActions = status == AvatarGatewayStatuses.Unresolved ? answer.AllowedActions : []
                };
            }
            answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };
            Assert.IsEmpty(AvatarRuleAnswerValidator.Validate(answer, request));
            using HttpClient http = new(new StaticResponseHandler(JsonSerializer.Serialize(answer), "application/json"));
            AvatarRuleAuthorityClient client = new(http, AuthorityConfiguration());

            AvatarRuleAnswerEnvelope result = await client.ResolveAsync(request, CancellationToken.None);

            Assert.AreEqual(status, result.Status);
            if (status == AvatarGatewayStatuses.Resolved)
            {
                Assert.AreEqual(JsonSerializer.Serialize(answer), JsonSerializer.Serialize(result));
            }
            else
            {
                AvatarRuleAnswerEnvelope diagnostic = AvatarRuleAnswerValidator.SafeFailure(request, status);
                Assert.AreEqual(diagnostic.SpokenAnswer, result.SpokenAnswer);
                Assert.AreEqual(diagnostic.ShortAnswer, result.ShortAnswer);
                Assert.AreEqual(diagnostic.UncertaintyReason, result.UncertaintyReason);
                Assert.IsEmpty(result.Assumptions);
                Assert.IsEmpty(result.CalculationSteps);
                Assert.IsFalse(result.AppliesToCurrentCharacter);
                Assert.AreNotEqual(answer.AnswerDigest, result.AnswerDigest);
                CollectionAssert.AreEqual(answer.SourceAnchors.ToArray(), result.SourceAnchors.ToArray());
                CollectionAssert.AreEqual(answer.AllowedActions.ToArray(), result.AllowedActions.ToArray());
            }
            Assert.IsEmpty(AvatarRuleAnswerValidator.Validate(result, request));
            Assert.AreEqual(result.AnswerDigest, AvatarRuleAnswerDigest.Compute(result));
            AssertImmutable(result.Assumptions);
            AssertImmutable(result.SourceAnchors);
            AssertImmutable(result.AllowedActions);
            AssertImmutable(result.CalculationSteps);
        }
    }

    private static void AssertImmutable<T>(IReadOnlyList<T> values)
    {
        Assert.IsInstanceOfType<IList<T>>(values);
        IList<T> list = (IList<T>)values;
        Assert.IsTrue(list.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => list.Clear());
        Assert.ThrowsExactly<NotSupportedException>(() => list.Add(default!));
        if (list.Count > 0) Assert.ThrowsExactly<NotSupportedException>(() => list[0] = default!);
    }

    [TestMethod]
    [DataRow(AvatarGatewayStatuses.Forbidden)]
    [DataRow(AvatarGatewayStatuses.Unavailable)]
    [DataRow(AvatarGatewayStatuses.Stale)]
    [DataRow(AvatarGatewayStatuses.Conflict)]
    public void Terminal_answers_reject_each_contradictory_field_even_with_a_valid_digest(string status)
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope grounded = ValidAnswer(request);
        AvatarRuleAnswerEnvelope terminal = AvatarRuleAnswerValidator.SafeFailure(
            request, status, "The rule answer cannot be used.", "Rule answer unavailable.", "Fixture failure.");
        (AvatarRuleAnswerEnvelope Answer, string[] Failures)[] cases =
        [
            (terminal with { AppliesToCurrentCharacter = true }, ["terminal-character-applicability-forbidden"]),
            (terminal with { SourceAnchors = grounded.SourceAnchors }, ["terminal-source-anchors-forbidden"]),
            (terminal with
            {
                CalculationSteps = grounded.CalculationSteps,
                SourceAnchors = grounded.SourceAnchors
            }, ["terminal-calculation-steps-forbidden", "terminal-source-anchors-forbidden"]),
            (terminal with
            {
                AllowedActions = [new AvatarAllowedAction(
                    "open-workbench", AvatarGatewayActionTypes.OpenWorkbenchRoute,
                    "chummer://workspace/workspace-1/build-ghost/workbench", false)]
            }, ["terminal-actions-forbidden"]),
            (terminal with
            {
                SourceAnchors = grounded.SourceAnchors,
                AllowedActions = grounded.AllowedActions
            }, ["terminal-source-anchors-forbidden", "terminal-actions-forbidden"])
        ];

        Assert.IsEmpty(AvatarRuleAnswerValidator.Validate(terminal, request));
        foreach ((AvatarRuleAnswerEnvelope candidate, string[] expectedFailures) in cases)
        {
            AvatarRuleAnswerEnvelope signed = candidate with { AnswerDigest = AvatarRuleAnswerDigest.Compute(candidate) };
            CollectionAssert.AreEquivalent(expectedFailures, AvatarRuleAnswerValidator.Validate(signed, request).ToArray());
        }
    }

    [TestMethod]
    [DataRow(AvatarGatewayStatuses.Forbidden)]
    [DataRow(AvatarGatewayStatuses.Unavailable)]
    [DataRow(AvatarGatewayStatuses.Stale)]
    [DataRow(AvatarGatewayStatuses.Conflict)]
    public async Task Authority_client_rejects_contradictory_terminal_json(string status)
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope contradictory = ValidAnswer(request) with
        {
            Status = status,
            UncertaintyReason = "Fixture terminal failure."
        };
        contradictory = contradictory with { AnswerDigest = AvatarRuleAnswerDigest.Compute(contradictory) };

        // StaticResponseHandler supplies JSON locally; no HTTP leaves this test.
        AvatarRuleAuthorityException exception = await InvokeInvalidResponse(
            request, JsonSerializer.Serialize(contradictory), "application/json");

        StringAssert.StartsWith(exception.Reason, "avatar-rule-answer-invalid:");
        StringAssert.Contains(exception.Reason, "terminal-character-applicability-forbidden");
        StringAssert.Contains(exception.Reason, "terminal-calculation-steps-forbidden");
        StringAssert.Contains(exception.Reason, "terminal-source-anchors-forbidden");
        StringAssert.Contains(exception.Reason, "terminal-actions-forbidden");
    }

    [TestMethod]
    public void Open_source_action_must_reference_an_exact_current_anchor()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request) with
        {
            AllowedActions =
            [
                new AvatarAllowedAction(
                    "open-invented-rule",
                    AvatarGatewayActionTypes.OpenRuleSource,
                    "chummer://sources/invented?page=999",
                    false)
            ]
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        CollectionAssert.Contains(failures.ToArray(), "action-source-route-unbound");
    }

    [TestMethod]
    public void Workbench_action_cannot_disguise_a_mutation_route()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request) with
        {
            AllowedActions =
            [
                new AvatarAllowedAction(
                    "open-workbench",
                    AvatarGatewayActionTypes.OpenWorkbenchRoute,
                    "chummer://workspace/ws-1/apply",
                    false)
            ]
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        CollectionAssert.Contains(failures.ToArray(), "action-workbench-route-invalid");
    }

    [TestMethod]
    public void Only_the_exact_read_only_workbench_template_is_accepted()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request) with
        {
            AllowedActions =
            [
                new AvatarAllowedAction(
                    "open-workbench",
                    AvatarGatewayActionTypes.OpenWorkbenchRoute,
                    "chummer://workspace/workspace-1/build-ghost/workbench",
                    false)
            ]
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        Assert.IsEmpty(failures, string.Join(',', failures));
    }

    [TestMethod]
    public void Source_route_is_bound_to_exact_source_and_page_query_only()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarSourceAnchor inventedRoute = ValidAnswer(request).SourceAnchors[0] with
        {
            LocalSourceRoute = "chummer://sources/sr5-core?page=175&apply=1"
        };
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request) with
        {
            SourceAnchors = [inventedRoute],
            AllowedActions =
            [
                new AvatarAllowedAction(
                    "open-rule",
                    AvatarGatewayActionTypes.OpenRuleSource,
                    inventedRoute.LocalSourceRoute,
                    false)
            ]
        };
        answer = answer with { AnswerDigest = AvatarRuleAnswerDigest.Compute(answer) };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        CollectionAssert.Contains(failures.ToArray(), "source-route-invalid");
    }

    [TestMethod]
    public void Malformed_null_packet_members_are_rejected_without_throwing()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request) with
        {
            SourceAnchors = [null!],
            AnswerDigest = Sha('f')
        };

        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        CollectionAssert.Contains(failures.ToArray(), "source-anchor-null");
        CollectionAssert.Contains(failures.ToArray(), "answer-digest-invalid");
    }

    [TestMethod]
    public void SafeUnavailableEnvelopeIsBoundAndValid()
    {
        AvatarRuleAuthorityRequest request = Request();

        AvatarRuleAnswerEnvelope answer = AvatarRuleAnswerValidator.SafeUnavailable(request);
        IReadOnlyList<string> failures = AvatarRuleAnswerValidator.Validate(answer, request);

        Assert.AreEqual(AvatarGatewayStatuses.Unavailable, answer.Status);
        Assert.IsEmpty(failures, string.Join(',', failures));
        StringAssert.StartsWith(answer.AnswerDigest, "sha256:");
    }

    [TestMethod]
    public void AuthorityEndpointRequiresExactChummerHttpsRoute()
    {
        Uri accepted = AvatarRuleAuthorityClient.ResolveEndpoint(
            "https://core.chummer.run/api/internal/avatar-rule-authority/resolve");
        Assert.AreEqual("core.chummer.run", accepted.Host);

        Assert.ThrowsExactly<AvatarRuleAuthorityException>(() =>
            AvatarRuleAuthorityClient.ResolveEndpoint(
                "https://evil.example/api/internal/avatar-rule-authority/resolve"));
        Assert.ThrowsExactly<AvatarRuleAuthorityException>(() =>
            AvatarRuleAuthorityClient.ResolveEndpoint(
                "https://core.chummer.run/api/internal/avatar-rule-authority/resolve?leak=true"));
    }

    [TestMethod]
    public async Task Authority_client_rejects_non_json_and_duplicate_property_responses()
    {
        AvatarRuleAuthorityRequest request = Request();
        AvatarRuleAnswerEnvelope answer = ValidAnswer(request);
        string validJson = JsonSerializer.Serialize(answer);
        string duplicateJson = validJson.Insert(1, $"\"status\":\"{AvatarGatewayStatuses.Resolved}\",");

        AvatarRuleAuthorityException nonJson = await InvokeInvalidResponse(
            request,
            "not-json",
            "text/plain");
        AvatarRuleAuthorityException duplicate = await InvokeInvalidResponse(
            request,
            duplicateJson,
            "application/json");

        Assert.AreEqual("avatar-rule-authority-content-type-invalid", nonJson.Reason);
        Assert.AreEqual("avatar-rule-authority-response-invalid", duplicate.Reason);
    }

    [TestMethod]
    public async Task Authority_client_fails_closed_without_exact_resealed_core_binding()
    {
        AvatarRuleAuthorityRequest request = Request();
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                [AvatarRuleAuthorityClient.EndpointConfigurationKey] =
                    "https://core.chummer.run/api/internal/avatar-rule-authority/resolve",
                [AvatarRuleAuthorityClient.ServiceTokenConfigurationKey] =
                    "authority-token-abcdefghijklmnopqrstuvwxyz-123456"
            }).Build();
        using HttpClient http = new(new ThrowIfCalledHandler());
        AvatarRuleAuthorityClient client = new(http, configuration);

        AvatarRuleAuthorityException exception = await Assert.ThrowsExactlyAsync<AvatarRuleAuthorityException>(
            () => client.ResolveAsync(request, CancellationToken.None));

        Assert.IsNull(client.Binding);
        Assert.AreEqual("avatar-rule-authority-request-binding-invalid", exception.Reason);
    }

    private static async Task<AvatarRuleAuthorityException> InvokeInvalidResponse(
        AvatarRuleAuthorityRequest request,
        string body,
        string mediaType)
    {
        using HttpClient http = new(new StaticResponseHandler(body, mediaType));
        AvatarRuleAuthorityClient client = new(http, AuthorityConfiguration());
        return await Assert.ThrowsExactlyAsync<AvatarRuleAuthorityException>(
            () => client.ResolveAsync(request, CancellationToken.None));
    }

    private static IConfiguration AuthorityConfiguration()
        => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                [AvatarRuleAuthorityClient.EndpointConfigurationKey] =
                    "https://core.chummer.run/api/internal/avatar-rule-authority/resolve",
                [AvatarRuleAuthorityClient.ServiceTokenConfigurationKey] =
                    "authority-token-abcdefghijklmnopqrstuvwxyz-123456",
                [AvatarRuleAuthorityClient.CoreContractConfigurationKey] =
                    AvatarGatewayContractVersions.CoreTypedRuleAuthorityV1,
                [AvatarRuleAuthorityClient.CorePackageIdConfigurationKey] = "Chummer.Engine.Contracts",
                [AvatarRuleAuthorityClient.CorePackageVersionConfigurationKey] = "6.0.0-avatar-authority.1",
                [AvatarRuleAuthorityClient.CorePackageDigestConfigurationKey] = CorePackageDigest
            }).Build();

    private static AvatarRuleAuthorityRequest Request()
    {
        AvatarRuleAuthorityRequest unsigned = new(
            AvatarGatewayContractVersions.RuleAuthorityRequestV1,
            "owner-1",
            "workspace-1",
            417,
            "character-1",
            "campaign-1",
            "sr5",
            Sha('a'),
            Sha('b'),
            Sha('c'),
            Sha('d'),
            Sha('e'),
            Sha('f'),
            AvatarGatewayContractVersions.CoreTypedRuleAuthorityV1,
            "Chummer.Engine.Contracts",
            "6.0.0-avatar-authority.1",
            CorePackageDigest,
            "de-AT",
            "Wie berechnet sich mein Rückstoßausgleich?",
            "recoil",
            string.Empty);
        return unsigned with
        {
            RequestDigest = AvatarRuleAuthorityRequestDigest.Compute(unsigned)
        };
    }

    private static AvatarRuleAnswerEnvelope ValidAnswer(AvatarRuleAuthorityRequest request)
    {
        AvatarSourceAnchor anchor = new(
            "anchor-recoil-1",
            "sr5-core",
            "Shadowrun 5 Grundregelwerk",
            175,
            "combat.recoil.compensation",
            "chummer://sources/sr5-core?page=175");
        AvatarRuleAnswerEnvelope unsigned = new(
            AvatarGatewayContractVersions.RuleAnswerV1,
            AvatarGatewayStatuses.Resolved,
            "Dein Rückstoßausgleich beträgt aktuell drei Punkte.",
            "Rückstoßausgleich: 3.",
            [new AvatarCalculationStep("step-1", "Basis + Ausrüstung", "3", [anchor.AnchorId])],
            [],
            true,
            [anchor],
            [new AvatarAllowedAction("open-rule-recoil", AvatarGatewayActionTypes.OpenRuleSource, anchor.LocalSourceRoute, false)],
            request.WorkspaceRevision,
            request.RuntimeFingerprint,
            request.SourceDigest,
            request.RequestDigest,
            string.Empty,
            null);
        return unsigned with { AnswerDigest = AvatarRuleAnswerDigest.Compute(unsigned) };
    }

    private static string Sha(char value) => "sha256:" + new string(value, 64);

    private sealed class StaticResponseHandler(string body, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            HttpResponseMessage response = new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType)
            {
                CharSet = "utf-8"
            };
            return Task.FromResult(response);
        }
    }


    private sealed class ThrowIfCalledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new AssertFailedException("HTTP authority was called without a Core authority binding.");
    }
}
