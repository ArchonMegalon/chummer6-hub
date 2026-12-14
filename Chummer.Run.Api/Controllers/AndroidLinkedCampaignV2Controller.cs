using Chummer.Hub.Registry.Contracts.InstallLinking;
using Chummer.Run.Api.Services.Community;
using Chummer.Run.Api.Services.InstallLinking;
using Chummer.Run.Contracts.Community;
using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;

namespace Chummer.Run.Api.Controllers;

[ApiController]
[Route("api/v2/android/linked")]
public sealed class AndroidLinkedCampaignV2Controller : ControllerBase
{
    private const int MaxRequestBodyBytes = 16 * 1024;
    private readonly InstallLinkingService _installLinking;
    private readonly GroupService _groups;
    private readonly InstallLinkedWorkspaceSnapshotService? _workspaceSnapshots;

    public AndroidLinkedCampaignV2Controller(InstallLinkingService installLinking, GroupService groups,
        InstallLinkedWorkspaceSnapshotService? workspaceSnapshots = null)
    {
        _installLinking = installLinking;
        _groups = groups;
        _workspaceSnapshots = workspaceSnapshots;
    }

    [HttpPost("groups")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedGroupListResponse>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedGroupListResponse> ListGroups(
        [FromBody] AndroidLinkedV2GrantRequest? request)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
        {
            return denied!;
        }

        IReadOnlyList<AndroidLinkedGroupDto> groups = _groups.ListGroupAccessForUser(installation!.SubjectId!)
            .Select(view => ToAndroidGroup(view.Group, view.Membership, view.CanManage))
            .ToArray();
        return Ok(new AndroidLinkedGroupListResponse(groups));
    }

    // Read-only POST keeps the group selector under the existing signed device proof.
    [HttpPost("groups/runner-grants")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedRunnerGrantsResponse>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedRunnerGrantsResponse> GetRunnerGrants(
        [FromBody] AndroidLinkedV2RunnerGrantsRequest? request)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
            return denied!;

        if (string.IsNullOrWhiteSpace(request!.GroupId) || request.GroupId.Length > 128
            || request.GroupId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: "A valid group ID is required.");

        try
        {
            // This resolves current membership and its consumed runner ticket. Never use invite defaults.
            var brief = _groups.GetAcceptedBrief(request.GroupId, installation!.SubjectId!);
            if (brief is null || !Guid.TryParseExact(brief.Revision, "N", out var revision) || revision == Guid.Empty)
                return NotFound();
            brief.ValidateGrants();
            return Ok(new AndroidLinkedRunnerGrantsResponse(
                request.GroupId, brief.Revision!, brief.Edition, brief.BonusKarma, brief.BonusNuyen,
                brief.QualityId, brief.QualitySelection, brief.QualityRequired,
                brief.QualityId is null ? null : brief.QualityRuleExceptions ?? new(),
                brief.WareId, brief.WareRating,
                brief.WareId is null ? null : brief.WareRuleExceptions ?? new()));
        }
        catch (Exception ex) when (ex is CommunityAccessDeniedException or KeyNotFoundException or ArgumentException)
        {
            // Neither group existence nor invalid persisted private fields are disclosed.
            return NotFound();
        }
        catch (InvalidOperationException)
        {
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Runner grants are temporarily unavailable.");
        }
    }

