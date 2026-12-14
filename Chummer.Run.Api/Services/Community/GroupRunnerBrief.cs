using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Chummer.Run.Contracts.Community;

namespace Chummer.Run.Api.Services.Community;

// Exceptions apply only to the exact catalog entry on this brief, never to a whole category.
public sealed record RunnerQualityRuleExceptions
{
    public bool WaiveKarmaCost { get; init; }
    public bool WaiveKarmaLimit { get; init; }
    public bool WaivePrerequisites { get; init; }
    public bool SuppressKarmaReward { get; init; }
}

public sealed record RunnerWareRuleExceptions
{
    public bool WaiveNuyenCost { get; init; }
    public bool WaiveAvailabilityLimit { get; init; }
    public bool WaiveLegality { get; init; }
    public bool WaivePrerequisites { get; init; }
    public bool WaiveEssenceCost { get; init; }
}

// This is an invitation to review GM choices. It never mutates a sheet or starts a provider job.
public sealed record GroupRunnerBrief
{
    public string? Revision { get; init; }
    public string Edition { get; init; } = "sr5";
    public string? Metatype { get; init; }
    public bool MetatypeRequired { get; init; }
    public int BonusKarma { get; init; }
    public int BonusNuyen { get; init; }
    public string? QualityId { get; init; }
    public string? QualitySelection { get; init; }
    public bool QualityRequired { get; init; }
    public RunnerQualityRuleExceptions? QualityRuleExceptions { get; init; }
    public string? WareId { get; init; }
    public int? WareRating { get; init; }
    public RunnerWareRuleExceptions? WareRuleExceptions { get; init; }
    // Legacy descriptive choices are retained for review, not interpreted as typed grants.
    public bool ExtraQuality { get; init; }
    public bool RestrictedWareException { get; init; }
    public string? Gear { get; init; }
    public string? OtherGrants { get; init; }
    public string? RuleAmendments { get; init; }
    public string? AmendFileName { get; init; }
    public string? AmendXml { get; init; }
    public string? OriginPrompt { get; init; }

    internal OriginDossierFirstPartyDocumentRequest OriginRequest(string alias, string? playerNote)
    {
        if (string.IsNullOrEmpty(Revision)) throw new InvalidOperationException("Save runner settings first.");
        var inputs = new List<OriginDossierFirstPartyInput>();
        void Add(string field, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) inputs.Add(new(field, value, "gm_note", Revision, true));
        }

