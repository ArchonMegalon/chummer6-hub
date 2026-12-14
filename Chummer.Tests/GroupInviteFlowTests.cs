using Chummer.Run.Api.Services.Community;
using Chummer.Run.Contracts.Community;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Xunit;

namespace Chummer.Tests;

public sealed class GroupInviteFlowTests
{
    // Synthetic catalog identifiers; these tests do not assert a live catalog mapping.
    private const string QualityId = "11111111-2222-4333-8444-555555555555";
    private const string WareId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    [Fact]
    public void Invite_requires_owned_runner_and_persists_consumed_ticket()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-group-invite", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string storePath = Path.Combine(tempRoot, "community-store.json");

        try
        {
            IConfiguration configuration = BuildConfiguration(storePath);
            CommunityStore store = new(configuration, NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            GroupService groups = new(store, accounts);
            accounts.EnsureUser("subject.owner", "GM");
            accounts.EnsureUser("subject.player", "Player");
            accounts.EnsureUser("subject.other", "Other");

            GroupDto group = groups.CreateGroup(new CreateGroupRequest(
                "subject.owner",
                "Tuesday Shadows",
                GroupType: "campaign",
                Visibility: "private"));
            JoinCodeDto invite = groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.owner"));
            var playerRunner = groups.CreateRunner(new CreateRunnerRequest("subject.player", "Switchback", "Switchback"));
            var otherRunner = groups.CreateRunner(new CreateRunnerRequest("subject.other", "Borrowed", "Borrowed"));

            Assert.Throws<ArgumentException>(() =>
                groups.JoinGroup(new JoinGroupByCodeRequest("subject.player", invite.Code)));
            Assert.Throws<InvalidOperationException>(() =>
                groups.JoinGroup(new JoinGroupByCodeRequest("subject.player", invite.Code, otherRunner.DossierId)));
            Assert.Single(groups.GetGroup(group.GroupId)!.Memberships);

            GroupDto joined = groups.JoinGroup(new JoinGroupByCodeRequest("subject.player", invite.Code, playerRunner.DossierId));
            GroupMembershipDto membership = Assert.Single(
                joined.Memberships,
                item => string.Equals(item.RunnerDossierId, playerRunner.DossierId, StringComparison.Ordinal));
            Assert.Equal("Switchback", membership.RunnerHandle);
            Assert.False(string.IsNullOrWhiteSpace(membership.RunnerTicketId));
            RunnerTicketDto ticket = store.RunnerTicketsById[membership.RunnerTicketId!];
            Assert.Equal("consumed", ticket.Status);
            Assert.Equal(invite.JoinCodeId, ticket.JoinCodeId);
            Assert.Equal(1, groups.GetJoinCode(invite.Code)!.Uses);

            CommunityStore reloaded = new(configuration, NullLogger<CommunityStore>.Instance);
            Assert.True(reloaded.RunnerTicketsById.ContainsKey(ticket.RunnerTicketId));
            Assert.Equal(playerRunner.DossierId, reloaded.GroupsById[group.GroupId].Memberships.Single(item => item.UserId == membership.UserId).RunnerDossierId);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Gm_can_edit_group_and_revoke_high_entropy_expiring_invite()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-group-manage", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            CommunityStore store = new(BuildConfiguration(Path.Combine(tempRoot, "community-store.json")), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            GroupService groups = new(store, accounts);
            GroupDto group = groups.CreateGroup(new CreateGroupRequest("subject.gm", "Old name", "campaign", "private"));

            GroupDto updated = groups.UpdateGroup(group.GroupId, new UpdateGroupRequest("subject.gm", "Neon Sundays", "unlisted"));
            Assert.Equal("Neon Sundays", updated.Name);
            Assert.Equal("unlisted", updated.Visibility);

            JoinCodeDto invite = groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.gm"));
            Assert.True(invite.Code.Length >= 32);
            Assert.InRange(invite.ExpiresAtUtc!.Value, DateTimeOffset.UtcNow.AddDays(6), DateTimeOffset.UtcNow.AddDays(8));
            Assert.Equal(25, invite.MaxUses);
            Assert.Throws<InvalidOperationException>(() =>
                groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.gm", MaxUses: 0)));
            Assert.Throws<InvalidOperationException>(() =>
                groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.gm", MaxUses: 1001)));

            JoinCodeDto revoked = groups.RevokeJoinCode(group.GroupId, invite.Code, "subject.gm");
            Assert.NotNull(revoked.RevokedAtUtc);
            var runner = groups.CreateRunner(new CreateRunnerRequest("subject.player", "Static", "Static"));
            Assert.Throws<InvalidOperationException>(() =>
                groups.JoinGroup(new JoinGroupByCodeRequest("subject.player", invite.Code, runner.DossierId)));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Runner_brief_defaults_are_snapshotted_and_two_links_can_be_personalized_independently()
    {
        WithCommunity((_, groups) =>
        {
            GroupDto group = groups.CreateGroup(new CreateGroupRequest("subject.gm", "Brief snapshots"));
            GroupRunnerBrief defaults = groups.SaveRunnerBrief(group.GroupId, "subject.gm", null,
                new GroupRunnerBrief { Edition = "sr5", BonusKarma = 5 });
            JoinCodeDto first = groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.gm"));
            GroupRunnerBrief firstSnapshot = Assert.IsType<GroupRunnerBrief>(groups.GetInviteBrief(first.Code));

            GroupRunnerBrief revisedDefaults = groups.SaveRunnerBrief(group.GroupId, "subject.gm", null,
                defaults with { BonusKarma = 8 });
            Assert.NotEqual(defaults.Revision, revisedDefaults.Revision);
            JoinCodeDto second = groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.gm"));
            GroupRunnerBrief secondSnapshot = Assert.IsType<GroupRunnerBrief>(groups.GetInviteBrief(second.Code));
            AssertBrief(defaults with { Revision = firstSnapshot.Revision, Edition = "sr5", BonusKarma = 5 }, groups.GetInviteBrief(first.Code));
            AssertBrief(revisedDefaults with { Revision = secondSnapshot.Revision, BonusKarma = 8 }, secondSnapshot);

            GroupRunnerBrief firstInput = PersonalizedBrief() with { Revision = firstSnapshot.Revision };
            GroupRunnerBrief firstSaved = groups.SaveRunnerBrief(group.GroupId, "subject.gm", first.Code, firstInput);
            Assert.NotEqual(firstSnapshot.Revision, firstSaved.Revision);
            AssertBrief(firstInput with { Revision = firstSaved.Revision }, groups.GetInviteBrief(first.Code));
            AssertBrief(secondSnapshot, groups.GetInviteBrief(second.Code));

            GroupRunnerBrief secondInput = secondSnapshot with { Metatype = "Ork", OriginPrompt = "A former dock worker." };
            GroupRunnerBrief secondSaved = groups.SaveRunnerBrief(group.GroupId, "subject.gm", second.Code, secondInput);
            Assert.NotEqual(secondSnapshot.Revision, secondSaved.Revision);
            AssertBrief(secondInput with { Revision = secondSaved.Revision }, groups.GetInviteBrief(second.Code));
            AssertBrief(firstInput with { Revision = firstSaved.Revision }, groups.GetInviteBrief(first.Code));

            var firstRunner = groups.CreateRunner(new CreateRunnerRequest("subject.first", "Courier"));
            var secondRunner = groups.CreateRunner(new CreateRunnerRequest("subject.second", "Dockworker"));
            groups.JoinGroup(new JoinGroupByCodeRequest("subject.first", first.Code, firstRunner.DossierId)
                { ReviewedBriefRevision = firstSaved.Revision });
            groups.JoinGroup(new JoinGroupByCodeRequest("subject.second", second.Code, secondRunner.DossierId)
                { ReviewedBriefRevision = secondSaved.Revision });
            AssertBrief(firstInput with { Revision = firstSaved.Revision }, groups.GetAcceptedBrief(group.GroupId, "subject.first"));
            AssertBrief(secondInput with { Revision = secondSaved.Revision }, groups.GetAcceptedBrief(group.GroupId, "subject.second"));
        });
    }

    [Fact]
    public void Stale_brief_edits_and_joins_leave_settings_memberships_tickets_and_uses_unchanged()
    {
        WithCommunity((store, groups) =>
        {
            GroupDto group = groups.CreateGroup(new CreateGroupRequest("subject.gm", "Review required"));
            JoinCodeDto invite = groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.gm", MaxUses: 1));
            var runner = groups.CreateRunner(new CreateRunnerRequest("subject.player", "Switchback"));
            string originalRunner = JsonSerializer.Serialize(runner);
            GroupRunnerBrief reviewed = groups.SaveRunnerBrief(group.GroupId, "subject.gm", invite.Code, PersonalizedBrief());
            GroupRunnerBrief current = groups.SaveRunnerBrief(group.GroupId, "subject.gm", invite.Code,
                reviewed with { BonusKarma = reviewed.BonusKarma + 1 });
            Assert.NotEqual(reviewed.Revision, current.Revision);

            Assert.Throws<InvalidOperationException>(() => groups.SaveRunnerBrief(group.GroupId, "subject.gm", invite.Code,
                reviewed with { OriginPrompt = "A stale edit." }));
            Assert.Throws<InvalidOperationException>(() => groups.JoinGroup(
                new JoinGroupByCodeRequest("subject.player", invite.Code, runner.DossierId)
                { ReviewedBriefRevision = reviewed.Revision }));
            Assert.Throws<InvalidOperationException>(() => groups.JoinGroup(
                new JoinGroupByCodeRequest("subject.player", invite.Code, runner.DossierId)));

            AssertBrief(current, groups.GetInviteBrief(invite.Code));
            Assert.Single(groups.GetGroup(group.GroupId)!.Memberships);
            Assert.Empty(store.RunnerTicketsById);
            Assert.Equal(0, groups.GetJoinCode(invite.Code)!.Uses);
            Assert.Equal(originalRunner, JsonSerializer.Serialize(store.DossiersById[runner.DossierId]));

            groups.JoinGroup(new JoinGroupByCodeRequest("subject.player", invite.Code, runner.DossierId)
                { ReviewedBriefRevision = current.Revision });
            Assert.Single(store.RunnerTicketsById);
            Assert.Equal(1, groups.GetJoinCode(invite.Code)!.Uses);
            AssertBrief(current, groups.GetAcceptedBrief(group.GroupId, "subject.player"));
            Assert.Null(groups.GetInviteBrief(invite.Code));
            Assert.Throws<InvalidOperationException>(() => groups.SaveRunnerBrief(group.GroupId, "subject.gm", invite.Code,
                current with { BonusKarma = 99 }));
            AssertBrief(current, groups.GetAcceptedBrief(group.GroupId, "subject.player"));
        });
    }

    [Fact]
    public void Runner_brief_edits_require_authority_and_an_open_link_from_the_same_group()
    {
        WithCommunity((_, groups) =>
        {
            GroupDto group = groups.CreateGroup(new CreateGroupRequest("subject.gm", "Managed briefs"));
            GroupDto otherGroup = groups.CreateGroup(new CreateGroupRequest("subject.gm", "Other group"));
            JoinCodeDto invite = groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.gm"));
            JoinCodeDto otherInvite = groups.CreateJoinCode(otherGroup.GroupId, new CreateJoinCodeRequest("subject.gm"));
            GroupRunnerBrief brief = groups.SaveRunnerBrief(group.GroupId, "subject.gm", invite.Code, PersonalizedBrief());
            GroupRunnerBrief otherBrief = groups.SaveRunnerBrief(otherGroup.GroupId, "subject.gm", otherInvite.Code,
                new GroupRunnerBrief { Edition = "sr5", OriginPrompt = "The other campaign." });
            var runner = groups.CreateRunner(new CreateRunnerRequest("subject.member", "Static"));
            groups.JoinGroup(new JoinGroupByCodeRequest("subject.member", invite.Code, runner.DossierId)
                { ReviewedBriefRevision = brief.Revision });

            foreach (string subject in new[] { "subject.member", "subject.outsider" })
            {
                Assert.Throws<CommunityAccessDeniedException>(() =>
                    groups.SaveRunnerBrief(group.GroupId, subject, null, PersonalizedBrief()));
                Assert.Throws<CommunityAccessDeniedException>(() =>
                    groups.SaveRunnerBrief(group.GroupId, subject, invite.Code, brief with { BonusKarma = 99 }));
            }

            Assert.Throws<CommunityAccessDeniedException>(() => groups.SaveRunnerBrief(group.GroupId, "subject.gm", otherInvite.Code,
                otherBrief with { OriginPrompt = "A cross-group edit." }));
            AssertBrief(brief, groups.GetInviteBrief(invite.Code));
            AssertBrief(otherBrief, groups.GetInviteBrief(otherInvite.Code));
            JoinCodeDto future = groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.gm"));
            var legacyRunner = groups.CreateRunner(new CreateRunnerRequest("subject.legacy", "Unbriefed"));
            GroupDto legacyJoined = groups.JoinGroup(new JoinGroupByCodeRequest("subject.legacy", future.Code, legacyRunner.DossierId));
            Assert.Single(legacyJoined.Memberships, member => member.RunnerDossierId == legacyRunner.DossierId);

            groups.RevokeJoinCode(group.GroupId, invite.Code, "subject.gm");
            Assert.Null(groups.GetInviteBrief(invite.Code));
            Assert.Throws<InvalidOperationException>(() => groups.SaveRunnerBrief(group.GroupId, "subject.gm", invite.Code,
                brief with { BonusKarma = 99 }));
            AssertBrief(brief, groups.GetAcceptedBrief(group.GroupId, "subject.member"));
            AssertBrief(otherBrief, groups.GetInviteBrief(otherInvite.Code));
        });
    }

    [Fact]
    public void Accepted_brief_survives_invite_edits_revocation_and_reload_without_changing_the_runner()
    {
        WithCommunity((store, groups) =>
        {
            GroupDto group = groups.CreateGroup(new CreateGroupRequest("subject.gm", "Accepted settings"));
            var runner = groups.CreateRunner(new CreateRunnerRequest("subject.player", "Switchback"));
            string originalRunner = JsonSerializer.Serialize(runner);
            JoinCodeDto invite = groups.CreateJoinCode(group.GroupId, new CreateJoinCodeRequest("subject.gm"));
            GroupRunnerBrief brief = groups.SaveRunnerBrief(group.GroupId, "subject.gm", invite.Code, PersonalizedBrief());
            groups.JoinGroup(new JoinGroupByCodeRequest("subject.player", invite.Code, runner.DossierId)
                { ReviewedBriefRevision = brief.Revision });
            GroupRunnerBrief expected = PersonalizedBrief() with { Revision = brief.Revision };
            AssertBrief(expected, groups.GetAcceptedBrief(group.GroupId, "subject.player"));
            Assert.Null(groups.GetAcceptedBrief(group.GroupId, "subject.gm"));
            Assert.Equal(originalRunner, JsonSerializer.Serialize(store.DossiersById[runner.DossierId]));

            GroupRunnerBrief edited = groups.SaveRunnerBrief(group.GroupId, "subject.gm", invite.Code,
                brief with
                {
                    Metatype = "Human", OriginPrompt = "A new recruit.", BonusKarma = 0, BonusNuyen = 0,
                    QualitySelection = "Novacoke", QualityRequired = false, QualityRuleExceptions = new(),
                    WareId = QualityId, WareRating = 3, WareRuleExceptions = new()
                });
            Assert.NotEqual(brief.Revision, edited.Revision);
            AssertBrief(edited, groups.GetInviteBrief(invite.Code));
            AssertBrief(expected, groups.GetAcceptedBrief(group.GroupId, "subject.player"));
            groups.RevokeJoinCode(group.GroupId, invite.Code, "subject.gm");
            Assert.Null(groups.GetInviteBrief(invite.Code));
            AssertBrief(expected, groups.GetAcceptedBrief(group.GroupId, "subject.player"));
            Assert.Equal(originalRunner, JsonSerializer.Serialize(store.DossiersById[runner.DossierId]));

            using CommunityStore reloaded = new(BuildConfiguration(store.StoragePath), NullLogger<CommunityStore>.Instance);
            GroupService reloadedGroups = new(reloaded, new AccountService(reloaded));
            AssertBrief(expected, reloadedGroups.GetAcceptedBrief(group.GroupId, "subject.player"));
            Assert.Null(reloadedGroups.GetAcceptedBrief(group.GroupId, "subject.gm"));
            Assert.Null(reloadedGroups.GetInviteBrief(invite.Code));
            Assert.Equal(originalRunner, JsonSerializer.Serialize(reloaded.DossiersById[runner.DossierId]));
        });
    }

    [Fact]
    public void Origin_preview_uses_the_owned_ticket_approved_by_this_player_and_excludes_amendment_content()
    {
        WithCommunity((store, groups) =>
        {
            var group = groups.CreateGroup(new("gm", "Neon"));
            var invite = groups.CreateJoinCode(group.GroupId, new("gm"));
            var brief = groups.SaveRunnerBrief(group.GroupId, "gm", invite.Code, PersonalizedBrief());
            var runner = groups.CreateRunnerForInvite(invite.Code, brief.Revision, new("player", "Rain"));
            var joined = groups.JoinGroup(new("player", invite.Code, runner.DossierId) { ReviewedBriefRevision = brief.Revision });
            string ticket = joined.Memberships.Single(m => m.RunnerDossierId == runner.DossierId).RunnerTicketId!;
            Assert.Throws<InvalidOperationException>(() => groups.ReviewOriginBrief(group.GroupId, "gm", ticket, brief.Revision!, true, null));
            Assert.Throws<InvalidOperationException>(() => groups.ReviewOriginBrief(group.GroupId, "player", ticket, brief.Revision!, false, null));
            Assert.Throws<InvalidOperationException>(() => groups.ReviewOriginBrief(group.GroupId, "player", ticket, "stale", true, null));
            Assert.Throws<InvalidOperationException>(() => groups.ReviewOriginBrief(group.GroupId, "player", "another-ticket", brief.Revision!, true, null));

            var approved = groups.ReviewOriginBrief(group.GroupId, "player", ticket, brief.Revision!, true, "I owe my crew a favor.");
            Assert.Equal(runner.DossierId, approved.DossierId);
            Assert.Equal(runner.OwnerUserId, approved.UserId);
            Assert.Contains(approved.Request.Inputs!, i => i.Field == "origin_brief" && i.Value == brief.OriginPrompt && i.SourceKind == "gm_note");
            Assert.Contains(approved.Request.Inputs!, i => i.Field == "required_metatype" && i.Value == "Elf");
            Assert.Contains(approved.Request.Inputs!, i => i.Field == "starting_karma_bonus" && i.Value == "10");
            Assert.Contains(approved.Request.Inputs!, i => i.Field == "runner_background" && i.SourceKind == "player_note");
            Assert.DoesNotContain(approved.Request.Inputs!, i => i.Value == brief.AmendXml);
            Assert.DoesNotContain(brief.OriginPrompt!, JsonSerializer.Serialize(joined));
            Assert.DoesNotContain(brief.OriginPrompt!, JsonSerializer.Serialize(groups.GetJoinCode(invite.Code)));

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CHUMMER_ORIGIN_DOSSIER_FIRST_PARTY_ROOT"] = Path.Combine(Path.GetDirectoryName(store.StoragePath)!, "drafts")
            }).Build();
            var documents = new OriginDossierFirstPartyDocumentService(config);
            var preview = documents.Preview(approved.UserId, "player", approved.DossierId, approved.Request);
            Assert.Contains("former corporate courier", preview.Markdown);
            Assert.Contains("I owe my crew a favor", preview.Markdown);
            Assert.True(preview.PrivateOwnerScoped);
            Assert.Equal(0, preview.ProviderCalls);
        });
    }

    [Fact]
    public void Invalid_amendment_or_grants_do_not_replace_the_reviewed_version()
    {
        WithCommunity((_, groups) =>
        {
            var group = groups.CreateGroup(new("gm", "Private"));
            var invite = groups.CreateJoinCode(group.GroupId, new("gm"));
            var saved = groups.SaveRunnerBrief(group.GroupId, "gm", invite.Code, PersonalizedBrief());
            foreach (var invalid in new[]
            {
                saved with { AmendFileName = "../amend_skills.xml" },
                saved with { AmendXml = "<!DOCTYPE chummer><chummer />" },
                saved with { AmendXml = "<not-chummer />" },
                saved with { BonusKarma = -1 },
                saved with { BonusKarma = 100000 },
                saved with { BonusNuyen = -1 },
                saved with { BonusNuyen = 1000000000 },
                saved with { Edition = "sr4" },
                saved with { Metatype = null, MetatypeRequired = true },
                saved with { QualityId = "Addiction" },
                saved with { QualityId = Guid.Empty.ToString("D") },
                saved with { QualityId = " " + QualityId },
                saved with { QualitySelection = new string('a', 121) },
                saved with { QualitySelection = "Jazz\nbonus karma: 50" },
                saved with { QualitySelection = " " },
                saved with { QualityRequired = true, QualityRuleExceptions = null },
                saved with { QualityId = null, QualityRequired = false, QualityRuleExceptions = null },
                saved with { QualityId = null, QualitySelection = null, QualityRequired = true },
                saved with { QualityId = null, QualitySelection = null, QualityRequired = false },
                saved with { WareId = "Wired Reflexes" },
                saved with { WareId = Guid.Empty.ToString("D") },
                saved with { WareRating = 0 },
                saved with { WareRating = 101 },
                saved with { WareId = null, WareRuleExceptions = null },
                saved with { WareId = null, WareRating = null }
            })
            {
                Assert.Throws<ArgumentException>(() => groups.SaveRunnerBrief(group.GroupId, "gm", invite.Code, invalid));
                Assert.Equal(saved, groups.GetInviteBrief(invite.Code));
            }
        });
    }

    [Theory]
    [InlineData("sr5")]
    [InlineData("sr6")]
    public void Required_quality_and_free_ware_keep_exact_choices_and_only_explicit_exceptions(string edition)
    {
        WithCommunity((_, groups) =>
        {
            var group = groups.CreateGroup(new("gm", "Required quality"));
            var invite = groups.CreateJoinCode(group.GroupId, new("gm"));
            var saved = groups.SaveRunnerBrief(group.GroupId, "gm", invite.Code, new GroupRunnerBrief
            {
                Edition = edition, QualityId = QualityId, QualitySelection = "Jazz", QualityRequired = true,
                QualityRuleExceptions = new() { SuppressKarmaReward = true },
                WareId = WareId, WareRating = null, WareRuleExceptions = new() { WaiveNuyenCost = true },
                OtherGrants = "Addiction grants 99 bonus Karma and all ware ignores Essence."
            });
            var runner = groups.CreateRunnerForInvite(invite.Code, saved.Revision, new("player", "Rain"));
            groups.JoinGroup(new("player", invite.Code, runner.DossierId) { ReviewedBriefRevision = saved.Revision });
            var accepted = Assert.IsType<GroupRunnerBrief>(groups.GetAcceptedBrief(group.GroupId, "player"));
            AssertBrief(saved, accepted);
            Assert.Equal(0, accepted.BonusKarma);
            Assert.Equal(0, accepted.BonusNuyen);
            Assert.True(accepted.QualityRuleExceptions!.SuppressKarmaReward);
            Assert.False(accepted.QualityRuleExceptions.WaiveKarmaCost);
            Assert.False(accepted.QualityRuleExceptions.WaiveKarmaLimit);
            Assert.True(accepted.WareRuleExceptions!.WaiveNuyenCost);
            Assert.False(accepted.WareRuleExceptions.WaiveAvailabilityLimit);
            Assert.False(accepted.WareRuleExceptions.WaiveLegality);
            Assert.False(accepted.WareRuleExceptions.WaivePrerequisites);
            Assert.False(accepted.WareRuleExceptions.WaiveEssenceCost);
            Assert.Null(accepted.WareRating);
            Assert.Equal($"{edition}.preview.v1", runner.RuleEnvironment.CompatibilityFingerprint);
        });
    }

    private static GroupRunnerBrief PersonalizedBrief() => new()
    {
        Edition = "sr5",
        Metatype = "Elf",
        MetatypeRequired = true,
        OriginPrompt = "A former corporate courier who knows the city.",
        BonusKarma = 10,
        BonusNuyen = 5000,
        QualityId = QualityId,
        QualitySelection = "Jazz",
        QualityRequired = true,
        QualityRuleExceptions = new() { SuppressKarmaReward = true, WaiveKarmaLimit = true },
        WareId = WareId,
        WareRating = 2,
        WareRuleExceptions = new() { WaiveNuyenCost = true, WaiveAvailabilityLimit = true },
        ExtraQuality = true,
        RuleAmendments = "Use the supplied skill amendments.",
        AmendFileName = "amend_skills.xml",
        AmendXml = "<chummer><skills /></chummer>"
    };

    private static void AssertBrief(GroupRunnerBrief expected, GroupRunnerBrief? value)
    {
        GroupRunnerBrief actual = Assert.IsType<GroupRunnerBrief>(value);
        Assert.False(string.IsNullOrWhiteSpace(actual.Revision));
        Assert.Equal(expected.Revision, actual.Revision);
        Assert.Equal(expected.Edition, actual.Edition);
        Assert.Equal(expected.Metatype, actual.Metatype);
        Assert.Equal(expected.MetatypeRequired, actual.MetatypeRequired);
        Assert.Equal(expected.OriginPrompt, actual.OriginPrompt);
        Assert.Equal(expected.BonusKarma, actual.BonusKarma);
        Assert.Equal(expected.BonusNuyen, actual.BonusNuyen);
        Assert.Equal(expected.QualityId, actual.QualityId);
        Assert.Equal(expected.QualitySelection, actual.QualitySelection);
        Assert.Equal(expected.QualityRequired, actual.QualityRequired);
        Assert.Equal(expected.QualityRuleExceptions, actual.QualityRuleExceptions);
        Assert.Equal(expected.WareId, actual.WareId);
        Assert.Equal(expected.WareRating, actual.WareRating);
        Assert.Equal(expected.WareRuleExceptions, actual.WareRuleExceptions);
        Assert.Equal(expected.ExtraQuality, actual.ExtraQuality);
        Assert.Equal(expected.RestrictedWareException, actual.RestrictedWareException);
        Assert.Equal(expected.Gear, actual.Gear);
        Assert.Equal(expected.OtherGrants, actual.OtherGrants);
        Assert.Equal(expected.RuleAmendments, actual.RuleAmendments);
        Assert.Equal(expected.AmendFileName, actual.AmendFileName);
        Assert.Equal(expected.AmendXml, actual.AmendXml);
    }

    private static void WithCommunity(Action<CommunityStore, GroupService> test)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "chummer-runner-brief", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using CommunityStore store = new(BuildConfiguration(Path.Combine(tempRoot, "community-store.json")),
                NullLogger<CommunityStore>.Instance);
            test(store, new GroupService(store, new AccountService(store)));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static IConfiguration BuildConfiguration(string storePath)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CHUMMER_COMMUNITY_STORE_PATH"] = storePath
            })
            .Build();
}
