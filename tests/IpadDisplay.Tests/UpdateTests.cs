using IpadDisplay.Core.Diagnostics;

namespace IpadDisplay.Tests;

public class UpdateTests
{
    private static string Release(string tag, bool pre = false, string? asset = "IpadDisplaySetup.exe",
        string page = "https://github.com/habin-dev/ipad-display/releases/tag/") => $$"""
        {"tag_name":"{{tag}}","prerelease":{{(pre ? "true" : "false")}},"draft":false,
         "html_url":"{{page}}{{tag}}",
         "assets":[{"name":"IpadDisplay.exe","browser_download_url":"https://github.com/habin-dev/ipad-display/releases/download/{{tag}}/IpadDisplay.exe"},
                   {"name":"{{asset}}","browser_download_url":"https://github.com/habin-dev/ipad-display/releases/download/{{tag}}/{{asset}}"}]}
        """;

    [Fact]
    public void OffersOnlyNewerPublishedVersions()
    {
        var u = UpdateChecker.Parse(Release("v0.2.0"), "0.1.0+abc123");
        Assert.NotNull(u);
        Assert.Equal("0.2.0", u!.Version);
        Assert.Equal("https://github.com/habin-dev/ipad-display/releases/tag/v0.2.0", u.PageUrl);
        Assert.EndsWith("/v0.2.0/IpadDisplaySetup.exe", u.SetupUrl);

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
        Assert.Equal("https://github.com/habin-dev/ipad-display/releases/latest", u!.PageUrl);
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
}
