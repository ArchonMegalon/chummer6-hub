using Chummer.Run.Api.Services.Community;
using Chummer.Run.Contracts.Community;
using Chummer.Storage.Teable;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using System.Threading;
using Xunit;

namespace Chummer.Tests;

public sealed class IdentityLinkServiceTests
{
    [Fact]
    public void ProductLiftUsesOneStoreSnapshot()
    {
        int CountReads(bool explicitLease)
        {
            using var remote = new TeableRevisionStoreTests.Remote();
            using EmailFixture fixture = new(remote);
            fixture.Links.AcceptVerifiedEmailSignIn("subject.member", "Runner", "runner@example.com");
            int before = remote.GetRequests;
            using var lease = explicitLease ? fixture.Store.Enter() : null;
            Assert.NotNull(fixture.Links.ResolveProductLiftMember("subject.member", "runner@example.com"));
            return remote.GetRequests - before;
        }
        int oneLease = CountReads(true);
        Assert.True(oneLease > 0);
        Assert.Equal(oneLease, CountReads(false));
    }

    [Theory]
    [InlineData("runner@example.com", true)]
    [InlineData("other@example.com", false)]
    public void ProductLiftRequiresEmailAndGoogleProofsToAgree(string googleEmail, bool accepted)
    {
        using EmailFixture fixture = new();
        fixture.Links.AcceptVerifiedEmailSignIn("subject.member", "Runner", "runner@example.com");
        fixture.Links.LinkExternalIdentity(new("subject.member", "google", "google-member", googleEmail));
        Assert.Equal(accepted, fixture.Links.ResolveProductLiftMember("subject.member", "runner@example.com").HasValue);
    }

    [Fact]
    public void ProductLiftIgnoresUnverifiedProfileEmailAndPendingClaims()
    {
        using EmailFixture fixture = new();
        new AccountService(fixture.Store).EnsureUser("subject.member", "Runner", "runner@example.com");
        Assert.Null(fixture.Links.ResolveProductLiftMember("subject.member", "runner@example.com"));
        fixture.Links.LinkEmail(new("subject.other", "runner@example.com"));
        fixture.Links.AcceptVerifiedEmailSignIn("subject.member", "Runner", "runner@example.com");
        Assert.NotNull(fixture.Links.ResolveProductLiftMember("subject.member", "runner@example.com"));
    }