    [HttpPost("groups/runner-grant-review/confirm")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedRunnerGrantReviewResponse>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedRunnerGrantReviewResponse> ConfirmRunnerGrantReview(
        [FromBody] AndroidLinkedV2RunnerGrantReviewConfirmationRequest? request)
        => ObserveRunnerGrantReview(request, confirm: true, ownerApproved: request?.OwnerApproved ?? false);

    // Separate from the group-only brief display: this read requires an existing
    // explicit association and the exact currently stored selected continuation.
    [HttpPost("groups/runner-grant-review")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedRunnerGrantReviewResponse>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedRunnerGrantReviewResponse> GetRunnerGrantReview(
        [FromBody] AndroidLinkedV2RunnerGrantReviewRequest? request)
        => ObserveRunnerGrantReview(request);

    private ActionResult<AndroidLinkedRunnerGrantReviewResponse> ObserveRunnerGrantReview(
        AndroidLinkedV2RunnerGrantReviewRequest? request, bool confirm = false,
        bool ownerApproved = false)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out _, out ObjectResult? denied)) return denied!;
        if (_workspaceSnapshots is null)
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Runner grant review is unavailable.");
        try
        {
            if (!AndroidLinkedV2RequestProof.TryGetPrincipal(HttpContext, out var principal)) return Unauthorized();
            var review = _groups.ObserveRunnerGrantReview(_installLinking, _workspaceSnapshots, principal!,
                new(request!.GroupId, request.RunnerTicketId, request.RunnerDossierId, request.BriefRevision, request.WorkspaceId,
                    request.ExpectedRemoteRevision, request.ExpectedServerToken, request.ExpectedContinuationDigest),
                confirm, ownerApproved);
            if (review is null) return NotFound();
            var binding = review.Binding;
            var brief = review.Brief;
            return Ok(new AndroidLinkedRunnerGrantReviewResponse(binding.ReviewId, binding.Version,
                binding.RunnerDossierId, binding.WorkspaceId, binding.RemoteRevision, binding.ContinuationDigest,
                new(binding.GroupId, brief.Revision!, brief.Edition, brief.BonusKarma, brief.BonusNuyen,
                    brief.QualityId, brief.QualitySelection, brief.QualityRequired,
                    brief.QualityId is null ? null : brief.QualityRuleExceptions ?? new(),
                    brief.WareId, brief.WareRating,
                    brief.WareId is null ? null : brief.WareRuleExceptions ?? new())));
        }
        catch (InstallLinkingOperationException ex)
        {
            return Problem(statusCode: ex.StatusCode, detail: "The selected runner grant review is unavailable or changed.");
        }
        catch (Exception ex) when (ex is CommunityAccessDeniedException or KeyNotFoundException or ArgumentException)
        {
            return NotFound();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Runner grant review is temporarily unavailable.");
        }
    }

    [HttpPost("groups/create")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedGroupDto>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedGroupDto> CreateGroup(
        [FromBody] AndroidLinkedV2GroupCreateRequest? request)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
        {
            return denied!;
        }

        try
        {
            GroupDto group = _groups.CreateGroup(new CreateGroupRequest(
                installation!.SubjectId!,
                request!.Name,
                GroupType: "campaign",
                Visibility: request.Visibility,
                Capabilities: null));
            return Ok(ToAndroidGroup(group, installation));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: ex.Message);
        }
    }

    [HttpPost("groups/{groupId}/update")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedGroupDto>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedGroupDto> UpdateGroup(
        [FromRoute] string groupId,
        [FromBody] AndroidLinkedV2GroupUpdateRequest? request)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
        {
            return denied!;
        }

        try
        {
            GroupDto group = _groups.UpdateGroup(
                groupId,
                new UpdateGroupRequest(installation!.SubjectId!, request!.Name, request.Visibility));
            return Ok(ToAndroidGroup(group, installation));
        }
        catch (CommunityAccessDeniedException ex)
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Problem(
                statusCode: ex is KeyNotFoundException
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status400BadRequest,
                detail: ex.Message);
        }
    }

    [HttpPost("groups/{groupId}/invites")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedInviteResponse>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedInviteResponse> CreateInvite(
        [FromRoute] string groupId,
        [FromBody] AndroidLinkedV2GrantRequest? request)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
        {
            return denied!;
        }

        try
        {
            JoinCodeDto invite = _groups.CreateJoinCode(groupId, new CreateJoinCodeRequest(
                installation!.SubjectId!,
                Role: "member",
                Ttl: TimeSpan.FromDays(7),
                MaxUses: 25));
            string inviteUrl = $"https://chummer.run/groups/join/{Uri.EscapeDataString(invite.Code)}";
            return Ok(new AndroidLinkedInviteResponse(invite.Code, inviteUrl, invite.ExpiresAtUtc));
        }
        catch (CommunityAccessDeniedException ex)
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Problem(
                statusCode: ex is KeyNotFoundException
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status400BadRequest,
                detail: ex.Message);
        }
    }

    [HttpPost("groups/{groupId}/chronicles")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedChronicleListResponse>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedChronicleListResponse> ListChronicles(
        [FromRoute] string groupId,
        [FromBody] AndroidLinkedV2GrantRequest? request)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
        {
            return denied!;
        }

        try
        {
            IReadOnlyList<AndroidLinkedChronicleDto> projects = _groups
                .ListChronicleProjects(groupId, installation!.SubjectId!)
                .Select(ToAndroidChronicle)
                .ToArray();
            return Ok(new AndroidLinkedChronicleListResponse(projects));
        }
        catch (CommunityAccessDeniedException ex)
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Problem(
                statusCode: ex is KeyNotFoundException
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status400BadRequest,
                detail: ex.Message);
        }
    }

    [HttpPost("groups/{groupId}/chronicles/create")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedChronicleDto>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedChronicleDto> CreateChronicle(
        [FromRoute] string groupId,
        [FromBody] AndroidLinkedV2ChronicleDraftRequest? request)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
        {
            return denied!;
        }

        try
        {
            ChronicleProjectDto project = _groups.CreateChronicleProject(
                groupId,
                ToCreateChronicleRequest(request!, installation!.SubjectId!));
            return Ok(ToAndroidChronicle(project));
        }
        catch (CommunityAccessDeniedException ex)
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException)
        {
            return Problem(
                statusCode: ex is KeyNotFoundException
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status400BadRequest,
                detail: ex.Message);
        }
    }

    [HttpPost("groups/{groupId}/chronicles/{chronicleProjectId}/draft")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedChronicleDto>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedChronicleDto> ReviseChronicle(
        [FromRoute] string groupId,
        [FromRoute] string chronicleProjectId,
        [FromBody] AndroidLinkedV2ChronicleDraftRequest? request)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
        {
            return denied!;
        }

        try
        {
            ChronicleProjectDto project = _groups.ReviseChronicleProject(
                groupId,
                chronicleProjectId,
                ToReviseChronicleRequest(request!, installation!.SubjectId!));
            return Ok(ToAndroidChronicle(project));
        }
        catch (CommunityAccessDeniedException ex)
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException)
        {
            return Problem(
                statusCode: ex is KeyNotFoundException
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status400BadRequest,
                detail: ex.Message);
        }
    }

    [HttpPost("groups/{groupId}/chronicles/{chronicleProjectId}/actions")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedChronicleDto>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedChronicleDto> AdvanceChronicle(
        [FromRoute] string groupId,
        [FromRoute] string chronicleProjectId,
        [FromBody] AndroidLinkedV2ChronicleActionRequest? request)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
        {
            return denied!;
        }

        try
        {
            ChronicleProjectDto project = _groups.UpdateChronicleProject(
                groupId,
                chronicleProjectId,
                new UpdateChronicleProjectRequest(
                    installation!.SubjectId!,
                    request!.Action,
                    request.ExternalProjectRef,
                    request.ArtifactUrl,
                    request.ArtifactSha256,
                    request.ExportFormat));
            return Ok(ToAndroidChronicle(project));
        }
        catch (CommunityAccessDeniedException ex)
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Problem(
                statusCode: ex is KeyNotFoundException
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status400BadRequest,
                detail: ex.Message);
        }
    }

    [HttpPost("groups/{groupId}/chronicles/{chronicleProjectId}/packet")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedChroniclePacketResponse>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedChroniclePacketResponse> DownloadChroniclePacket(
        [FromRoute] string groupId,
        [FromRoute] string chronicleProjectId,
        [FromBody] AndroidLinkedV2GrantRequest? request)
        => DownloadChronicleContent(groupId, chronicleProjectId, request, handoff: false);

    [HttpPost("groups/{groupId}/chronicles/{chronicleProjectId}/handoff")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<AndroidLinkedChroniclePacketResponse>(StatusCodes.Status200OK)]
    public ActionResult<AndroidLinkedChroniclePacketResponse> DownloadChronicleHandoff(
        [FromRoute] string groupId,
        [FromRoute] string chronicleProjectId,
        [FromBody] AndroidLinkedV2GrantRequest? request)
        => DownloadChronicleContent(groupId, chronicleProjectId, request, handoff: true);

    private ActionResult<AndroidLinkedChroniclePacketResponse> DownloadChronicleContent(
        string groupId,
        string chronicleProjectId,
        AndroidLinkedV2GrantRequest? request,
        bool handoff)
    {
        ApplyPrivateResponseHeaders();
        if (!TryResolveInstallation(request, out ClaimedInstallationDto? installation, out ObjectResult? denied))
        {
            return denied!;
        }

        byte[]? content = null;
        try
        {
            content = handoff
                ? _groups.GetChronicleOperatorHandoff(groupId, chronicleProjectId, installation!.SubjectId!)
                : _groups.GetChronicleSourcePacket(groupId, chronicleProjectId, installation!.SubjectId!);
            return Ok(new AndroidLinkedChroniclePacketResponse(
                handoff
                    ? $"chronicle-{chronicleProjectId}-handoff.json"
                    : $"chronicle-{chronicleProjectId}.md",
                handoff ? "application/json" : "text/markdown",
                Convert.ToBase64String(content),
                Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant()));
        }
        catch (CommunityAccessDeniedException ex)
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return Problem(
                statusCode: ex is KeyNotFoundException
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status400BadRequest,
                detail: ex.Message);
        }
        finally
        {
            if (content is not null)
            {
                CryptographicOperations.ZeroMemory(content);
            }
        }
    }

    private bool TryResolveInstallation(
        AndroidLinkedV2GrantRequest? request,
        out ClaimedInstallationDto? installation,
        out ObjectResult? denied)
    {
        installation = null;
        denied = null;
        if (request is null)
        {
            denied = Problem(statusCode: StatusCodes.Status400BadRequest, detail: "linked device payload is required.");
            return false;
        }

        try
        {
            if (!AndroidLinkedV2RequestProof.TryGetPrincipal(HttpContext, out AndroidLinkedV2GrantPrincipal? principal)
                || !string.Equals(request.InstallationId, principal!.Installation.InstallationId, StringComparison.Ordinal)
                || (installation = _installLinking.ResolveAndroidLinkedV2Principal(principal, requireAvailableAuthority: true)) is null
                || string.IsNullOrWhiteSpace(installation.SubjectId))
            {
                denied = Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    detail: "linked device grant is unknown or expired.");
                return false;
            }

            return true;
        }
        catch (InstallLinkingOperationException ex) when (ex.StatusCode == StatusCodes.Status503ServiceUnavailable)
        {
            // A transient authority outage must not make the phone discard a valid link.
            denied = Problem(statusCode: ex.StatusCode, detail: "Install-linking is temporarily unavailable.");
            return false;
        }
    }

    private AndroidLinkedGroupDto ToAndroidGroup(GroupDto group, ClaimedInstallationDto installation)
    {
        GroupMembershipDto? membership = group.Memberships.FirstOrDefault(item =>
            string.Equals(item.UserId, installation.UserId, StringComparison.OrdinalIgnoreCase));
        bool canManage = _groups.CanManageGroupForSubject(group.GroupId, installation.SubjectId!);
        return ToAndroidGroup(group, membership, canManage);
    }

    private static AndroidLinkedGroupDto ToAndroidGroup(
        GroupDto group, GroupMembershipDto? membership, bool canManage)
    {
        IReadOnlyList<AndroidLinkedGroupMemberDto> members = group.Memberships
            .OrderBy(static item => item.JoinedAtUtc)
            .Select(static item => new AndroidLinkedGroupMemberDto(item.Role, item.RunnerHandle))
            .ToArray();
        return new AndroidLinkedGroupDto(
            group.GroupId,
            group.Name,
            group.GroupType,
            group.Visibility,
            membership?.Role ?? "member",
            canManage,
            membership?.RunnerDossierId,
            membership?.RunnerHandle,
            members,
            group.UpdatedAtUtc) { RunnerTicketId = membership?.RunnerTicketId };
    }

    private static CreateChronicleProjectRequest ToCreateChronicleRequest(
        AndroidLinkedV2ChronicleDraftRequest request,
        string subjectId)
        => new(
            subjectId,
            request.Title,
            request.BookKind,
            request.Audience,
            request.SourceSummary,
            request.ModelKey,
            request.TargetChapterCount,
            request.TargetWordsPerChapter,
            request.IncludeRunnerRoster,
            request.IncludeCover,
            request.IncludeTranslation,
            request.IncludeAudiobook,
            request.ExternalProcessingConsent,
            request.ParticipantConsentConfirmed,
            request.RedactionReviewed,
            request.SourceRightsConfirmed,
            request.SpoilerReviewConfirmed);

    private static ReviseChronicleProjectRequest ToReviseChronicleRequest(
        AndroidLinkedV2ChronicleDraftRequest request,
        string subjectId)
        => new(
            subjectId,
            request.Title,
            request.BookKind,
            request.Audience,
            request.SourceSummary,
            request.ModelKey,
            request.TargetChapterCount,
            request.TargetWordsPerChapter,
            request.IncludeRunnerRoster,
            request.IncludeCover,
            request.IncludeTranslation,
            request.IncludeAudiobook,
            request.ExternalProcessingConsent,
            request.ParticipantConsentConfirmed,
            request.RedactionReviewed,
            request.SourceRightsConfirmed,
            request.SpoilerReviewConfirmed);

    private static AndroidLinkedChronicleDto ToAndroidChronicle(ChronicleProjectDto project)
        => new(
            project.ChronicleProjectId,
            project.Title,
            project.BookKind,
            project.Audience,
            project.Status,
            project.SourceSummary,
            project.ModelKey,
            project.TargetChapterCount,
            project.TargetWordsPerChapter,
            project.IncludeRunnerRoster,
            project.RunnerRoster,
            project.IncludeCover,
            project.IncludeTranslation,
            project.IncludeAudiobook,
            project.ExternalProcessingConsent,
            project.ParticipantConsentConfirmed,
            project.RedactionReviewed,
            project.SourceRightsConfirmed,
            project.SourcePacketVersion,
            project.SourcePacketSha256,
            project.EstimatedCredits,
            project.Provider,
            project.OperatorRequired,
            project.UnattendedAutomationAllowed,
            project.ExternalProjectRef,
            project.ArtifactUrl,
            project.ArtifactSha256,
            project.ExportFormat,
            project.SourceApprovedAtUtc,
            project.HandoffApprovedAtUtc,
            project.OutlineApprovedAtUtc,
            project.ArtifactImportedAtUtc,
            project.PublicationApprovedAtUtc,
            project.UpdatedAtUtc,
            project.SpoilerReviewConfirmed,
            project.GenerationApprovedAtUtc,
            project.ExternalSendApprovedAtUtc,
            project.UploadApprovedAtUtc);

    private void ApplyPrivateResponseHeaders()
        => AndroidLinkedV2RequestProofMiddleware.ApplyPrivateResponseHeaders(Response.Headers);
}

