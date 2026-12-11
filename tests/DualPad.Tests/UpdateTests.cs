using DualPad.Core.Config;
using DualPad.Core.Diagnostics;

namespace DualPad.Tests;

public class UpdateTests
{
    private static string Release(string tag, bool pre = false, string? asset = "DualPadSetup.exe",
        string page = "https://github.com/habin-dev/dualpad/releases/tag/") => $$"""
        {"tag_name":"{{tag}}","prerelease":{{(pre ? "true" : "false")}},"draft":false,
         "html_url":"{{page}}{{tag}}",
         "assets":[{"name":"DualPad.exe","browser_download_url":"https://github.com/habin-dev/dualpad/releases/download/{{tag}}/DualPad.exe"},
                   {"name":"{{asset}}","browser_download_url":"https://github.com/habin-dev/dualpad/releases/download/{{tag}}/{{asset}}"}]}
        """;

    [Fact]
    public void OffersOnlyNewerPublishedVersions()
    {
        var u = UpdateChecker.Parse(Release("v0.2.0"), "0.1.0+abc123");
        Assert.NotNull(u);
        Assert.Equal("0.2.0", u!.Version);
        Assert.Equal("https://github.com/habin-dev/dualpad/releases/tag/v0.2.0", u.PageUrl);
        Assert.EndsWith("/v0.2.0/DualPadSetup.exe", u.SetupUrl);

        Assert.Null(UpdateChecker.Parse(Release("v0.1.0"), "0.1.0+abc123"));   // same
        Assert.Null(UpdateChecker.Parse(Release("v0.0.9"), "0.1.0"));          // older
        Assert.Null(UpdateChecker.Parse(Release("v0.3.0", pre: true), "0.1.0")); // prerelease
        Assert.Null(UpdateChecker.Parse(Release("dev"), "0.1.0"));             // rolling build tag
        Assert.NotNull(UpdateChecker.Parse(Release("v0.10.0"), "0.9.3"));      // numeric, not string, order
    }

    [Fact]
    public void NeverLinksOutsideTheProject()
    {
        var u = UpdateChecker.Parse(Release("v9.0.0", page: "https://example.com/x/"), "0.1.0");
        Assert.Equal("https://github.com/habin-dev/dualpad/releases/latest", u!.PageUrl);
        Assert.Null(UpdateChecker.Parse(Release("v9.0.0", asset: "other.exe"), "0.1.0")!.SetupUrl);
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2.3+d88ca0f", "1.2.3")]
    [InlineData("1.2.3-beta.1", "1.2.3")]
    [InlineData("1.2", "1.2.0")]
    public void ParsesVersionStrings(string input, string expected)
    {
        Assert.True(UpdateChecker.TryParse(input, out var v));
        Assert.Equal(expected, v.ToString(3));
    }

    [Fact]
    public void InstallerChoiceIsAppliedOncePerInstallRun()
    {
        var o = new HostOptions();
        Assert.False(o.ApplyInstallerChoice(null, "20261211080000"));  // no installer (portable use)
        Assert.False(o.ApplyInstallerChoice(false, null));
        Assert.True(o.CheckForUpdates);

        Assert.True(o.ApplyInstallerChoice(false, "20261211080000"));  // unticked in the installer
        Assert.False(o.CheckForUpdates);

        o.CheckForUpdates = true;                                       // later turned on in the settings window
        Assert.False(o.ApplyInstallerChoice(false, "20261211080000"));  // same install run: the user's choice wins
        Assert.True(o.CheckForUpdates);

        Assert.True(o.ApplyInstallerChoice(false, "20270101090000"));   // an update installed with it unticked
        Assert.False(o.CheckForUpdates);

        var path = Path.Combine(Path.GetTempPath(), "ipd-" + Guid.NewGuid().ToString("N"), "config.json");
        o.Save(path);
        Assert.Equal("20270101090000", HostOptions.LoadOrCreate(path).InstallerChoiceApplied);
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Fact]
    public void LegacyDataFolderMovesOnceToTheNewName()
    {
        var root = Path.Combine(Path.GetTempPath(), "dp-" + Guid.NewGuid().ToString("N"));
        var legacy = Path.Combine(root, AppPaths.LegacyName);
        var dir = Path.Combine(root, "DualPad");
        Directory.CreateDirectory(Path.Combine(legacy, "certs"));
        File.WriteAllText(Path.Combine(legacy, "certs", "ca.pfx"), "x");

        Assert.True(AppPaths.MigrateLegacy(legacy, dir));
        Assert.True(File.Exists(Path.Combine(dir, "certs", "ca.pfx")));
        Assert.False(Directory.Exists(legacy));

        Directory.CreateDirectory(legacy);                   // both exist: never overwrite the new folder
        Assert.False(AppPaths.MigrateLegacy(legacy, dir));
        Assert.False(AppPaths.MigrateLegacy(Path.Combine(root, "missing"), Path.Combine(root, "other")));
        Directory.Delete(root, true);
    }
}