    [Theory]
    [InlineData("wrong-policy")]
    [InlineData("wrong-provider")]
    [InlineData("subject-conflict")]
    public void ProductLiftRejectsInvalidGoogleProof(string corruption)
    {
        using EmailFixture fixture = new();
        var link = fixture.Links.LinkExternalIdentity(new("subject.member", "google", "google-member", "runner@example.com"));
        using (fixture.Store.Enter())
        {
            if (corruption == "subject-conflict")
                fixture.Store.LinkedIdentities.Add(link with
                {
                    IdentityLinkId = "idl.conflict", UserId = "usr.missing", DisplayLabel = "other@example.com"
                });
            else fixture.Store.LinkedIdentities[0] = corruption == "wrong-policy"
                ? link with { VerificationPolicy = "required" }
                : link with { Provider = "facebook" };
        }
        Assert.Null(fixture.Links.ResolveProductLiftMember("subject.member", "runner@example.com"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProductLiftResolvesRealVerifiedLinksWithoutMutating(bool google)
    {
        using EmailFixture fixture = new();
        var account = new AccountService(fixture.Store).EnsureUser("subject.member", "Safe Runner");
        var link = google
            ? fixture.Links.LinkExternalIdentity(new("subject.member", "google", "google-member", "runner@example.com", true))
            : fixture.Links.LinkEmail(new("subject.member", "runner@example.com"));
        if (!google) fixture.Links.ConfirmIdentityLink(new("subject.member", link.IdentityLinkId));
        string users = JsonSerializer.Serialize(fixture.Store.UsersById);
        string links = JsonSerializer.Serialize(fixture.Store.LinkedIdentities);
        byte[] bytes = File.ReadAllBytes(fixture.Store.StoragePath);

        var member = fixture.Links.ResolveProductLiftMember("subject.member", "RUNNER@example.com");

        Assert.NotNull(member);
        Assert.Equal((account.UserId, "runner@example.com", "Safe Runner"), member.Value);
        Assert.Equal(users, JsonSerializer.Serialize(fixture.Store.UsersById));
        Assert.Equal(links, JsonSerializer.Serialize(fixture.Store.LinkedIdentities));
        Assert.Equal(bytes, File.ReadAllBytes(fixture.Store.StoragePath));
        Assert.Null(fixture.Links.ResolveProductLiftMember("subject.missing", "runner@example.com"));
        Assert.Equal(users, JsonSerializer.Serialize(fixture.Store.UsersById));
    }

    [Theory]
    [InlineData("email", "pending_verification", true)]
    [InlineData("email", "verified", false)]
    [InlineData("email", "revoked", true)]
    [InlineData("google", "verified", true)]
    [InlineData("google", "PROVIDER_BACKED", true)]
    [InlineData("google", "provider_backed", false)]
    [InlineData("google", "revoked", true)]
    public void ProductLiftRequiresTimestampedVerification(string provider, string status, bool timestamp)
    {
        using EmailFixture fixture = new();
        var link = provider == "email"
            ? fixture.Links.LinkEmail(new("subject.member", "runner@example.com"))
            : fixture.Links.LinkExternalIdentity(new("subject.member", "google", "google-member", "runner@example.com"));
        fixture.SetState(link, status, timestamp);
        Assert.Null(fixture.Links.ResolveProductLiftMember("subject.member", "runner@example.com"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("changed@example.com")]
    [InlineData("Runner <runner@example.com>")]
    public void ProductLiftRequiresMatchingFreshEmail(string? email)
    {
        using EmailFixture fixture = new();
        fixture.Links.AcceptVerifiedEmailSignIn("subject.member", "Runner", "runner@example.com");
        Assert.Null(fixture.Links.ResolveProductLiftMember("subject.member", email));
    }

    [Theory]
    [InlineData("Runner <runner@example.com>")]
    [InlineData("runner@example.com.extra")]
    [InlineData("Runner")]
    public void ProductLiftDoesNotExtractEmailFromGoogleLabel(string label)
    {
        using EmailFixture fixture = new();
        fixture.Links.LinkExternalIdentity(new("subject.member", "google", "google-member", label));
        Assert.Null(fixture.Links.ResolveProductLiftMember("subject.member", "runner@example.com"));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("competing")]
    [InlineData("dangling")]
    [InlineData("erased")]
    [InlineData("wrong-subject")]
    [InlineData("different-email")]
    public void ProductLiftRejectsAmbiguousOrStaleOwnership(string corruption)
    {
        using EmailFixture fixture = new();
        fixture.Links.AcceptVerifiedEmailSignIn("subject.member", "Runner", "runner@example.com");
        var link = Assert.Single(fixture.Store.LinkedIdentities);
        using (fixture.Store.Enter())
        {
            if (corruption == "erased") fixture.Store.UsersById.Remove(link.UserId);
            else if (corruption == "wrong-subject")
                fixture.Store.UsersById[link.UserId] = fixture.Store.UsersById[link.UserId] with { SubjectId = "subject.other" };
            else
            {
                string owner = corruption == "competing"
                    ? new AccountService(fixture.Store).EnsureUser("subject.other").UserId
                    : corruption == "dangling" ? "usr.missing" : link.UserId;
                fixture.Store.LinkedIdentities.Add(link with
                {
                    IdentityLinkId = "idl.conflicting", UserId = owner,
                    ProviderSubject = corruption == "different-email" ? "other@example.com" : link.ProviderSubject
                });
            }
        }
        Assert.Null(fixture.Links.ResolveProductLiftMember("subject.member", "runner@example.com"));
    }

    [Theory]
    [InlineData("runner@example.com", "SafeHandle", "SafeHandle")]
    [InlineData("subject.member", "runner@example.com", "Chummer member")]
    [InlineData("Runner", "SafeHandle", "Runner")]
    public void ProductLiftUsesSafeAccountName(string displayName, string handle, string expected)
    {
        using EmailFixture fixture = new();
        fixture.Links.AcceptVerifiedEmailSignIn("subject.member", "Runner", "runner@example.com");
        var link = Assert.Single(fixture.Store.LinkedIdentities);
        using (fixture.Store.Enter())
            fixture.Store.UsersById[link.UserId] = fixture.Store.UsersById[link.UserId] with { DisplayName = displayName, Handle = handle };
        Assert.Equal(expected, fixture.Links.ResolveProductLiftMember("subject.member", "runner@example.com")?.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AccountAndIdentityUseOneStoreSnapshot(bool createLink)
    {
        // A second outer read would let deletion change the account between
        // its lookup and the link operation. Compare to one explicit lease.
        int CountReads(bool explicitLease)
        {
            using var remote = new TeableRevisionStoreTests.Remote();
            using EmailFixture fixture = new(remote);
            new AccountService(fixture.Store).EnsureUser("subject.snapshot");
            int before = remote.GetRequests;
            using var lease = explicitLease ? fixture.Store.Enter() : null;
            if (createLink) fixture.Links.LinkEmail(new("subject.snapshot", "pending@example.invalid"));
            else fixture.Links.GetSummary("subject.snapshot");
            return remote.GetRequests - before;
        }

        int oneLease = CountReads(true);
        Assert.True(oneLease > 0);
        Assert.Equal(oneLease, CountReads(false));
    }

    [Theory]
    [InlineData("pending_verification", false)]
    [InlineData("pending_verification", true)]
    [InlineData("revoked", true)]
    [InlineData("REVOKED", true)]
    [InlineData("verified", false)]
    public void EmailOwnershipLookupSkipsUnverifiedAndRevokedLinks(string status, bool hasVerificationTime)
    {
        using EmailFixture fixture = new();
        LinkedIdentityDto unowned = fixture.Links.LinkEmail(new("subject.pending", "runner@example.com"));
        fixture.SetState(unowned, status, hasVerificationTime);

        Assert.Null(fixture.Links.FindLinkedIdentity("email", " RUNNER@example.com "));
        Assert.Null(fixture.Links.FindLinkedIdentityForUser(unowned.UserId, "EMAIL"));

        LinkedIdentityDto owner = fixture.Links.LinkEmail(new("subject.owner", "runner@example.com"));
        owner = fixture.Links.ConfirmIdentityLink(new("subject.owner", owner.IdentityLinkId));

        Assert.Equal(owner.IdentityLinkId, fixture.Links.FindLinkedIdentity("EMAIL", "runner@example.com")?.IdentityLinkId);
        Assert.Equal(owner.IdentityLinkId, fixture.Links.FindLinkedIdentityForUser(owner.UserId, "email")?.IdentityLinkId);
    }

    [Fact]
    public void EmailLookupForUserSkipsPendingAddressBeforeVerifiedAddress()
    {
        using EmailFixture fixture = new();
        fixture.Links.LinkEmail(new("subject.owner", "pending@example.com"));
        LinkedIdentityDto owner = fixture.Links.LinkEmail(new("subject.owner", "verified@example.com"));
        fixture.Links.ConfirmIdentityLink(new("subject.owner", owner.IdentityLinkId));

        Assert.Equal(owner.IdentityLinkId, fixture.Links.FindLinkedIdentityForUser(owner.UserId, "email")?.IdentityLinkId);
    }

    [Fact]
    public async Task CompetingEmailConfirmationsPersistOnlyOneOwner()
    {
        using EmailFixture fixture = new();
        LinkedIdentityDto first = fixture.Links.LinkEmail(new("subject.first", "runner@example.com"));
        LinkedIdentityDto second = fixture.Links.LinkEmail(new("subject.second", "RUNNER@example.com"));

        Exception?[] outcomes = await Task.WhenAll(
            Task.Run(() => Record.Exception(() => fixture.Links.ConfirmIdentityLink(new("subject.first", first.IdentityLinkId)))),
            Task.Run(() => Record.Exception(() => fixture.Links.ConfirmIdentityLink(new("subject.second", second.IdentityLinkId)))));

        Assert.Single(outcomes, outcome => outcome is null);
        Assert.IsType<InvalidOperationException>(Assert.Single(outcomes, outcome => outcome is not null));
        using CommunityStore reloaded = new(BuildConfiguration(fixture.Root), NullLogger<CommunityStore>.Instance);
        LinkedIdentityDto verified = Assert.Single(reloaded.LinkedIdentities, link => link.Status == "verified");
        Assert.NotNull(verified.VerifiedAtUtc);
        Assert.Null(Assert.Single(reloaded.LinkedIdentities, link => link.Status == "pending_verification").VerifiedAtUtc);
        Assert.Equal(verified.IdentityLinkId, fixture.Links.FindLinkedIdentity("email", "runner@example.com")?.IdentityLinkId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FailedEmailConfirmationRestoresStateBeforeUnrelatedSaveAndReload(
        bool viaEmailCallback, bool profileNeedsNormalization)
    {
        using EmailFixture fixture = new();
        LinkedIdentityDto pending = fixture.Links.LinkEmail(new("subject.owner", "runner@example.com", MakePrimary: true));
        LinkedIdentityDto competing = fixture.Links.LinkEmail(new("subject.competing", "RUNNER@example.com"));
        using (fixture.Store.Enter())
        {
            if (profileNeedsNormalization)
            {
                fixture.Store.UsersById[pending.UserId] = fixture.Store.UsersById[pending.UserId] with { Timezone = "" };
                fixture.Store.PersistLocked();
            }
        }

        var usersBefore = fixture.Store.UsersById.ToArray();
        var subjectsBefore = fixture.Store.UserIdBySubjectId.ToArray();
        var identitiesBefore = fixture.Store.LinkedIdentities.ToArray();
        string accountBefore = JsonSerializer.Serialize(fixture.Store.UsersById[pending.UserId]);
        byte[] persistedBefore = File.ReadAllBytes(fixture.Store.StoragePath);
        // A directory at the staging-file path makes the local write fail
        // before it can replace the authoritative snapshot, even when run as root.
        string blockedWritePath = fixture.Store.StoragePath + ".tmp";
        Directory.CreateDirectory(blockedWritePath);
        try
        {
            Exception? failure = Record.Exception(() =>
                ConfirmEmailIdentity(fixture.Links, "subject.owner", pending, viaEmailCallback));
            Assert.True(failure is IOException or UnauthorizedAccessException,
                $"Expected an injected local write failure, got {failure}");
        }
        finally
        {
            Directory.Delete(blockedWritePath);
        }

        Assert.Equal(usersBefore, fixture.Store.UsersById.ToArray());
        Assert.Equal(subjectsBefore, fixture.Store.UserIdBySubjectId.ToArray());
        Assert.Equal(identitiesBefore, fixture.Store.LinkedIdentities.ToArray());
        Assert.Equal(persistedBefore, File.ReadAllBytes(fixture.Store.StoragePath));
        Assert.Null(fixture.Links.FindLinkedIdentity("email", "runner@example.com"));
        Assert.Null(fixture.Links.FindLinkedIdentityForUser(pending.UserId, "email"));

        new AccountService(fixture.Store).EnsureUser("subject.unrelated", "Unrelated runner");
        Assert.Equal(identitiesBefore, fixture.Store.LinkedIdentities.ToArray());
        Assert.Equal(accountBefore, JsonSerializer.Serialize(fixture.Store.UsersById[pending.UserId]));

        using CommunityStore reloaded = new(BuildConfiguration(fixture.Root), NullLogger<CommunityStore>.Instance);
        AccountService accounts = new(reloaded);
        IdentityLinkService links = new(reloaded, accounts);
        Assert.NotNull(accounts.GetBySubject("subject.unrelated"));
        Assert.Equal(accountBefore, JsonSerializer.Serialize(accounts.GetBySubject("subject.owner")));
        Assert.Equal(identitiesBefore, reloaded.LinkedIdentities.ToArray());
        Assert.Null(links.FindLinkedIdentity("email", "runner@example.com"));
        Assert.Null(links.FindLinkedIdentityForUser(pending.UserId, "email"));

        // Failed confirmation must neither reserve the address nor prevent
        // another pending request from becoming its sole verified owner.
        LinkedIdentityDto verified = links.ConfirmIdentityLink(new("subject.competing", competing.IdentityLinkId));
        Assert.Equal("verified", verified.Status);
        Assert.Equal(verified.IdentityLinkId, links.FindLinkedIdentity("email", "runner@example.com")?.IdentityLinkId);
        Assert.Throws<InvalidOperationException>(() =>
            ConfirmEmailIdentity(links, "subject.owner", pending, viaEmailCallback));
        Assert.Equal(pending, reloaded.LinkedIdentities.Single(link => link.IdentityLinkId == pending.IdentityLinkId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UncertainEmailConfirmationRequiresColdReconciliationWithoutReplay(bool viaEmailCallback)
    {
        using var remote = new TeableRevisionStoreTests.Remote();
        using EmailFixture fixture = new(remote);
        CommunityStore store = fixture.Store;
        AccountService accounts = new(store);
        IdentityLinkService links = fixture.Links;
        LinkedIdentityDto pending = links.LinkEmail(new("subject.owner", "runner@example.com", MakePrimary: true));
        LinkedIdentityDto competing = links.LinkEmail(new("subject.competing", "runner@example.com"));
        string accountBefore = JsonSerializer.Serialize(accounts.GetBySubject("subject.owner"));
        int headPostsBefore = remote.HeadPosts;

        remote.CommitThenFailHard = true;
        Assert.Throws<TeableRequestFailureException>(() =>
            ConfirmEmailIdentity(links, "subject.owner", pending, viaEmailCallback));
        Assert.Equal(headPostsBefore + 1, remote.HeadPosts);
        Assert.Equal(pending, store.LinkedIdentities.Single(link => link.IdentityLinkId == pending.IdentityLinkId));
        Assert.Equal(accountBefore, JsonSerializer.Serialize(store.UsersById[pending.UserId]));

        int readsAfterFailure = remote.GetRequests;
        Assert.Throws<InvalidOperationException>(() => links.FindLinkedIdentity("email", "runner@example.com"));
        Assert.Throws<InvalidOperationException>(() => accounts.EnsureUser("subject.unrelated"));
        Assert.Throws<InvalidOperationException>(() =>
            ConfirmEmailIdentity(links, "subject.owner", pending, viaEmailCallback));
        Assert.Throws<InvalidOperationException>(() => store.PersistLocked());
        Assert.Equal(readsAfterFailure, remote.GetRequests);
        Assert.Equal(headPostsBefore + 1, remote.HeadPosts);

        using CommunityStore reloaded = new(fixture.Configuration, NullLogger<CommunityStore>.Instance, remote.Store());
        AccountService reloadedAccounts = new(reloaded);
        IdentityLinkService reloadedLinks = new(reloaded, reloadedAccounts);
        LinkedIdentityDto verified = Assert.Single(reloaded.LinkedIdentities, link => link.Status == "verified");
        Assert.Equal(pending.IdentityLinkId, verified.IdentityLinkId);
        Assert.NotNull(verified.VerifiedAtUtc);
        Assert.Equal(accountBefore, JsonSerializer.Serialize(reloadedAccounts.GetBySubject("subject.owner")));
        Assert.Equal(verified.IdentityLinkId, reloadedLinks.FindLinkedIdentity("email", "runner@example.com")?.IdentityLinkId);
        Assert.Throws<InvalidOperationException>(() =>
            reloadedLinks.ConfirmIdentityLink(new("subject.competing", competing.IdentityLinkId)));
        Assert.Equal(headPostsBefore + 1, remote.HeadPosts);

        reloadedAccounts.EnsureUser("subject.unrelated", "Unrelated runner");
        using CommunityStore final = new(fixture.Configuration, NullLogger<CommunityStore>.Instance, remote.Store());
        Assert.NotNull(new AccountService(final).GetBySubject("subject.unrelated"));
        Assert.Equal(verified, Assert.Single(final.LinkedIdentities, link => link.Status == "verified"));
        Assert.Equal(competing, Assert.Single(final.LinkedIdentities, link => link.Status == "pending_verification"));
        Assert.Equal(headPostsBefore + 2, remote.HeadPosts);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "community-store.json")));
    }

    [Fact]
    public void EmailConfirmationRemainsBoundToAccountAndLinkId()
    {
        using EmailFixture fixture = new();
        LinkedIdentityDto pending = fixture.Links.LinkEmail(new("subject.owner", "runner@example.com"));

        Assert.Throws<KeyNotFoundException>(() => fixture.Links.ConfirmIdentityLink(new("subject.other", pending.IdentityLinkId)));
        Assert.Null(new AccountService(fixture.Store).GetBySubject("subject.other"));
        Assert.Throws<InvalidOperationException>(() => fixture.Links.ConfirmEmailLink("subject.other", "runner@example.com", pending.IdentityLinkId));
        Assert.Throws<InvalidOperationException>(() => fixture.Links.ConfirmEmailLink("subject.owner", "different@example.com", pending.IdentityLinkId));
        Assert.Equal(pending, Assert.Single(fixture.Store.LinkedIdentities));

        LinkedIdentityDto verified = fixture.Links.ConfirmEmailLink("subject.owner", " RUNNER@example.com ", pending.IdentityLinkId);
        Assert.Equal(pending.IdentityLinkId, verified.IdentityLinkId);
        Assert.Equal("verified", verified.Status);
    }

    [Fact]
    public void RelinkingRevokedEmailRequiresFreshLinkAndCannotConfirmOldId()
    {
        using EmailFixture fixture = new();
        LinkedIdentityDto old = fixture.Links.LinkEmail(new("subject.owner", "runner@example.com"));
        fixture.SetState(old, "revoked", hasVerificationTime: true);

        Assert.Throws<InvalidOperationException>(() => fixture.Links.ConfirmIdentityLink(new("subject.owner", old.IdentityLinkId)));
        Assert.Throws<InvalidOperationException>(() => fixture.Links.ConfirmEmailLink("subject.owner", "runner@example.com", old.IdentityLinkId));
        LinkedIdentityDto fresh = fixture.Links.LinkEmail(new("subject.owner", "runner@example.com"));
        Assert.NotEqual(old.IdentityLinkId, fresh.IdentityLinkId);
        Assert.Equal("pending_verification", fresh.Status);
        Assert.Null(fresh.VerifiedAtUtc);
        Assert.Null(fixture.Links.FindLinkedIdentity("email", "runner@example.com"));
        Assert.Throws<InvalidOperationException>(() => fixture.Links.ConfirmIdentityLink(new("subject.owner", old.IdentityLinkId)));

        fixture.Links.ConfirmIdentityLink(new("subject.owner", fresh.IdentityLinkId));
        Assert.Equal("revoked", fixture.Store.LinkedIdentities.Single(link => link.IdentityLinkId == old.IdentityLinkId).Status);
        Assert.Equal(fresh.IdentityLinkId, fixture.Links.FindLinkedIdentity("email", "runner@example.com")?.IdentityLinkId);
    }

    [Fact]
    public void RelinkingVerifiedEmailPreservesOwnershipAndVerificationTime()
    {
        using EmailFixture fixture = new();
        LinkedIdentityDto link = fixture.Links.LinkEmail(new("subject.owner", "runner@example.com"));
        LinkedIdentityDto verified = fixture.Links.ConfirmIdentityLink(new("subject.owner", link.IdentityLinkId));

        LinkedIdentityDto repeated = fixture.Links.LinkEmail(new("subject.owner", "RUNNER@example.com", MakePrimary: true));

        Assert.Equal(verified.IdentityLinkId, repeated.IdentityLinkId);
        Assert.Equal(verified.VerifiedAtUtc, repeated.VerifiedAtUtc);
        Assert.Equal("verified", repeated.Status);
        Assert.True(repeated.IsPrimary);
    }

    [Theory]
    [InlineData("google")]
    [InlineData("facebook")]
    [InlineData("telegram")]
    public void EmailOwnershipChangePreservesExternalIdentityLookupAndUniqueness(string provider)
    {
        using EmailFixture fixture = new();
        LinkedIdentityDto link = fixture.Links.LinkExternalIdentity(new("subject.owner", provider, "provider-subject"));

        Assert.Equal(link.IdentityLinkId, fixture.Links.FindLinkedIdentity(provider, "provider-subject")?.IdentityLinkId);
        Assert.Equal(link.IdentityLinkId, fixture.Links.FindLinkedIdentityForUser(link.UserId, provider)?.IdentityLinkId);
        Assert.Throws<InvalidOperationException>(() => fixture.Links.LinkExternalIdentity(new("subject.other", provider, "provider-subject")));
    }

    [Fact]
    public void LinkChannelAcceptsWhatsappOfficialBusiness()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.whatsapp.runner", "Runner Prime", "runner@example.com");

            ChannelLinkDto link = links.LinkChannel(new LinkChannelRequest("subject.whatsapp.runner", "whatsapp_official_business", "+436647916419", true));

            Assert.Equal("whatsapp_official_business", link.ChannelKind);
            Assert.True(link.OfficialChannel);
            Assert.Equal("linked", link.Status);
            Assert.Equal("436647916419", link.DisplayLabel);
            Assert.Contains("WhatsApp", link.Note ?? string.Empty);
            Assert.Equal("ai_support_only", link.Purpose);
            Assert.Contains("what questions", link.AiSupportOpeningPrompt, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("AI support", store.ChannelLinks[0].Note ?? string.Empty);
            Assert.Contains("support outreach", store.ChannelLinks[0].Note ?? string.Empty);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void LinkChannelUsesConfiguredWhatsappDefaults()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(
                tempRoot,
                new Dictionary<string, string?>
                {
                    ["CHUMMER_IDENTITY_LINK_ORCHESTRATOR_BRAIN"] = "Mistral",
                    ["CHUMMER_IDENTITY_LINK_OFFICIAL_COMPANION_CHANNEL"] = "whatsapp_official_business",
                    ["CHUMMER_IDENTITY_LINK_WHATSAPP_SUPPORT_PURPOSE"] = "support_questions_only",
                    ["CHUMMER_IDENTITY_LINK_WHATSAPP_SUPPORT_OPENING_PROMPT"] = "Bitte stelle zuerst Sicherheitsfragen.",
                    ["CHUMMER_IDENTITY_LINK_WHATSAPP_SUPPORT_NOTE"] = "Use this custom support note."
                }),
                NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts, BuildConfiguration(
                tempRoot,
                new Dictionary<string, string?>
                {
                    ["CHUMMER_IDENTITY_LINK_ORCHESTRATOR_BRAIN"] = "Mistral",
                    ["CHUMMER_IDENTITY_LINK_OFFICIAL_COMPANION_CHANNEL"] = "whatsapp_official_business",
                    ["CHUMMER_IDENTITY_LINK_WHATSAPP_SUPPORT_PURPOSE"] = "support_questions_only",
                    ["CHUMMER_IDENTITY_LINK_WHATSAPP_SUPPORT_OPENING_PROMPT"] = "Bitte stelle zuerst Sicherheitsfragen.",
                    ["CHUMMER_IDENTITY_LINK_WHATSAPP_SUPPORT_NOTE"] = "Use this custom support note."
                }));
            accounts.EnsureUserWithStatus("subject.whatsapp.configured", "Configured Runner", "runner2@example.com");

            AccountLinkSummaryDto summary = links.GetSummary("subject.whatsapp.configured");
            Assert.Equal("Mistral", summary.OrchestratorBrain);
            Assert.Equal("whatsapp_official_business", summary.OfficialCompanionChannel);

            ChannelLinkDto link = links.LinkChannel(new LinkChannelRequest("subject.whatsapp.configured", "whatsapp_official_business", "+436647916419", true));

            Assert.Equal("support_questions_only", link.Purpose);
            Assert.Equal("Bitte stelle zuerst Sicherheitsfragen.", link.AiSupportOpeningPrompt);
            Assert.Contains("Use this custom support note.", link.Note ?? string.Empty);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void LinkChannelWithoutHandleKeepsNonNullDisplayLabel()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.telegram.runner", "Runner Prime", "runner@example.com");

            ChannelLinkDto link = links.LinkChannel(new LinkChannelRequest("subject.telegram.runner", "telegram_official_bot"));

            Assert.Equal("telegram_official_bot", link.DisplayLabel);
            Assert.False(string.IsNullOrWhiteSpace(store.ChannelLinks[0].DisplayLabel));
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void LinkChannelToExecutiveAssistantUpdatesExistingChannelToEaLinked()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.ea.runner", "Runner Prime", "runner@example.com");

            links.LinkChannel(new LinkChannelRequest("subject.ea.runner", "telegram_official_bot", "hubbrain", true));
            ChannelLinkDto updated = links.LinkChannelToExecutiveAssistant(
                "telegram_official_bot",
                new LinkChannelToExecutiveAssistantRequest("subject.ea.runner", null));

            Assert.Equal("ea_linked", updated.Status);
            Assert.Equal("hubbrain", updated.DisplayLabel);
            Assert.True(updated.OfficialChannel);
            Assert.Equal("hubbrain", store.ChannelLinks[0].DisplayLabel);
            Assert.Equal("ea_linked", store.ChannelLinks[0].Status);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void LinkChannelToExecutiveAssistantCreatesNewChannelWhenHandleProvided()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.ea.runner", "Runner Prime", "runner@example.com");

            ChannelLinkDto updated = links.LinkChannelToExecutiveAssistant(
                "whatsapp_official_business",
                new LinkChannelToExecutiveAssistantRequest("subject.ea.runner", "+43 664 791 6419"));

            Assert.Equal("whatsapp_official_business", updated.ChannelKind);
            Assert.Equal("ea_linked", updated.Status);
            Assert.Equal("436647916419", updated.DisplayLabel);
            Assert.Equal("ai_support_only", updated.Purpose);
            Assert.Contains("what questions", updated.AiSupportOpeningPrompt, StringComparison.OrdinalIgnoreCase);
            Assert.False(updated.NotificationsEnabled);
            Assert.Single(store.ChannelLinks);
            Assert.Equal(updated.ChannelLinkId, store.ChannelLinks[0].ChannelLinkId);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void LinkChannelToExecutiveAssistantNormalizesWhatsappHandle()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.ea.runner", "Runner Prime", "runner@example.com");

            links.LinkChannel(new LinkChannelRequest("subject.ea.runner", "whatsapp_official_business", "(+43) 664 791 6419", true));
            ChannelLinkDto updated = links.LinkChannelToExecutiveAssistant(
                "whatsapp_official_business",
                new LinkChannelToExecutiveAssistantRequest("subject.ea.runner", "(+43) 664 123 4455"));

            Assert.Equal("ea_linked", updated.Status);
            Assert.Equal("436641234455", updated.DisplayLabel);
            Assert.Equal("whatsapp_official_business", updated.ChannelKind);
            Assert.True(updated.OfficialChannel);
            Assert.Single(store.ChannelLinks);
            Assert.Equal("436641234455", store.ChannelLinks[0].DisplayLabel);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void LinkChannelToExecutiveAssistantCanOptIntoWhatsappNotificationsSeparately()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.ea.runner", "Runner Prime", "runner@example.com");

            ChannelLinkDto updated = links.LinkChannelToExecutiveAssistant(
                "whatsapp_official_business",
                new LinkChannelToExecutiveAssistantRequest(
                    "subject.ea.runner",
                    "+43 664 791 6419",
                    NotificationsEnabled: true));

            Assert.True(updated.NotificationsEnabled);
            Assert.Equal("ai_support_only", updated.Purpose);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void LinkChannelToExecutiveAssistantRequiresChannelHandleOrExistingChannel()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.ea.runner", "Runner Prime", "runner@example.com");

            Assert.Throws<InvalidOperationException>(() => links.LinkChannelToExecutiveAssistant(
                "telegram_official_bot",
                new LinkChannelToExecutiveAssistantRequest("subject.ea.runner", null)));
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void LinkChannelRejectsUnsupportedKind()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.whatsapp.runner", "Runner Prime", "runner@example.com");

            Assert.Throws<ArgumentException>(() => links.LinkChannel(new LinkChannelRequest("subject.whatsapp.runner", "signal")));
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void GetSummaryIncludesWhatsappAsSupportedChannel()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.whatsapp.runner", "Runner Prime", "runner@example.com");

            AccountLinkSummaryDto summary = links.GetSummary("subject.whatsapp.runner");

            Assert.Contains("telegram_official_bot", summary.SupportedChannels);
            Assert.Contains("whatsapp_official_business", summary.SupportedChannels);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void GetChannelDeeplinkBuildsWhatsappWaMeUrlFromSavedOrOverriddenHandle()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.whatsapp.runner", "Runner Prime", "runner@example.com");

            links.LinkChannel(new LinkChannelRequest("subject.whatsapp.runner", "whatsapp_official_business", "+43 664 7916419", true));

            ChannelDeepLinkResponse first = links.GetChannelDeepLink("subject.whatsapp.runner", "whatsapp_official_business", null);
            Assert.Equal("whatsapp_official_business", first.ChannelKind);
            Assert.Equal("436647916419", first.ChannelHandle);
            Assert.Equal("https://wa.me/436647916419", first.DeepLink);
            Assert.Equal("whatsapp://send?phone=436647916419", first.AlternateDeepLink);
            Assert.Contains("api.qrserver.com", first.QrImageUrl);

            ChannelDeepLinkResponse overrideResult = links.GetChannelDeepLink("subject.whatsapp.runner", "whatsapp_official_business", "+1 206 111 3344");
            Assert.Equal("12061113344", overrideResult.ChannelHandle);
            Assert.Equal("https://wa.me/12061113344", overrideResult.DeepLink);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void GetChannelDeeplinkNormalizesTelegramHandle()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.telegram.runner", "Runner Prime", "runner@example.com");

            links.LinkChannel(new LinkChannelRequest("subject.telegram.runner", "telegram_official_bot", "@hubbrain", true));

            ChannelDeepLinkResponse response = links.GetChannelDeepLink("subject.telegram.runner", "telegram_official_bot", null);
            Assert.Equal("hubbrain", response.ChannelHandle);
            Assert.Equal("https://t.me/hubbrain", response.DeepLink);
            Assert.Equal("https://telegram.me/hubbrain", response.AlternateDeepLink);
            Assert.Contains("hubbrain", response.QrImageUrl);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void GetChannelDeeplinkRequiresHandleOrSavedChannel()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.empty.runner", "Runner Prime", "runner@example.com");

            Assert.Throws<ArgumentException>(() => links.GetChannelDeepLink("subject.empty.runner", "whatsapp_official_business", null));
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    [Fact]
    public void LinkExternalIdentity_DoesNotRewriteStoreWhenExistingGoogleLinkIsUnchanged()
    {
        string tempRoot = CreateTempRoot();
        try
        {
            string storePath = Path.Combine(tempRoot, "community-store.json");
            CommunityStore store = new(BuildConfiguration(tempRoot), NullLogger<CommunityStore>.Instance);
            AccountService accounts = new(store);
            IdentityLinkService links = new(store, accounts);
            accounts.EnsureUserWithStatus("subject.google.runner", "Runner Prime", "runner@example.com");

            LinkedIdentityDto first = links.LinkExternalIdentity(new LinkExternalIdentityRequest(
                "subject.google.runner",
                "google",
                "google-subject-1",
                "runner@example.com",
                true));
            DateTime firstWrite = File.GetLastWriteTimeUtc(storePath);

            Thread.Sleep(1100);

            LinkedIdentityDto second = links.LinkExternalIdentity(new LinkExternalIdentityRequest(
                "subject.google.runner",
                "google",
                "google-subject-1",
                "runner@example.com",
                true));
            DateTime secondWrite = File.GetLastWriteTimeUtc(storePath);

            Assert.Equal(first.IdentityLinkId, second.IdentityLinkId);
            Assert.Equal(first.UpdatedAtUtc, second.UpdatedAtUtc);
            Assert.Equal(firstWrite, secondWrite);
        }
        finally
        {
            DeleteTempRoot(tempRoot);
        }
    }

    private static LinkedIdentityDto ConfirmEmailIdentity(
        IdentityLinkService links, string subjectId, LinkedIdentityDto link, bool viaEmailCallback)
        => viaEmailCallback
            ? links.ConfirmEmailLink(subjectId, link.ProviderSubject, link.IdentityLinkId)
            : links.ConfirmIdentityLink(new(subjectId, link.IdentityLinkId));

    private sealed class EmailFixture : IDisposable
    {
        public string Root { get; } = CreateTempRoot();
        public IConfiguration Configuration { get; }
        public CommunityStore Store { get; }
        public IdentityLinkService Links { get; }

        public EmailFixture(TeableRevisionStoreTests.Remote? remote = null)
        {
            Configuration = BuildConfiguration(Root, remote is null ? null : new Dictionary<string, string?>
            {
                ["CHUMMER_COMMUNITY_STORAGE_PROVIDER"] = "teable"
            });
            Store = new(Configuration, NullLogger<CommunityStore>.Instance, remote?.Store());
            Links = new(Store, new AccountService(Store));
        }

        public void SetState(LinkedIdentityDto link, string status, bool hasVerificationTime)
        {
            using (Store.Enter())
            {
                int index = Store.LinkedIdentities.FindIndex(candidate => candidate.IdentityLinkId == link.IdentityLinkId);
                Store.LinkedIdentities[index] = link with
                {
                    Status = status,
                    VerifiedAtUtc = hasVerificationTime ? DateTimeOffset.UtcNow : null
                };
                Store.PersistLocked();
            }
        }

        public void Dispose()
        {
            Store.Dispose();
            DeleteTempRoot(Root);
        }
    }

    private static IConfiguration BuildConfiguration(string tempRoot, IReadOnlyDictionary<string, string?>? overrides = null)
    {
        Dictionary<string, string?> values = new()
        {
            ["CHUMMER_COMMUNITY_STORE_PATH"] = Path.Combine(tempRoot, "community-store.json")
        };
        if (overrides is not null)
        {
            foreach ((string key, string? value) in overrides)
            {
                values[key] = value;
            }
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    private static string CreateTempRoot()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "identity-link-service-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        return tempRoot;
    }

    private static void DeleteTempRoot(string tempRoot)
    {
        if (Directory.Exists(tempRoot))
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
