using System.Security.Cryptography;
using System.Text;
using Chummer.Run.Api.Controllers;
using Xunit;

namespace Chummer.Tests;

public sealed class PublicInstallerScriptRendererTests
{
    // Frozen from the pre-extraction renderers with two heads, both architectures
    // and both launch choices. The quoted case also covers absent digests/arches
    // and the Mac DMG filename fallback.
    [Theory]
    [InlineData(false, 24970, "c1191f7ca599dcb8339f75d87fe6dd5ccd8c5245e52dcbfa1f13fa23bbb98ddc",
        25691, "4a685fcd9cacee14d14c896197eb08753d500f554040e17db88f8d2edda5f46d")]
    [InlineData(true, 25024, "6c35e4787e60cac7a512744b331dac3ad3c2491894ff6323960bf6d427c9ed77",
        25745, "c8fdc19d58e0e3d054794b3fafab5f6e0bd7235337a234950978b52a28fe07e4")]
    public void MacRendererPreservesLegacyUtf8Bytes(
        bool quoted, int unixLength, string unixSha256, int windowsLength, string windowsSha256)
    {
        var urls = CreateUrls(quoted);
        var artifacts = CreateMacArtifacts(quoted);
        string rendered = PublicInstallerScriptRenderer.RenderMacInstallBootstrapScript(
            artifacts, urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl);
        string throughController = PublicLandingController.RenderMacInstallBootstrapScript(
            artifacts.Select(artifact => new PublicLandingController.MacInstallBootstrapArtifact(
                artifact.ArtifactId, artifact.HeadId, artifact.Title, artifact.ShortLabel,
                artifact.DownloadUrl, artifact.ClaimCode, artifact.Sha256, artifact.DmgName,
                artifact.Architecture, artifact.LaunchAfterInstall)).ToArray(),
            urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl);

        byte[] bytes = Encoding.UTF8.GetBytes(rendered);
        bool windowsNewlines = Environment.NewLine == "\r\n";
        Assert.Equal(windowsNewlines ? windowsLength : unixLength, bytes.Length);
        Assert.Equal(windowsNewlines ? windowsSha256 : unixSha256,
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
        Assert.Equal(bytes, Encoding.UTF8.GetBytes(throughController));
    }

    [Theory]
    [InlineData(false, 20522, "c837839744fafbba12e11f0a6d609f0324931ec485f0b9769188f52d2a59ab2b")]
    [InlineData(true, 20646, "c7b4cd9f576793d6166349baa79ea333f501b047ba4486b591175886ee5a8889")]
    public void LinuxRendererPreservesLegacyContentAndControllerBytes(bool quoted, int length, string sha256)
    {
        var urls = CreateUrls(quoted);
        var artifacts = CreateLinuxArtifacts(quoted);
        string rendered = PublicInstallerScriptRenderer.RenderLinuxInstallBootstrapScript(
            artifacts, urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl);
        string throughController = PublicLandingController.RenderLinuxInstallBootstrapScript(
            artifacts.Select(artifact => new PublicLandingController.GuidedBootstrapArtifact(
                artifact.ArtifactId, artifact.HeadId, artifact.Title, artifact.ShortLabel,
                artifact.DownloadUrl, artifact.ClaimUrl, artifact.Sha256, artifact.PackageName,
                artifact.Architecture, artifact.LaunchAfterInstall, artifact.InstallFolderName,
                artifact.ExecutableName, artifact.LauncherName, artifact.DesktopEntryName)).ToArray(),
            urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl);

        Assert.Equal(Encoding.UTF8.GetBytes(rendered), Encoding.UTF8.GetBytes(throughController));
        // The raw Linux template follows source-checkout newlines; artifact lines
        // use AppendLine. Normalize newlines only for this cross-platform baseline.
        byte[] bytes = Encoding.UTF8.GetBytes(rendered.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal(length, bytes.Length);
        Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    [Fact]
    public void RendererAndCompatibilityEntryPointsRejectNullArtifactLists()
    {
        var urls = CreateUrls(false);
        Assert.Equal("artifacts", Assert.Throws<ArgumentNullException>(() =>
            PublicInstallerScriptRenderer.RenderMacInstallBootstrapScript(
                null!, urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl)).ParamName);
        Assert.Equal("artifacts", Assert.Throws<ArgumentNullException>(() =>
            PublicInstallerScriptRenderer.RenderLinuxInstallBootstrapScript(
                null!, urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl)).ParamName);
        Assert.Equal("artifacts", Assert.Throws<ArgumentNullException>(() =>
            PublicLandingController.RenderMacInstallBootstrapScript(
                null!, urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl)).ParamName);
        Assert.Equal("artifacts", Assert.Throws<ArgumentNullException>(() =>
            PublicLandingController.RenderLinuxInstallBootstrapScript(
                null!, urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl)).ParamName);
    }

    [Fact]
    public void RendererAndCompatibilityEntryPointsPreserveEmptyListFailures()
    {
        var urls = CreateUrls(false);
        ArgumentException mac = Assert.Throws<ArgumentException>(() =>
            PublicInstallerScriptRenderer.RenderMacInstallBootstrapScript(
                [], urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl));
        ArgumentException linux = Assert.Throws<ArgumentException>(() =>
            PublicInstallerScriptRenderer.RenderLinuxInstallBootstrapScript(
                [], urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl));
        ArgumentException controllerMac = Assert.Throws<ArgumentException>(() =>
            PublicLandingController.RenderMacInstallBootstrapScript(
                [], urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl));
        ArgumentException controllerLinux = Assert.Throws<ArgumentException>(() =>
            PublicLandingController.RenderLinuxInstallBootstrapScript(
                [], urls.PublicBaseUrl, urls.AccountUrl, urls.DownloadsUrl, urls.HelpUrl));

        Assert.Equal("artifacts", mac.ParamName);
        Assert.Equal("artifacts", linux.ParamName);
        Assert.StartsWith("at least one Mac bootstrap artifact is required.", mac.Message, StringComparison.Ordinal);
        Assert.StartsWith("at least one Linux bootstrap artifact is required.", linux.Message, StringComparison.Ordinal);
        Assert.Equal(mac.Message, controllerMac.Message);
        Assert.Equal(linux.Message, controllerLinux.Message);
    }

    private static (string PublicBaseUrl, string AccountUrl, string DownloadsUrl, string HelpUrl) CreateUrls(bool quoted)
    {
        string suffix = quoted ? "?note=runner's&literal=$HOME" : string.Empty;
        return ("https://chummer.run/" + suffix, "https://chummer.run/account/access" + suffix,
            "https://chummer.run/downloads" + suffix, "https://chummer.run/help" + suffix);
    }

    private static PublicInstallerScriptRenderer.MacInstallBootstrapArtifact[] CreateMacArtifacts(bool quoted)
        => new[] { (Head: "avalonia", Arch: "arm64", Launch: true), (Head: "blazor-desktop", Arch: "x64", Launch: false) }
            .Select(choice =>
            {
                string label = choice.Launch ? "Avalonia" : "Blazor Desktop";
                string title = quoted ? "Runner's \"desktop\" $HOME $(printf quoted)"
                    : choice.Launch ? "Avalonia Desktop" : "Blazor Desktop";
                string artifactId = $"{choice.Head}-osx-{choice.Arch}-installer";
                return new PublicInstallerScriptRenderer.MacInstallBootstrapArtifact(
                    ArtifactId: artifactId,
                    HeadId: choice.Head,
                    Title: title + " macOS",
                    ShortLabel: $"Chummer {label} ({choice.Arch})",
                    DownloadUrl: $"https://chummer.run/downloads/file/{artifactId}?ticket=T-1" + (quoted ? "&note=runner's" : string.Empty),
                    ClaimCode: choice.Launch ? "AAAAA-BBBBB-CCCCC-DDDDD" : "EEEEE-FFFFF-GGGGG-HHHHH",
                    Sha256: quoted ? null : new string(choice.Launch ? 'a' : 'b', 64),
                    DmgName: quoted ? " \t" : $"chummer-{artifactId}.dmg",
                    Architecture: quoted ? null : choice.Arch,
                    LaunchAfterInstall: choice.Launch);
            }).ToArray();

    private static PublicInstallerScriptRenderer.GuidedBootstrapArtifact[] CreateLinuxArtifacts(bool quoted)
        => new[] { (Head: "avalonia", Arch: "arm64", Launch: true), (Head: "blazor-desktop", Arch: "x64", Launch: false) }
            .Select(choice =>
            {
                string label = choice.Launch ? "Avalonia" : "Blazor Desktop";
                string title = quoted ? "Runner's \"desktop\" $HOME $(printf quoted)"
                    : choice.Launch ? "Avalonia Desktop" : "Blazor Desktop";
                string artifactId = $"{choice.Head}-linux-{choice.Arch}-installer";
                string suffix = quoted ? "&note=runner's" : string.Empty;
                return new PublicInstallerScriptRenderer.GuidedBootstrapArtifact(
                    ArtifactId: artifactId,
                    HeadId: choice.Head,
                    Title: title + " Linux",
                    ShortLabel: $"Chummer {label} ({choice.Arch})",
                    DownloadUrl: $"https://chummer.run/downloads/file/{artifactId}?ticket=T-1" + suffix,
                    ClaimUrl: $"https://chummer.run/downloads/install/{artifactId}/continue.json?ticket=T-1" + suffix,
                    Sha256: quoted ? null : new string(choice.Launch ? 'a' : 'b', 64),
                    PackageName: $"chummer-{artifactId}.deb",
                    Architecture: quoted ? null : choice.Arch,
                    LaunchAfterInstall: choice.Launch,
                    InstallFolderName: $"{choice.Head}-linux-{choice.Arch}",
                    ExecutableName: choice.Launch ? "Chummer.Avalonia" : "Chummer.Blazor.Desktop",
                    LauncherName: $"chummer6-{choice.Head}",
                    DesktopEntryName: $"chummer6-{choice.Head}.desktop");
            }).ToArray();
}