public record AndroidLinkedV2GrantRequest(string InstallationId);

public sealed record AndroidLinkedV2RunnerGrantsRequest(
    string InstallationId,
    string GroupId) : AndroidLinkedV2GrantRequest(InstallationId);

public record AndroidLinkedV2RunnerGrantReviewRequest(
    string InstallationId, string GroupId, string RunnerTicketId, string RunnerDossierId, string BriefRevision,
    string WorkspaceId, long ExpectedRemoteRevision, string ExpectedServerToken,
    string ExpectedContinuationDigest) : AndroidLinkedV2GrantRequest(InstallationId);

public sealed record AndroidLinkedV2RunnerGrantReviewConfirmationRequest(
    string InstallationId, string GroupId, string RunnerTicketId, string RunnerDossierId, string BriefRevision,
    string WorkspaceId, long ExpectedRemoteRevision, string ExpectedServerToken,
    string ExpectedContinuationDigest, bool OwnerApproved)
    : AndroidLinkedV2RunnerGrantReviewRequest(InstallationId, GroupId, RunnerTicketId, RunnerDossierId, BriefRevision,
        WorkspaceId, ExpectedRemoteRevision, ExpectedServerToken, ExpectedContinuationDigest);

// ReviewId stays stable when the same runner/workspace receives a fresh review.
// This is an observation of accepted settings, never a new mechanical grant.
public sealed record AndroidLinkedRunnerGrantReviewResponse(
    string ReviewId, long BindingVersion, string RunnerDossierId, string WorkspaceId,
    long RemoteRevision, string ContinuationDigest, AndroidLinkedRunnerGrantsResponse Grants);