        Add("edition", Edition);
        Add("origin_brief", OriginPrompt);
        Add(MetatypeRequired ? "required_metatype" : "suggested_metatype", Metatype);
        if (BonusKarma > 0) Add("starting_karma_bonus", BonusKarma.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (BonusNuyen > 0) Add("starting_nuyen_bonus", BonusNuyen.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (ExtraQuality) Add("quality_grant", "One extra quality");
        if (RestrictedWareException) Add("ware_exception", "One restricted ware exception");
        Add("starting_gear", Gear);
        Add("other_grants", OtherGrants);
        if (!string.IsNullOrWhiteSpace(playerNote))
            inputs.Add(new("runner_background", playerNote.Trim(), "player_note", Revision, true));
        return new($"Origin Dossier for {alias}", alias, inputs, true);
    }

    internal GroupRunnerBrief Validate()
    {
        ValidateGrants();
        static string? Field(string? text, int limit)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (text.Length > limit || text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
                throw new ArgumentException("Shorten the runner instructions or remove unsupported characters.");
            return text.Trim();
        }

        if (MetatypeRequired && string.IsNullOrWhiteSpace(Metatype))
            throw new ArgumentException("Enter a metatype or turn off the requirement.");
        string? filename = Field(AmendFileName, 100);
        string? xml = Field(AmendXml, 65536);
        if (xml != null && Encoding.UTF8.GetByteCount(xml) > 65536)
            throw new ArgumentException("Amendments can contain up to 64 KiB of UTF-8 text.");
        if ((filename is null) != (xml is null))
            throw new ArgumentException("Provide both the amendment filename and its XML, or leave both blank.");
        if (xml is not null)
        {
            if (!Regex.IsMatch(filename!, @"\Aamend_[a-zA-Z0-9_-]+\.xml\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase))
                throw new ArgumentException("Use an amendment filename such as amend_skills.xml.");
            try
            {
                using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
                using var reader = XmlReader.Create(input, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536
                });
                if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "chummer" || reader.NamespaceURI.Length != 0)
                    throw new XmlException();
                while (reader.Read())
                    if (reader.Depth > 64 || reader.NodeType == XmlNodeType.ProcessingInstruction)
                        throw new XmlException();
            }
            catch (XmlException)
            {
                throw new ArgumentException("Provide a complete UTF-8 amendment with a chummer root element and no DTD.");
            }
        }
        return this with
        {
            Revision = Guid.NewGuid().ToString("N"), Metatype = Field(Metatype, 80),
            Gear = Field(Gear, 500), OtherGrants = Field(OtherGrants, 1500),
            OriginPrompt = Field(OriginPrompt, 3000), RuleAmendments = Field(RuleAmendments, 3000),
            AmendFileName = filename, AmendXml = xml
        };
    }

    // Also used on read: malformed persisted grants must never become Android authority.
    // Hub validates the wire shape; catalog existence, selection and rating rules belong
    // to the edition's rules catalog. Never resolve a display name or parse notes here.
    internal void ValidateGrants()
    {
        static void CatalogId(string? id)
        {
            if (id is not null && (id.Length != 36 || !Guid.TryParseExact(id, "D", out var parsed) || parsed == Guid.Empty))
                throw new ArgumentException("Use an exact nonempty catalog UUID for each quality or ware grant.");
        }

        if (Edition is not ("sr5" or "sr6") || BonusNuyen is < 0 or > 999999999 || BonusKarma is < 0 or > 99999)
            throw new ArgumentException("Choose SR5 or SR6 and enter nonnegative whole amounts within the form limits.");
        CatalogId(QualityId);
        CatalogId(WareId);
        if (QualitySelection is not null && (string.IsNullOrWhiteSpace(QualitySelection)
            || QualitySelection.Length > 120 || QualitySelection.Any(char.IsControl)))
            throw new ArgumentException("Enter a quality's chosen detail using at most 120 characters on one line.");
        if (QualityId is null && (QualitySelection is not null || QualityRequired
            || QualityRuleExceptions is not null && QualityRuleExceptions != new RunnerQualityRuleExceptions()))
            throw new ArgumentException("Quality choices and exceptions require a specific quality catalog ID.");
        if (QualityRequired && QualityRuleExceptions?.SuppressKarmaReward != true)
            throw new ArgumentException("Required qualities must suppress their normal Karma reward. Use Bonus Karma for an explicit award.");
        if (WareRating is < 1 or > 100)
            throw new ArgumentException("Leave the ware rating blank for unrated ware, or enter a whole rating from 1 to 100.");
        if (WareId is null && (WareRating is not null
            || WareRuleExceptions is not null && WareRuleExceptions != new RunnerWareRuleExceptions()))
            throw new ArgumentException("Ware ratings and exceptions require a specific ware catalog ID.");
    }
}

// One immutable version can be referenced by several invites and accepted tickets.
// The private index is deliberately separate from public GroupDto and JoinCodeDto.
internal sealed record RunnerBriefSnapshot(GroupRunnerBrief Brief, string[] Slots);

public sealed partial class GroupService
{
    private static bool Open(JoinCodeDto invite, DateTimeOffset now) =>
        invite.RevokedAtUtc is null && (invite.ExpiresAtUtc is null || invite.ExpiresAtUtc > now)
        && (invite.MaxUses is null || invite.Uses < invite.MaxUses);

    private GroupDto RequireBriefManager(string groupId, string subjectId)
    {
        var user = _accounts.EnsureUser(subjectId, subjectId);
        var group = RequireGroup(groupId);
        if (!CanManageGroup(group, user.UserId))
            throw new CommunityAccessDeniedException("Only a group manager can edit invitations.");
        return group;
    }

