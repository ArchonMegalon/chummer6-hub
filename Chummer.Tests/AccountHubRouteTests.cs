using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Chummer.Campaign.Contracts;
using Chummer.Hub.Registry.Contracts.InstallLinking;
using Chummer.Run.Api;
using Chummer.Run.Api.Controllers;
using Chummer.Run.Api.Services.Community;
using Chummer.Run.Api.Services.InstallLinking;
using Chummer.Run.Api.Services.Support;
using Chummer.Run.Api.Services;
using Chummer.Run.Api.Services.Teable;
using Chummer.Storage.Teable;
using Chummer.Run.Api.ViewModels;
using Chummer.Control.Contracts.Support;
using Chummer.Run.Contracts.Billing;
using Chummer.Run.Contracts.Community;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Chummer.Tests;

public sealed class AccountHubRouteTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Profile_display_name_changes_require_the_authenticated_account(bool authenticated)
    {
        using var fixture = AccountHubRouteFixture.Create();
        const string subjectId = "subject.account-hub-route";
        var original = fixture.Accounts.EnsureUser(subjectId, "Original Name", "account.runner@example.invalid");
        var result = await fixture.CreateController(authenticated).UpsertProfile(
            new UpsertHubUserProfileRequest(null, DisplayName: "Authorized Name"), CancellationToken.None);

        if (authenticated)
        {
            var updated = Assert.IsType<HubUserDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.Equal(original.UserId, updated.UserId);
            Assert.Equal(subjectId, updated.SubjectId);
            Assert.Equal("Authorized Name", updated.DisplayName);
        }
        else
        {
            Assert.Equal(StatusCodes.Status401Unauthorized, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        }
        Assert.Equal(authenticated ? "Authorized Name" : "Original Name", fixture.Accounts.GetBySubject(subjectId)!.DisplayName);
    }

    [Theory]
    [InlineData(null, "publication")]
    [InlineData("access", "publication")]
    [InlineData("roster", "publication")]
    [InlineData("participation", "publication")]
    [InlineData("access", "support")]
    [InlineData("participation", "support")]
    [InlineData("access", "membership")]
    [InlineData("roster", "membership")]
    public async Task MinimalAccountPagesDoNotReadUnrelatedPrimaryStoresDuringRequest(string? section, string store)
    {
        using var remote = new TeableRevisionStoreTests.Remote();
        using var fixture = AccountHubRouteFixture.CreateWithUnavailableStore(remote, store);
        var controller = fixture.CreateController();
        // Some singleton stores validate on startup. This test isolates the
        // subsequent request; it does not waive startup storage admission.
        int readsBeforeRequest = remote.GetRequests;
        remote.FailReads = true;

        var view = Assert.IsType<ViewResult>(await controller.AccountPage(section, null, CancellationToken.None));

        Assert.Equal(section is null ? "~/Views/Accounts/Hub.cshtml" : "~/Views/Accounts/Section.cshtml", view.ViewName);
        Assert.Equal(readsBeforeRequest, remote.GetRequests);
        Assert.Equal(0, remote.HeadPosts);
    }

    [Theory]
    [InlineData(null, "/account/access")]
    [InlineData("access", "/login?next=%2Faccount%2Faccess")]
    [InlineData("roster", "/login?next=%2Faccount%2Froster")]
    [InlineData("participation", "/login?next=%2Faccount%2Fparticipation")]
    public async Task MinimalAccountPagesStillRequireAuthenticationBeforeStorage(string? section, string expectedRedirect)
    {
        using var remote = new TeableRevisionStoreTests.Remote { FailReads = true };
        using var fixture = AccountHubRouteFixture.CreateWithUnavailableStore(remote, "publication");

        var result = await fixture.CreateController(authenticated: false).AccountPage(section, null, CancellationToken.None);

        Assert.Equal(expectedRedirect, Assert.IsType<RedirectResult>(result).Url);
        Assert.Equal(0, remote.GetRequests);
        Assert.Equal(0, remote.HeadPosts);
    }

    [Fact]
    public async Task DetailedAccountPageStillRequiresItsPublicationStore()
    {
        using var remote = new TeableRevisionStoreTests.Remote { FailReads = true };
        using var fixture = AccountHubRouteFixture.CreateWithUnavailableStore(remote, "publication");
        var controller = fixture.CreateController();
        controller.Request.QueryString = new QueryString("?edition=sr5");

        await Assert.ThrowsAsync<HttpRequestException>(() => controller.AccountPage("work", null, CancellationToken.None));

        Assert.True(remote.GetRequests > 0);
        Assert.Equal(0, remote.HeadPosts);
    }

    [Fact]
    public async Task OriginLibraryDoesNotTurnUnavailablePrimaryStorageIntoAnEmptyLibrary()
    {
        using var remote = new TeableRevisionStoreTests.Remote { FailReads = true };
        using var fixture = AccountHubRouteFixture.CreateWithUnavailableStore(remote, "publication");
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.CreateController().OriginDossierLibraryPage(CancellationToken.None));
        Assert.True(remote.GetRequests > 0);
        Assert.Equal(0, remote.HeadPosts);
    }

    [Fact]
    public async Task OriginLibraryAuthenticatesBeforeReadingPublicationStorage()
    {
        using var remote = new TeableRevisionStoreTests.Remote { FailReads = true };
        using var fixture = AccountHubRouteFixture.CreateWithUnavailableStore(remote, "publication");
        var result = await fixture.CreateController(authenticated: false).OriginDossierLibraryPage(CancellationToken.None);
        Assert.Equal("/login?next=%2Faccount%2Fwork%2Forigin-dossiers", Assert.IsType<RedirectResult>(result).Url);
        Assert.Equal(0, remote.GetRequests);
    }

    [Fact]
    public async Task OriginLibraryDoesNotReadUnrelatedSupportStorage()
    {
        using var remote = new TeableRevisionStoreTests.Remote();
        using var fixture = AccountHubRouteFixture.CreateWithUnavailableStore(remote, "support");
        var controller = fixture.CreateController();
        int readsBefore = remote.GetRequests;
        remote.FailReads = true;
        var view = Assert.IsType<ViewResult>(await controller.OriginDossierLibraryPage(CancellationToken.None));
        var card = Assert.Single(Assert.IsType<AccountSectionPageViewModel>(view.Model).Cards);
        Assert.Equal(OriginChapterReaderController.LibraryPath, card.PrimaryHref);
        Assert.Equal(readsBefore, remote.GetRequests);
        Assert.Equal(0, remote.HeadPosts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("support")]
    [InlineData("roster")]
    public async Task AccountPagesStillRequireSupportUsedByTheirProjection(string? section)
    {
        // Roster still uses CampaignSpine's group support projection. Skipping
        // unrelated controller reads must not suppress this dependency's errors.
        using var remote = new TeableRevisionStoreTests.Remote();
        using var fixture = AccountHubRouteFixture.CreateWithUnavailableStore(remote, "support");
        var controller = fixture.CreateController();
        int readsBeforeRequest = remote.GetRequests;
        remote.FailReads = true;

        await Assert.ThrowsAsync<HttpRequestException>(() => controller.AccountPage(section, null, CancellationToken.None));

        Assert.True(remote.GetRequests > readsBeforeRequest);
        Assert.Equal(0, remote.HeadPosts);
    }

    [Fact]
    public async Task PrimaryAccountBookContextRestoresQuotaAndPrivateExportAfterDiscardingTheLocalRoot()
    {
        using var remote = new TeableRevisionStoreTests.Remote();
        string userId, oldRoot;
        OriginDossierFirstPartyDocumentProjection exported;
        byte[] download;
        using (var first = AccountHubRouteFixture.CreatePrimaryAccountBook(remote))
        {
            oldRoot = first.Root;
            var page = Assert.IsType<ViewResult>(await first.CreateController().AccountPage(null, null, CancellationToken.None));
            Assert.Equal("1 of 1 Origin Book left this month.", Assert.IsType<AccountHubPageViewModel>(page.Model).BookQuotaSummary);
            userId = first.Accounts.GetBySubject("subject.account-hub-route")!.UserId;
            first.Billing.ConsumeMyFirstBookQuota(userId, email: "account.runner@example.invalid");
            var documents = first.CreatePrivateController<OriginDossierFirstPartyDocumentsController>();
            var request = new OriginDossierFirstPartyDocumentRequest("Synthetic book", "Synthetic runner",
                [new("school", "Selected a corporate school.", "player_note", "decision-one", true)], true);
            var preview = Assert.IsType<OriginDossierFirstPartyDocumentProjection>(
                Assert.IsType<OkObjectResult>(await documents.Preview("book", request, CancellationToken.None)).Value);
            exported = Assert.IsType<OriginDossierFirstPartyDocumentProjection>(
                Assert.IsType<OkObjectResult>(await documents.Export("book", preview.RevisionId, CancellationToken.None)).Value);
            Assert.Equal("teable_primary_private_storage", exported.StoragePosture);
            Assert.Equal("not_requested", exported.ProviderExecution);
            download = Assert.IsType<FileContentResult>(await documents.Download("book", exported.RevisionId, "markdown", CancellationToken.None)).FileContents;
            Assert.Equal(exported.MarkdownSha256, Convert.ToHexStringLower(SHA256.HashData(download)));
            Assert.Equal(exported.Markdown, Encoding.UTF8.GetString(download));
            foreach (string name in new[] { "community.json", "support.json", "bd-billing.json", "myfirstbook-usage.json" })
                Assert.False(File.Exists(Path.Combine(first.Root, name)));
        }
        Assert.False(Directory.Exists(oldRoot));
        using var cold = AccountHubRouteFixture.CreatePrimaryAccountBook(remote);
        Assert.NotEqual(oldRoot, cold.Root);
        Assert.Equal(userId, cold.Accounts.GetBySubject("subject.account-hub-route")!.UserId);
        var restoredPage = Assert.IsType<ViewResult>(await cold.CreateController().AccountPage(null, null, CancellationToken.None));
        Assert.Equal("0 of 1 Origin Book left this month.", Assert.IsType<AccountHubPageViewModel>(restoredPage.Model).BookQuotaSummary);
        Assert.IsType<ViewResult>(await cold.CreateController().AccountPage("participation", null, CancellationToken.None));
        var restoredDocuments = cold.CreatePrivateController<OriginDossierFirstPartyDocumentsController>();
        Assert.Equal(exported, Assert.IsType<OriginDossierFirstPartyDocumentProjection>(
            Assert.IsType<OkObjectResult>(await restoredDocuments.Get("book", exported.RevisionId, CancellationToken.None)).Value));
        Assert.Equal(download, Assert.IsType<FileContentResult>(
            await restoredDocuments.Download("book", exported.RevisionId, "markdown", CancellationToken.None)).FileContents);
        Assert.Contains("no-store", restoredDocuments.Response.Headers.CacheControl.ToString(), StringComparison.Ordinal);
        Assert.Equal(exported, Assert.IsType<OriginDossierFirstPartyDocumentProjection>(
            Assert.IsType<OkObjectResult>(await restoredDocuments.Export("book", exported.RevisionId, CancellationToken.None)).Value));
        Assert.Equal(1, cold.Billing.GetMyFirstBookQuota(userId, email: "account.runner@example.invalid").MonthlyUsed);
        var denied = await cold.CreatePrivateController<OriginDossierFirstPartyDocumentsController>(authenticated: false)
            .Download("book", exported.RevisionId, "markdown", CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, Assert.IsAssignableFrom<ObjectResult>(denied).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("participation")]
    public async Task AccountPagesRemainUsableWithoutInventingMembershipDuringPrimaryOutage(string? section)
    {
        using var remote = new TeableRevisionStoreTests.Remote { FailReads = true };
        using var fixture = AccountHubRouteFixture.Create((services, configuration) =>
        {
            var primary = new ConfigurationBuilder().AddConfiguration(configuration)
                .AddInMemoryCollection(new Dictionary<string, string?> { ["CHUMMER_BILLING_MEMBERSHIP_STORAGE_PROVIDER"] = "teable" })
                .Build();
            services.AddSingleton(_ => new BrilliantDirectoriesBillingStore(primary, primary: remote.Store(), ownsPrimary: true));
        });
        var view = Assert.IsType<ViewResult>(await fixture.CreateController().AccountPage(section, null, CancellationToken.None));
        AccountHubCardViewModel membership;
        if (section is null)
        {
            var model = Assert.IsType<AccountHubPageViewModel>(view.Model);
            Assert.Equal("Membership unavailable", model.MembershipLabel);
            Assert.Equal("Membership details unavailable right now.", model.MembershipSummary);
            Assert.Equal("Book limit is unavailable right now.", model.BookQuotaSummary);
            membership = Assert.Single(model.Cards, item => item.Title == "Membership");
        }
        else
        {
            var model = Assert.IsType<AccountSectionPageViewModel>(view.Model);
            Assert.Contains("Membership details unavailable right now.", model.Highlights);
            membership = Assert.Single(model.Cards, item => item.Title == "Membership");
        }
        Assert.Equal("Check membership", membership.PrimaryLabel);
        Assert.Equal(0, remote.HeadPosts);
    }

    [Fact]
    public async Task AccountRootShowsMinimalHubForSignedInUser()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage(null, null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Hub.cshtml", view.ViewName);
        AccountHubPageViewModel model = Assert.IsType<AccountHubPageViewModel>(view.Model);
        Assert.Equal("Account", model.Chrome.Title);
        Assert.Equal("Account", model.Heading);
        Assert.Equal("Installs, runners, help, and membership live here.", model.Summary);
        Assert.Equal("Free", model.MembershipLabel);
        Assert.Equal("1 book each month. Same app.", model.MembershipSummary);
        Assert.Equal("1 of 1 Origin Book left this month.", model.BookQuotaSummary);
        Assert.Equal(4, model.Cards.Count);
        Assert.Equal("Runners", model.Cards[0].Title);
        Assert.Equal("Open roster", model.Cards[0].PrimaryLabel);
        Assert.Equal("/account/roster", model.Cards[0].PrimaryHref);
        Assert.Equal("Installs", model.Cards[1].Title);
        Assert.Single(model.Chrome.HeaderActions, action => action.Label == "Ideas & voting" && action.Href == "/participate");
        Assert.Single(model.Chrome.HeaderActions, action => action.Label == "Research interviews" && action.Href == "/participate/karma-forge#research-interviews");
        Assert.Equal("Help", model.Cards[2].Title);
        Assert.Equal("Membership", model.Cards[3].Title);
        Assert.Equal("Become supporter", model.Cards[3].PrimaryLabel);
        Assert.Equal("/account/billing", model.Cards[3].PrimaryHref);
        Assert.Equal("Details", model.Cards[3].SecondaryLabel);
        Assert.Equal("/account/billing", model.Cards[3].SecondaryHref);
    }

    [Fact]
    public async Task AccountRootReflectsSupporterOriginAllowanceFromSharedQuota()
    {
        using var fixture = AccountHubRouteFixture.Create();
        fixture.Billing.SyncMember(
            new BrilliantDirectoriesMemberSyncRequest(
                UserId: "subject.account-hub-route",
                MemberId: "supporter-membership",
                Email: "account.runner@example.invalid",
                PlanKey: "supporter",
                PlanName: "Supporter",
                MembershipStatus: "active",
                SupporterActive: true,
                ObservedAtUtc: new DateTimeOffset(2026, 6, 26, 12, 0, 0, TimeSpan.Zero)),
            "sync-secret");
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage(null, null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        AccountHubPageViewModel model = Assert.IsType<AccountHubPageViewModel>(view.Model);
        Assert.Equal("Supporter", model.MembershipLabel);
        Assert.Equal("2 books each month. Same app.", model.MembershipSummary);
        Assert.Equal("2 of 2 Origin Books left this month.", model.BookQuotaSummary);
        Assert.Equal("Membership", model.Cards[3].Title);
        Assert.Equal("Manage supporter", model.Cards[3].PrimaryLabel);
        Assert.Equal("/account/billing", model.Cards[3].PrimaryHref);
        Assert.Equal("Details", model.Cards[3].SecondaryLabel);
        Assert.Equal("/account/billing", model.Cards[3].SecondaryHref);
    }

    [Fact]
    public async Task AccountRootAddsMacOsBuildCardForAllowedAccount()
    {
        string? originalAllowedEmails = Environment.GetEnvironmentVariable("CHUMMER_RELEASE_UPLOAD_ALLOWED_EMAILS");
        try
        {
            Environment.SetEnvironmentVariable("CHUMMER_RELEASE_UPLOAD_ALLOWED_EMAILS", "account.runner@example.invalid");

            using var fixture = AccountHubRouteFixture.Create();
            AccountsController controller = fixture.CreateController();

            IActionResult result = await controller.AccountPage(null, null, CancellationToken.None);

            ViewResult view = Assert.IsType<ViewResult>(result);
            AccountHubPageViewModel model = Assert.IsType<AccountHubPageViewModel>(view.Model);
            AccountHubCardViewModel macOsCard = Assert.Single(model.Cards, card => string.Equals(card.Title, "Build macOS", StringComparison.Ordinal));
            Assert.Equal("/downloads/release-upload/bootstrap.command", macOsCard.PrimaryHref);
            Assert.Equal("/downloads/release-upload", macOsCard.SecondaryHref);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHUMMER_RELEASE_UPLOAD_ALLOWED_EMAILS", originalAllowedEmails);
        }
    }

    [Fact]
    public async Task AccountProfileRouteRedirectsToAccountHub()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("profile", null, CancellationToken.None);

        RedirectResult redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/account", redirect.Url);
    }

    [Fact]
    public async Task AccountAccessRouteShowsFocusedInstallPage()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("access", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Section.cshtml", view.ViewName);
        AccountSectionPageViewModel model = Assert.IsType<AccountSectionPageViewModel>(view.Model);
        Assert.Equal("Installs", model.Eyebrow);
        Assert.Equal("Install Chummer", model.Heading);
        Assert.Equal("Download Chummer and manage copies linked to this account.", model.Summary);
        Assert.Empty(model.Highlights);
        AccountHubCardViewModel primaryAction = Assert.Single(model.Cards);
        Assert.Equal("Download Chummer", primaryAction.Title);
        Assert.Equal("Download Chummer", primaryAction.PrimaryLabel);
        Assert.Equal("/downloads", primaryAction.PrimaryHref);
        Assert.NotNull(model.AccessInstallations);
    }

    [Theory]
    [InlineData("unlinked", "Copy unlinked.")]
    [InlineData("unlink_refresh", "Open that copy once, then try unlinking it here again.")]
    [InlineData("unlink_failed", "Chummer could not unlink that copy right now.")]
    public async Task AccountAccessRouteShowsOnlyTheActionableAccessNotice(string accessNotice, string expectedNotice)
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage(
            "access",
            null,
            CancellationToken.None,
            accessNotice: accessNotice);

        ViewResult view = Assert.IsType<ViewResult>(result);
        AccountSectionPageViewModel model = Assert.IsType<AccountSectionPageViewModel>(view.Model);
        Assert.Equal(expectedNotice, Assert.Single(model.Highlights));
    }

    [Fact]
    public async Task AccountAccessRouteShowsLinkedCopiesThatCanBeUnlinked()
    {
        using var fixture = AccountHubRouteFixture.Create();
        fixture.SeedClaimedInstall("ins-account-access", "Desk rig");
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("access", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        AccountSectionPageViewModel model = Assert.IsType<AccountSectionPageViewModel>(view.Model);
        AccountAccessInstallationViewModel installation = Assert.Single(model.AccessInstallations!);
        Assert.Equal("Desk rig", installation.Title);
        Assert.Contains("windows x64", installation.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.True(installation.CanUnlink);
    }

    [Fact]
    public async Task AccountAccessUnlinkRevokesLinkedCopyAndRedirectsBackToAccess()
    {
        using var fixture = AccountHubRouteFixture.Create();
        fixture.SeedClaimedInstall("ins-account-unlink", "Travel laptop");
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.UnlinkInstall("ins-account-unlink", CancellationToken.None);

        RedirectResult redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/account/access?accessNotice=unlinked", redirect.Url);
        InstallLinkingSummaryDto summary = fixture.InstallLinking.GetSummary("subject.account-hub-route", "subject.account-hub-route", 32);
        Assert.Contains(summary.ClaimedInstallations ?? Array.Empty<ClaimedInstallationDto>(),
            item => string.Equals(item.InstallationId, "ins-account-unlink", StringComparison.Ordinal)
                    && string.Equals(item.Status, ClaimedInstallationStates.Revoked, StringComparison.Ordinal));
        Assert.Empty(summary.ActiveGrants ?? Array.Empty<InstallationGrantDto>());
    }

    [Fact]
    public void AccountSectionViewRendersInlineUnlinkFormForAccessInstallations()
    {
        string view = File.ReadAllText(RepoPaths.FromRoot("Chummer.Run.Api", "Views", "Accounts", "Section.cshtml"));

        Assert.Contains("action=\"/account/access/unlink\"", view, StringComparison.Ordinal);
        Assert.Contains(">Unlink</button>", view, StringComparison.Ordinal);
        Assert.Contains("data-account-access-primary", view, StringComparison.Ordinal);
        Assert.Equal(
            view.IndexOf("data-account-access-primary", StringComparison.Ordinal),
            view.LastIndexOf("data-account-access-primary", StringComparison.Ordinal));
        Assert.Contains("<summary>Copy details</summary>", view, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Unlink @installation.Title\"", view, StringComparison.Ordinal);
        Assert.Contains("No linked copies yet.", view, StringComparison.Ordinal);
        Assert.Contains("<summary>Need help with an install?</summary>", view, StringComparison.Ordinal);
        Assert.Contains("href=\"/account/support\">Open install help</a>", view, StringComparison.Ordinal);
        Assert.DoesNotContain("Manage attached installs", view, StringComparison.Ordinal);
        Assert.DoesNotContain("<span class=\"tag\">Copy</span>", view, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AccountWorkRouteShowsMinimalSectionPage()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("work", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Section.cshtml", view.ViewName);
        AccountSectionPageViewModel model = Assert.IsType<AccountSectionPageViewModel>(view.Model);
        Assert.Equal("Roster", model.Eyebrow);
        Assert.Equal("Roster", model.Heading);
        Assert.Equal("Open runners, groups, and campaigns.", model.Summary);
        Assert.Equal(4, model.Cards.Count);
        Assert.Equal("/account/work/origin-dossiers", Assert.Single(model.Cards, card => card.Title == "My books").PrimaryHref);
        Assert.StartsWith("/account/campaigns/", model.Cards[1].SecondaryHref, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AccountRosterRouteIsThePublicRosterAlias()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("roster", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Section.cshtml", view.ViewName);
        AccountSectionPageViewModel model = Assert.IsType<AccountSectionPageViewModel>(view.Model);
        Assert.Equal("Roster", model.Heading);
        Assert.StartsWith("/account/campaigns/", model.Cards[1].SecondaryHref, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AccountParticipationRouteShowsMinimalSectionPage()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("participation", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Section.cshtml", view.ViewName);
        AccountSectionPageViewModel model = Assert.IsType<AccountSectionPageViewModel>(view.Model);
        Assert.Equal("Participate", model.Eyebrow);
        Assert.Equal("Participate", model.Heading);
        Assert.Equal(3, model.Cards.Count);
        Assert.Equal("Participate", model.Cards[0].Title);
        Assert.Equal("Membership", model.Cards[1].Title);
        Assert.Equal("Private help", model.Cards[2].Title);
        Assert.Equal("Become supporter", model.Cards[1].PrimaryLabel);
        Assert.Equal("/account/billing", model.Cards[1].PrimaryHref);
        Assert.Equal("Details", model.Cards[1].SecondaryLabel);
        Assert.Equal("/account/billing", model.Cards[1].SecondaryHref);
    }

    [Fact]
    public async Task AccountParticipationRouteShowsManageSupporterForSupporterAccounts()
    {
        using var fixture = AccountHubRouteFixture.Create();
        fixture.Billing.SyncMember(
            new BrilliantDirectoriesMemberSyncRequest(
                UserId: "subject.account-hub-route",
                MemberId: "supporter-membership",
                Email: "account.runner@example.invalid",
                PlanKey: "supporter",
                PlanName: "Supporter",
                MembershipStatus: "active",
                SupporterActive: true,
                ObservedAtUtc: new DateTimeOffset(2026, 6, 26, 12, 0, 0, TimeSpan.Zero)),
            "sync-secret");
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("participation", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        AccountSectionPageViewModel model = Assert.IsType<AccountSectionPageViewModel>(view.Model);
        Assert.Equal("Manage supporter", model.Cards[1].PrimaryLabel);
        Assert.Equal("/account/billing", model.Cards[1].PrimaryHref);
        Assert.Equal("Details", model.Cards[1].SecondaryLabel);
        Assert.Equal("/account/billing", model.Cards[1].SecondaryHref);
    }

    [Fact]
    public async Task AccountSettingsRouteShowsDedicatedSettingsSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("settings", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Settings.cshtml", view.ViewName);
        AccountPageViewModel model = Assert.IsType<AccountPageViewModel>(view.Model);
        Assert.Equal("Account · Settings", model.Chrome.Title);
    }

    [Fact]
    public async Task AccountAdvancedRouteRedirectsToPreferences()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("advanced", null, CancellationToken.None);

        RedirectResult redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/account/settings", redirect.Url);
    }

    [Fact]
    public async Task AccountSupportRouteShowsMinimalSupportSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("support", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Support.cshtml", view.ViewName);
        Assert.IsType<AccountPageViewModel>(view.Model);
    }

    [Fact]
    public async Task AccountCampaignDetailRouteShowsMinimalCampaignSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        string workspaceId = fixture.GetFirstWorkspaceId();

        IActionResult result = await controller.AccountPage("work", null, CancellationToken.None, workspaceId: workspaceId, runId: null, handoffId: null, entryId: null, publicationId: null, prepQuery: null);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Workspace.cshtml", view.ViewName);
        AccountPageViewModel model = Assert.IsType<AccountPageViewModel>(view.Model);
        Assert.Equal(workspaceId, model.SelectedWorkspace?.WorkspaceId);
    }

    [Fact]
    public async Task AccountRunDetailRouteShowsMinimalRunSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        string runId = fixture.GetFirstRunId();

        IActionResult result = await controller.AccountPage("work", null, CancellationToken.None, workspaceId: null, runId: runId, handoffId: null, entryId: null, publicationId: null, prepQuery: null);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Run.cshtml", view.ViewName);
        AccountPageViewModel model = Assert.IsType<AccountPageViewModel>(view.Model);
        Assert.Equal(runId, model.SelectedRun?.RunId);
    }

    [Fact]
    public async Task AccountBuildHandoffDetailRouteShowsMinimalBuildHandoffSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        string handoffId = fixture.GetFirstBuildLabHandoffId();

        IActionResult result = await controller.AccountPage("work", null, CancellationToken.None, workspaceId: null, runId: null, handoffId: handoffId, entryId: null, publicationId: null, prepQuery: null);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/BuildHandoff.cshtml", view.ViewName);
        AccountPageViewModel model = Assert.IsType<AccountPageViewModel>(view.Model);
        Assert.Equal(handoffId, model.SelectedBuildLabHandoff?.HandoffId);
    }

    [Fact]
    public async Task AccountRulesAnswerDetailRouteShowsMinimalRulesAnswerSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        string entryId = fixture.GetFirstRulesNavigatorEntryId();

        IActionResult result = await controller.AccountPage("work", null, CancellationToken.None, workspaceId: null, runId: null, handoffId: null, entryId: entryId, publicationId: null, prepQuery: null);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/RulesAnswer.cshtml", view.ViewName);
        AccountPageViewModel model = Assert.IsType<AccountPageViewModel>(view.Model);
        Assert.Equal(entryId, model.SelectedRulesNavigatorAnswer?.EntryId);
    }

    [Fact]
    public async Task AccountPublicationDetailRouteShowsMinimalPublicationSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        string publicationId = fixture.GetFirstCreatorPublicationId();

        IActionResult result = await controller.AccountPage("work", null, CancellationToken.None, workspaceId: null, runId: null, handoffId: null, entryId: null, publicationId: publicationId, prepQuery: null);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Publication.cshtml", view.ViewName);
        AccountPageViewModel model = Assert.IsType<AccountPageViewModel>(view.Model);
        Assert.Equal(publicationId, model.SelectedCreatorPublication?.PublicationId);
    }

    [Fact]
    public async Task AccountCreatorPublicationRouteShowsMinimalPublicationSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        string publicationId = fixture.GetFirstCreatorPublicationId();

        IActionResult result = await controller.CreatorPublicationPage(publicationId, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Publication.cshtml", view.ViewName);
        AccountPageViewModel model = Assert.IsType<AccountPageViewModel>(view.Model);
        Assert.Equal(publicationId, model.SelectedCreatorPublication?.PublicationId);
    }

    [Fact]
    public async Task AccountJackpointPublicationRouteShowsMinimalPublicationSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        string publicationId = fixture.GetFirstCreatorPublicationId();

        IActionResult result = await controller.JackpointPublicationPage(publicationId, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Publication.cshtml", view.ViewName);
        AccountPageViewModel model = Assert.IsType<AccountPageViewModel>(view.Model);
        Assert.Equal(publicationId, model.SelectedCreatorPublication?.PublicationId);
    }

    [Fact]
    public async Task AccountWorkspacePrepQueryKeepsLegacyDetailedSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        string workspaceId = fixture.GetFirstWorkspaceId();

        IActionResult result = await controller.AccountPage("work", null, CancellationToken.None, workspaceId: workspaceId, runId: null, handoffId: null, entryId: null, publicationId: null, prepQuery: "scene");

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Account.cshtml", view.ViewName);
        Assert.IsType<AccountPageViewModel>(view.Model);
    }

    [Fact]
    public async Task AccountSupportDetailRouteShowsMinimalSupportCaseSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        string caseId = fixture.SeedSupportCase();
        AccountsController controller = fixture.CreateController();

        IActionResult result = await controller.AccountPage("support", caseId, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/SupportCase.cshtml", view.ViewName);
        AccountPageViewModel model = Assert.IsType<AccountPageViewModel>(view.Model);
        Assert.Equal(caseId, model.SelectedSupportCase?.CaseId);
        Assert.NotNull(model.SelectedSupportCaseSummary);
    }

    [Fact]
    public void SupportCaseViewRendersMinimalTrackedCaseSurface()
    {
        string view = File.ReadAllText(RepoPaths.FromRoot("Chummer.Run.Api", "Views", "Accounts", "SupportCase.cshtml"));

        Assert.Contains("Back to support", view, StringComparison.Ordinal);
        Assert.Contains("One case id. One next step.", view, StringComparison.Ordinal);
        Assert.Contains("data-support-verification-outcome", view, StringComparison.Ordinal);
        Assert.Contains("<summary>Timeline</summary>", view, StringComparison.Ordinal);
    }

    [Fact]
    public void RunViewRendersMinimalTrackedRunSurface()
    {
        string view = File.ReadAllText(RepoPaths.FromRoot("Chummer.Run.Api", "Views", "Accounts", "Run.cshtml"));

        Assert.Contains("Current run and the next step.", view, StringComparison.Ordinal);
        Assert.Contains("Open Table Pulse", view, StringComparison.Ordinal);
        Assert.Contains("Signal Deck", view, StringComparison.Ordinal);
        Assert.Contains("Latest visible scenes.", view, StringComparison.Ordinal);
        Assert.Contains("\"/account/work#aftermath-packages\"", view, StringComparison.Ordinal);
    }

    [Fact]
    public void AccountViewKeepsCanonicalAftermathFallbackRoutes()
    {
        string view = File.ReadAllText(RepoPaths.FromRoot("Chummer.Run.Api", "Views", "Accounts", "Account.cshtml"));

        Assert.Contains("\"/account/work#aftermath-packages\"", view, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHandoffViewRendersMinimalTrackedBuildSurface()
    {
        string view = File.ReadAllText(RepoPaths.FromRoot("Chummer.Run.Api", "Views", "Accounts", "BuildHandoff.cshtml"));

        Assert.Contains("Only the current next steps.", view, StringComparison.Ordinal);
        Assert.Contains("Before and after stay explicit here.", view, StringComparison.Ordinal);
        Assert.Contains("<summary>ALICE boards</summary>", view, StringComparison.Ordinal);
        Assert.Contains("Open rules answer", view, StringComparison.Ordinal);
    }

    [Fact]
    public void RulesAnswerViewRendersMinimalTrackedRulesSurface()
    {
        string view = File.ReadAllText(RepoPaths.FromRoot("Chummer.Run.Api", "Views", "Accounts", "RulesAnswer.cshtml"));

        Assert.Contains("Current lifecycle and next move.", view, StringComparison.Ordinal);
        Assert.Contains("Only the visible environment changes.", view, StringComparison.Ordinal);
        Assert.Contains("<summary>More context</summary>", view, StringComparison.Ordinal);
        Assert.Contains("Grounding stays visible here", view, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkspaceViewRendersMinimalTrackedWorkspaceSurface()
    {
        string view = File.ReadAllText(RepoPaths.FromRoot("Chummer.Run.Api", "Views", "Accounts", "Workspace.cshtml"));

        Assert.Contains("Read-only overview. Search and launch stay on the full prep screen.", view, StringComparison.Ordinal);
        Assert.Contains("What is moving through this campaign.", view, StringComparison.Ordinal);
        Assert.Contains("<summary>Recent returns</summary>", view, StringComparison.Ordinal);
        Assert.Contains("Open the current run directly.", view, StringComparison.Ordinal);
        Assert.Contains("Session note, memory, and recap stay together here.", view, StringComparison.Ordinal);
        Assert.Contains("Current state and next step.", view, StringComparison.Ordinal);
    }

    [Fact]
    public void PublicationViewRendersMinimalTrackedPublicationSurface()
    {
        string view = File.ReadAllText(RepoPaths.FromRoot("Chummer.Run.Api", "Views", "Accounts", "Publication.cshtml"));

        Assert.Contains("Only the current status and the next useful move.", view, StringComparison.Ordinal);
        Assert.Contains("Move this publication into the next review step.", view, StringComparison.Ordinal);
        Assert.Contains("<summary>More context</summary>", view, StringComparison.Ordinal);
        Assert.Contains("Make it discoverable when it is actually ready.", view, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AccountWorkEditionQueryKeepsLegacyDetailedSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?edition=sr6");

        IActionResult result = await controller.AccountPage("work", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Account.cshtml", view.ViewName);
        Assert.IsType<AccountPageViewModel>(view.Model);
    }

    [Fact]
    public async Task AccountAccessLocalCoProcessorQueryKeepsLegacyDetailedSurface()
    {
        using var fixture = AccountHubRouteFixture.Create();
        AccountsController controller = fixture.CreateController();
        controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?localCoProcessor=paranoid");

        IActionResult result = await controller.AccountPage("access", null, CancellationToken.None);

        ViewResult view = Assert.IsType<ViewResult>(result);
        Assert.Equal("~/Views/Accounts/Account.cshtml", view.ViewName);
        Assert.IsType<AccountPageViewModel>(view.Model);
    }

    private sealed class AccountHubRouteFixture : IDisposable
    {
        private const string AccessToken = "account-hub-route-token";
        private readonly ServiceProvider _provider;

        private AccountHubRouteFixture(string root, ServiceProvider provider)
        {
            Root = root;
            _provider = provider;
        }

        public string Root { get; }
        public BrilliantDirectoriesBillingService Billing => _provider.GetRequiredService<BrilliantDirectoriesBillingService>();
        public InstallLinkingService InstallLinking => _provider.GetRequiredService<InstallLinkingService>();
        public SupportCaseService SupportCases => _provider.GetRequiredService<SupportCaseService>();
        public CampaignSpineService CampaignSpine => _provider.GetRequiredService<CampaignSpineService>();
        public AccountService Accounts => _provider.GetRequiredService<AccountService>();

        public static AccountHubRouteFixture CreateWithUnavailableStore(TeableRevisionStoreTests.Remote remote, string store)
            => Create((services, original) =>
            {
                string key = store switch
                {
                    "publication" => "CHUMMER_ORIGIN_PUBLICATION_STORAGE_PROVIDER",
                    "support" => "CHUMMER_SUPPORT_STORAGE_PROVIDER",
                    "membership" => "CHUMMER_BILLING_MEMBERSHIP_STORAGE_PROVIDER",
                    _ => throw new ArgumentOutOfRangeException(nameof(store))
                };
                var primary = new ConfigurationBuilder().AddConfiguration(original)
                    .AddInMemoryCollection(new Dictionary<string, string?> { [key] = "teable" }).Build();
                services.AddSingleton<IConfiguration>(primary);
                if (store == "publication")
                    services.AddSingleton(provider => new OriginDossierPublicationService(primary,
                        provider.GetService<HorizonCapabilityService>(), provider.GetService<MediaArtifactHorizonsService>(),
                        provider.GetRequiredService<ILogger<OriginDossierPublicationService>>(), new(remote.Store(), ownsStore: true)));
                else if (store == "support")
                    services.AddSingleton(provider => new SupportStore(primary,
                        provider.GetRequiredService<ILogger<SupportStore>>(), remote.Store(), ownsPrimary: true));
                else
                    services.AddSingleton(_ => new BrilliantDirectoriesBillingStore(primary, primary: remote.Store(), ownsPrimary: true));
            });

        public static AccountHubRouteFixture CreatePrimaryAccountBook(TeableRevisionStoreTests.Remote remote)
            => Create((services, original) =>
            {
                var primary = new ConfigurationBuilder().AddConfiguration(original).AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CHUMMER_COMMUNITY_STORAGE_PROVIDER"] = "teable",
                    ["CHUMMER_SUPPORT_STORAGE_PROVIDER"] = "teable",
                    ["CHUMMER_BILLING_MEMBERSHIP_STORAGE_PROVIDER"] = "teable",
                    ["CHUMMER_MYFIRSTBOOK_USAGE_STORAGE_PROVIDER"] = "teable",
                    ["CHUMMER_HORIZON_ARTIFACT_USAGE_STORAGE_PROVIDER"] = "teable",
                    ["CHUMMER_HORIZON_REQUEST_RECEIPT_STORAGE_PROVIDER"] = "teable",
                    ["CHUMMER_ORIGIN_PUBLICATION_STORAGE_PROVIDER"] = "teable",
                    ["CHUMMER_ORIGIN_DOCUMENT_STORAGE_PROVIDER"] = "teable"
                }).Build();
                services.AddSingleton<IConfiguration>(primary);
                services.AddKeyedSingleton<TeableRevisionStore>(ServiceCollectionBoundedContextExtensions.CommunityPrimaryStoreKey,
                    (_, _) => remote.Store());
                services.AddSingleton(provider => new SupportStore(primary, provider.GetRequiredService<ILogger<SupportStore>>(), remote.Store(), ownsPrimary: true));
                services.AddSingleton(_ => new BrilliantDirectoriesBillingStore(primary, primary: remote.Store(), ownsPrimary: true));
                services.AddSingleton(_ => new MyFirstBookUsageStore(primary, primary: remote.Store(), ownsPrimary: true));
                services.AddSingleton(_ => new HorizonArtifactUsageStore(primary, remote.Store(), ownsPrimary: true));
                services.AddSingleton(_ => new HorizonArtifactRequestReceiptStore(primary, remote.Store(), ownsPrimary: true));
                services.AddSingleton(provider => new OriginDossierPublicationService(primary,
                    provider.GetService<HorizonCapabilityService>(), provider.GetService<MediaArtifactHorizonsService>(),
                    provider.GetRequiredService<ILogger<OriginDossierPublicationService>>(), new(remote.Store(), ownsStore: true)));
                services.AddSingleton(_ => new OriginDossierFirstPartyDocumentService(primary, new(remote.Store(), ownsStore: true)));
            });

        public static AccountHubRouteFixture Create(Action<IServiceCollection, IConfiguration>? configure = null)
        {
            string root = Path.Combine(Path.GetTempPath(), "chummer-account-hub-route-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CHUMMER_COMMUNITY_STORE_PATH"] = Path.Combine(root, "community.json"),
                    ["CHUMMER_INSTALL_LINKING_STORE_PATH"] = Path.Combine(root, "install-linking.json"),
                    ["CHUMMER_SUPPORT_STORE_PATH"] = Path.Combine(root, "support.json"),
                    ["CHUMMER_PUBLIC_CONCIERGE_STORE_PATH"] = Path.Combine(root, "public-concierge.json"),
                    ["CHUMMER_KARMA_FORGE_STORE_PATH"] = Path.Combine(root, "karma-forge.json"),
                    ["CHUMMER_BRILLIANT_DIRECTORIES_BILLING_STORE_PATH"] = Path.Combine(root, "bd-billing.json"),
                    ["CHUMMER_MYFIRSTBOOK_USAGE_STORE_PATH"] = Path.Combine(root, "myfirstbook-usage.json"),
                    ["CHUMMER_BILLING_SYNC_SECRET"] = "sync-secret",
                    ["BRILLIANT_DIRECTORIES_SYNC_SECRET"] = "sync-secret",
                    ["BRILLIANT_DIRECTORIES_SUPPORTER_PLAN_URL"] = "https://billing.example.test/supporter",
                    ["CHUMMER_PAYFUNNELS_BILLING_STORE_PATH"] = Path.Combine(root, "payfunnels-billing.json"),
                    ["CHUMMER_PUBLIC_BASE_URL"] = "https://chummer.run",
                    ["CHUMMER_LOCAL_E2E_ACCESS_TOKEN"] = AccessToken,
                    ["CHUMMER_LOCAL_E2E_SUBJECT_ID"] = "subject.account-hub-route",
                    ["CHUMMER_LOCAL_E2E_DISPLAY_NAME"] = "Account Runner",
                    ["CHUMMER_LOCAL_E2E_EMAIL"] = "account.runner@example.invalid",
                    ["IDENTITY_SERVICE_BASE_URL"] = "https://identity.example.test"
                })
                .Build();

            ServiceCollection services = new();
            services.AddSingleton(configuration);
            services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(root));
            services.AddLogging();
            services.AddControllersWithViews();
            services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(root, "data-protection-keys")));
            services
                .AddHubPublicGuideContext()
                .AddHubAccountsAndCommunityContext()
                .AddHubCampaignSpineContext()
                .AddHubControlAndSupportContext()
                .AddHubInstallAndOrchestrationAdapters();
            configure?.Invoke(services, configuration);
            return new AccountHubRouteFixture(root, services.BuildServiceProvider());
        }

        public AccountsController CreateController(bool authenticated = true)
            => CreatePrivateController<AccountsController>(authenticated);

        public T CreatePrivateController<T>(bool authenticated = true) where T : ControllerBase
        {
            T controller = ActivatorUtilities.CreateInstance<T>(_provider);
            DefaultHttpContext httpContext = new()
            {
                RequestServices = _provider
            };
            httpContext.Request.Host = new HostString("localhost");
            httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
            if (authenticated)
            {
                httpContext.Request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken).ToString();
            }

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            };
            return controller;
        }

        public void SeedClaimedInstall(string installationId, string hostLabel)
        {
            // Real account admission binds both the canonical user and login
            // subject; treating the subject as the user makes owner revocation
            // correctly reject this otherwise visible legacy-shaped fixture.
            var user = Accounts.EnsureUser("subject.account-hub-route", "Account Runner", "account.runner@example.invalid");
            IssueInstallBrowserCallbackResponseDto issued = InstallLinking.IssueBrowserCallback(
                new IssueInstallBrowserCallbackRequestDto(
                    InstallationId: installationId,
                    ArtifactId: "avalonia-win-x64-installer",
                    ApplicationVersion: "6.0.1-preview",
                    ChannelId: "preview",
                    HeadId: "avalonia",
                    Platform: "windows",
                    Arch: "x64",
                    CallbackUri: "chummer://install-link",
                    PublicKey: "public-key",
                    HostLabel: hostLabel,
                    InstallAccessClass: InstallAccessClasses.AccountRecommended),
                userId: user.UserId,
                subjectId: "subject.account-hub-route");

            InstallLinking.ExchangeBrowserCallback(
                new ExchangeInstallBrowserCallbackRequestDto(
                    CallbackCode: issued.Callback.CallbackCode,
                    InstallationId: installationId,
                    HeadId: "avalonia",
                    ApplicationVersion: "6.0.1-preview",
                    ChannelId: "preview",
                    Platform: "windows",
                    Arch: "x64",
                    PublicKey: "public-key",
                    HostLabel: hostLabel));
        }

        public string SeedSupportCase()
        {
            SupportCaseProjection supportCase = SupportCases.Submit(
                reporterUserId: "subject.account-hub-route",
                reporterSubjectId: "subject.account-hub-route",
                new SupportCaseSubmitRequest(
                    Kind: SupportCaseKinds.BugReport,
                    Title: "Install button was unclear",
                    Summary: "The update path did not explain the next step.",
                    Detail: "The signed-in update flow looked finished before the install actually reopened.",
                    ReporterEmail: "account.runner@example.invalid",
                    InstallationId: "ins-account-support",
                    ApplicationVersion: "6.0.1-preview",
                    ReleaseChannel: "preview",
                    HeadId: "avalonia",
                    Platform: "windows",
                    Arch: "x64",
                    Source: SupportCaseSourceKinds.HubAccount));
            return supportCase.CaseId;
        }

        public string GetFirstRunId()
        {
            HubUserDto user = Accounts.EnsureUser("subject.account-hub-route", "Account Runner", "account.runner@example.invalid");
            InstallLinkingSummaryDto installLinking = InstallLinking.GetSummary("subject.account-hub-route", "subject.account-hub-route");
            AccountCampaignSummary summary = CampaignSpine.GetAccountSummary(user, installLinking);
            Assert.NotEmpty(summary.Runs);
            RunProjection run = summary.Runs
                .OrderByDescending(static item => item.UpdatedAtUtc)
                .First();
            return run.RunId;
        }

        public string GetFirstBuildLabHandoffId()
        {
            HubUserDto user = Accounts.EnsureUser("subject.account-hub-route", "Account Runner", "account.runner@example.invalid");
            InstallLinkingSummaryDto installLinking = InstallLinking.GetSummary("subject.account-hub-route", "subject.account-hub-route");
            AccountCampaignSummary summary = CampaignSpine.GetAccountSummary(user, installLinking);
            Assert.NotEmpty(summary.BuildLabHandoffs);
            BuildLabHandoffProjection handoff = summary.BuildLabHandoffs
                .OrderByDescending(static item => item.UpdatedAtUtc)
                .First();
            return handoff.HandoffId;
        }

        public string GetFirstRulesNavigatorEntryId()
        {
            HubUserDto user = Accounts.EnsureUser("subject.account-hub-route", "Account Runner", "account.runner@example.invalid");
            InstallLinkingSummaryDto installLinking = InstallLinking.GetSummary("subject.account-hub-route", "subject.account-hub-route");
            AccountCampaignSummary summary = CampaignSpine.GetAccountSummary(user, installLinking);
            Assert.NotEmpty(summary.RulesNavigator);
            RulesNavigatorAnswerProjection entry = summary.RulesNavigator
                .OrderBy(static item => item.EntryId, StringComparer.OrdinalIgnoreCase)
                .First();
            return entry.EntryId;
        }

        public string GetFirstCreatorPublicationId()
        {
            HubUserDto user = Accounts.EnsureUser("subject.account-hub-route", "Account Runner", "account.runner@example.invalid");
            InstallLinkingSummaryDto installLinking = InstallLinking.GetSummary("subject.account-hub-route", "subject.account-hub-route");
            AccountCampaignSummary summary = CampaignSpine.GetAccountSummary(user, installLinking);
            Assert.NotEmpty(summary.CreatorPublications);
            CreatorPublicationProjection publication = summary.CreatorPublications
                .OrderByDescending(static item => item.UpdatedAtUtc)
                .ThenBy(static item => item.Title, StringComparer.OrdinalIgnoreCase)
                .First();
            return publication.PublicationId;
        }

        public string GetFirstWorkspaceId()
        {
            HubUserDto user = Accounts.EnsureUser("subject.account-hub-route", "Account Runner", "account.runner@example.invalid");
            InstallLinkingSummaryDto installLinking = InstallLinking.GetSummary("subject.account-hub-route", "subject.account-hub-route");
            AccountCampaignSummary summary = CampaignSpine.GetAccountSummary(user, installLinking);
            Assert.NotEmpty(summary.Workspaces);
            CampaignWorkspaceProjection workspace = summary.Workspaces
                .OrderByDescending(static item => item.Runs.Count)
                .ThenBy(static item => item.CampaignName, StringComparer.OrdinalIgnoreCase)
                .First();
            return workspace.WorkspaceId;
        }

        public void Dispose()
        {
            _provider.Dispose();
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }

        private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = Environments.Development;
            public string ApplicationName { get; set; } = "Chummer.Tests";
            public string ContentRootPath { get; set; } = contentRootPath;
            public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);
        }
    }
}
