using Chummer.Run.Contracts.Privacy;

namespace Chummer.Run.Api.Services.Community;

// Committed in the same Community snapshot as the deletion. No raw subject,
// user ID, email or profile survives here. Only this operation may consume it.
internal sealed record CommunityAccountErasureCheckpoint(
    string OperationId,
    string SubjectKeySha256,
    string UserKeySha256,
    string AccountIncarnationKeySha256,
    string FenceKeySha256,
    IReadOnlyList<string> SubjectFenceKeys,
    AccountErasureComponentReceipt Component)
{
    internal bool Matches(AccountErasureJournalEntry entry)
        => OperationId == entry.OperationId
           && SubjectKeySha256 == entry.SubjectKeySha256
           && UserKeySha256 == entry.UserKeySha256
           && AccountIncarnationKeySha256 == entry.AccountIncarnationKeySha256;

    internal void Validate()
    {
        static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
        if (!Guid.TryParseExact(OperationId, "N", out _)
            || !Digest(SubjectKeySha256) || !Digest(UserKeySha256) || !Digest(AccountIncarnationKeySha256) || !Digest(FenceKeySha256)
            || SubjectFenceKeys is null || SubjectFenceKeys.Count == 0 || !SubjectFenceKeys.All(Digest)
            || Component is null || Component.Component != "community" || !Component.Completed
            || Component.RecordsRemoved < 0 || !Digest(Component.ReceiptSha256))
            throw new InvalidDataException("Community account-erasure checkpoint is invalid.");
    }
}