// An explicit allowlist: no player/GM prose, amendment XML, tickets or installation credentials.
public sealed record AndroidLinkedRunnerGrantsResponse(
    string GroupId,
    string Revision,
    string Edition,
    int BonusKarma,
    int BonusNuyen,
    string? QualityId,
    string? QualitySelection,
    bool QualityRequired,
    RunnerQualityRuleExceptions? QualityRuleExceptions,
    string? WareId,
    int? WareRating,
    RunnerWareRuleExceptions? WareRuleExceptions);

public sealed record AndroidLinkedV2GroupCreateRequest(
    string InstallationId,
    string Name,
    string Visibility) : AndroidLinkedV2GrantRequest(InstallationId);

public sealed record AndroidLinkedV2GroupUpdateRequest(
    string InstallationId,
    string Name,
    string Visibility) : AndroidLinkedV2GrantRequest(InstallationId);

public sealed record AndroidLinkedV2ChronicleDraftRequest(
    string InstallationId,
    string Title,
    string BookKind,
    string Audience,
    string SourceSummary,
    string ModelKey,
    int TargetChapterCount,
    int TargetWordsPerChapter,
    bool IncludeRunnerRoster,
    bool IncludeCover,
    bool IncludeTranslation,
    bool IncludeAudiobook,
    bool ExternalProcessingConsent,
    bool ParticipantConsentConfirmed,
    bool RedactionReviewed,
    bool SourceRightsConfirmed,
    bool SpoilerReviewConfirmed = false) : AndroidLinkedV2GrantRequest(InstallationId);

public sealed record AndroidLinkedV2ChronicleActionRequest(
    string InstallationId,
    string Action,
    string? ExternalProjectRef = null,
    string? ArtifactUrl = null,
    string? ArtifactSha256 = null,
    string? ExportFormat = null) : AndroidLinkedV2GrantRequest(InstallationId);
