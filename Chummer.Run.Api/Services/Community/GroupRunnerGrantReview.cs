using System.Security.Cryptography;
using System.Text;
using Chummer.Run.Api.Services.InstallLinking;

namespace Chummer.Run.Api.Services.Community;

// Review custody only. No character data, server token, rule activation or grant issuance.
internal sealed record RunnerGrantReviewBinding(
    string ReviewId, long Version, string UserId, string GroupId, string MembershipId,
    string RunnerTicketId, string RunnerDossierId, string BriefRevision,
    string WorkspaceOwnerSha256, string WorkspaceId, long RemoteRevision,
    string ServerTokenSha256, string ContinuationDigest);

internal sealed record RunnerGrantReviewSelection(
    string GroupId, string RunnerTicketId, string RunnerDossierId, string BriefRevision, string WorkspaceId,
    long RemoteRevision, string ServerToken, string ContinuationDigest);

internal sealed record AcceptedRunnerGrantReview(RunnerGrantReviewBinding Binding, GroupRunnerBrief Brief);

public sealed partial class GroupService
{
    internal AcceptedRunnerGrantReview? ObserveRunnerGrantReview(
        InstallLinkingService installations, InstallLinkedWorkspaceSnapshotService snapshots,
        AndroidLinkedV2GrantPrincipal principal, RunnerGrantReviewSelection selection,
        bool confirm = false, bool ownerApproved = false)
    {
        static bool Id(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128
            && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
        if (!Id(selection.GroupId) || !Id(selection.RunnerTicketId) || !Id(selection.RunnerDossierId)
            || !Guid.TryParseExact(selection.BriefRevision, "N", out var revision) || revision == Guid.Empty
            || (confirm && !ownerApproved))
            throw new InstallLinkingOperationException(400, "Review the exact runner settings and explicitly confirm the workspace association.");

        AcceptedRunnerGrantReview? result = null;
        // Account/community gate precedes installation and workspace reads. Erasure and
        // membership changes cannot interleave with this synchronous community operation.
        bool admitted = _accounts.CaptureExistingCanonicalAccount(
            principal.Installation.SubjectId!, principal.Installation.UserId!, () =>
        {
            var installation = installations.ResolveAndroidLinkedV2Principal(principal, requireAvailableAuthority: true)
                ?? throw new InstallLinkingOperationException(401, "The linked installation is unavailable.");
            var brief = GetAcceptedBrief(selection.GroupId, installation.SubjectId!);
            if (brief is null) return;
            var group = RequireMemberGroup(selection.GroupId, installation.UserId!);
            var member = group.Memberships.Single(m => m.UserId == installation.UserId);
            if (group.GroupId != selection.GroupId || member.RunnerDossierId != selection.RunnerDossierId
                || member.RunnerTicketId != selection.RunnerTicketId)
                throw new CommunityAccessDeniedException("The accepted runner is unavailable.");
            if (brief.Revision != selection.BriefRevision)
                throw ReviewChanged();
            brief.ValidateGrants();

            string ticketId = member.RunnerTicketId!; // GetAcceptedBrief proved the consumed ticket and owner.
            _store.RunnerGrantReviews.TryGetValue(ticketId, out var previous);
            if (!confirm && previous is null) return;

            // Always recapture authoritative stored state, including on an exact retry.
            // The detached character carrier is never persisted or returned here.
            var workspace = snapshots.CaptureSelectedContinuation(installation, selection.WorkspaceId,
                selection.RemoteRevision, selection.ServerToken, selection.ContinuationDigest);
            if (workspace.RulesetId != brief.Edition) throw ReviewChanged();
            string ownerHash = ReviewHash(workspace.OwnerKey);
            string tokenHash = ReviewHash(workspace.ServerToken!);
            if (previous is not null && (previous.UserId != installation.UserId
                || previous.GroupId != group.GroupId || previous.MembershipId != member.MembershipId
                || previous.RunnerDossierId != member.RunnerDossierId
                || previous.WorkspaceOwnerSha256 != ownerHash || previous.WorkspaceId != workspace.WorkspaceId))
                throw ReviewChanged();
            if (previous is not null && previous.RemoteRevision == workspace.RemoteRevision
                && (previous.ServerTokenSha256 != tokenHash || previous.ContinuationDigest != workspace.WorkspaceContinuationDigest))
                throw ReviewChanged();

            // One ticket, runner and owner/workspace tuple. Never infer or move an
            // association, even if an old membership no longer authorizes a read.
            if (_store.RunnerGrantReviews.Values.Any(binding => binding.RunnerTicketId != ticketId
                && ((binding.WorkspaceOwnerSha256 == ownerHash && binding.WorkspaceId == workspace.WorkspaceId)
                    || (binding.UserId == installation.UserId && binding.RunnerDossierId == member.RunnerDossierId))))
                throw ReviewChanged();

            bool same = previous is not null && previous.BriefRevision == brief.Revision
                && previous.RemoteRevision == workspace.RemoteRevision
                && previous.ServerTokenSha256 == tokenHash
                && previous.ContinuationDigest == workspace.WorkspaceContinuationDigest;
            if (!same && (!confirm
                || previous is not null && (workspace.RemoteRevision < previous.RemoteRevision
                    || previous.Version == long.MaxValue)))
                throw ReviewChanged();

            // This is a point-in-time review, not a continuing lease. Recheck the
            // claimed installation before returning or persisting that observation.
            if (installations.ResolveAndroidLinkedV2Principal(principal, requireAvailableAuthority: true) is null)
                throw new InstallLinkingOperationException(401, "The linked installation is unavailable.");
            if (same)
            {
                result = new(previous!, brief);
                return; // Exact duplicate confirmations neither append nor rewrite.
            }

            var binding = new RunnerGrantReviewBinding(previous?.ReviewId ?? Guid.NewGuid().ToString("N"),
                (previous?.Version ?? 0) + 1, installation.UserId!, group.GroupId, member.MembershipId,
                ticketId, member.RunnerDossierId!, brief.Revision!, ownerHash, workspace.WorkspaceId,
                workspace.RemoteRevision, tokenHash, workspace.WorkspaceContinuationDigest!);
            _store.RunnerGrantReviews[ticketId] = binding;
            try { _store.PersistLocked(); }
            catch
            {
                if (previous is null) _store.RunnerGrantReviews.Remove(ticketId);
                else _store.RunnerGrantReviews[ticketId] = previous;
                throw;
            }
            result = new(binding, brief);
        });
        return admitted ? result : null;
    }

    private static string ReviewHash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static InstallLinkingOperationException ReviewChanged()
        => new(409, "The runner grant review changed or is assigned elsewhere. Review the current binding.");
}