    public GroupRunnerBrief SaveRunnerBrief(string groupId, string subjectId, string? inviteCode, GroupRunnerBrief input)
    {
        using var scope = _store.Enter();
        var group = RequireBriefManager(groupId, subjectId);
        string slot = group.GroupId;
        if (inviteCode is not null)
        {
            var invite = GetJoinCode(inviteCode);
            if (!CanIssueJoinCodes(group, _accounts.EnsureUser(subjectId, subjectId).UserId) || invite is null || !string.Equals(invite.GroupId, group.GroupId, StringComparison.OrdinalIgnoreCase))
                throw new CommunityAccessDeniedException("This invitation does not belong to this group.");
            if (!Open(invite, DateTimeOffset.UtcNow))
                throw new InvalidOperationException("This invite is closed. Create a new link.");
            slot = invite.JoinCodeId;
        }
        var previous = _store.RunnerBriefs.GetValueOrDefault(slot);
        if (!string.Equals(input.Revision ?? "", previous?.Revision ?? "", StringComparison.Ordinal))
            throw new InvalidOperationException("The GM settings changed. Reload the page and review the current version.");
        var saved = input.Validate();
        _store.RunnerBriefs[slot] = saved;
        try { _store.PersistLocked(); }
        catch
        {
            if (previous is null) _store.RunnerBriefs.Remove(slot);
            else _store.RunnerBriefs[slot] = previous;
            throw;
        }
        return saved;
    }

    public IReadOnlyDictionary<string, GroupRunnerBrief> GetManagerBriefs(string groupId, string subjectId)
    {
        using var scope = _store.Enter();
        var group = RequireBriefManager(groupId, subjectId);
        var result = new Dictionary<string, GroupRunnerBrief>(StringComparer.OrdinalIgnoreCase);
        if (_store.RunnerBriefs.TryGetValue(group.GroupId, out var defaults)) result.Add(group.GroupId, defaults);
        foreach (var invite in _store.JoinCodesByValue.Values)
            if (string.Equals(invite.GroupId, group.GroupId, StringComparison.OrdinalIgnoreCase)
                && Open(invite, DateTimeOffset.UtcNow)
                && _store.RunnerBriefs.TryGetValue(invite.JoinCodeId, out var brief))
                result.Add(invite.JoinCodeId, brief);
        return result;
    }

    public GroupRunnerBrief? GetInviteBrief(string code)
    {
        using var scope = _store.Enter();
        var invite = GetJoinCode(code);
        return invite is not null && Open(invite, DateTimeOffset.UtcNow)
            ? _store.RunnerBriefs.GetValueOrDefault(invite.JoinCodeId)
            : null;
    }

    public GroupRunnerBrief? GetAcceptedBrief(string groupId, string subjectId)
    {
        using var scope = _store.Enter();
        // Reading grants must not create an account or normalize its profile.
        var user = _accounts.GetBySubject(subjectId);
        if (user is null) return null;
        var group = RequireMemberGroup(groupId, user.UserId);
        var member = group.Memberships.Single(m => string.Equals(m.UserId, user.UserId, StringComparison.OrdinalIgnoreCase));
        if (member.RunnerTicketId is not string id || !_store.RunnerTicketsById.TryGetValue(id, out var ticket)
            || ticket.GroupId != group.GroupId || ticket.UserId != user.UserId
            || ticket.DossierId != member.RunnerDossierId || ticket.Status != "consumed") return null;
        if (!_store.DossiersById.TryGetValue(ticket.DossierId, out var runner)
            || !string.Equals(runner.OwnerUserId, user.UserId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(runner.Status, "archived", StringComparison.OrdinalIgnoreCase)) return null;
        return _store.RunnerBriefs.GetValueOrDefault(id);
    }

    internal (string UserId, string DossierId, OriginDossierFirstPartyDocumentRequest Request) ReviewOriginBrief(
        string groupId, string subjectId, string ticketId, string revision, bool ownerApproved, string? playerNote)
    {
        using var scope = _store.Enter();
        var user = _accounts.EnsureUser(subjectId, subjectId);
        var brief = GetAcceptedBrief(groupId, subjectId);
        var group = RequireMemberGroup(groupId, user.UserId);
        var member = group.Memberships.Single(m => string.Equals(m.UserId, user.UserId, StringComparison.OrdinalIgnoreCase));
        if (!ownerApproved || brief is null || brief.Revision != revision || member.RunnerTicketId != ticketId)
            throw new InvalidOperationException("Review the current runner settings and approve the draft first.");
        var runner = RequireOwnedRunnerLocked(user.UserId, member.RunnerDossierId);
        var request = brief.OriginRequest(runner.RunnerHandle, playerNote);
        return (user.UserId, runner.DossierId, request);
    }
}
