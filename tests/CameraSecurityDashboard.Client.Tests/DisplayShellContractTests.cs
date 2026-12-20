using System.Text.Json;
using System.Text.RegularExpressions;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// The static shell carries the default display name. The server replaces the single <c>&lt;title&gt;</c> and the
/// manifest <c>name</c>/<c>short_name</c> with the configured display name on every response.
/// </summary>
public sealed partial class DisplayShellContractTests
{
    [Fact]
    public void StaticTitleIsTheDefaultDisplayNameInTheLiteralFormTheServerRewrites()
    {
        var html = ShellContractTests.ReadClientFile("wwwroot", "index.html");

        Assert.Single(Title().Matches(html));
        Assert.Contains("<title>Overwatch</title>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Watchfloor", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ManifestLinkSendsTheHomeAssistantSessionCookie()
    {
        var html = ShellContractTests.ReadClientFile("wwwroot", "index.html");

        var link = Assert.Single(ManifestLink().Matches(html));
        Assert.Contains("crossorigin=\"use-credentials\"", link.Value, StringComparison.Ordinal);
        Assert.Contains("href=\"manifest.webmanifest\"", link.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void WebManifestNamesAreTheDefaultDisplayNameUnderBothKeys()
    {
        using var manifest = JsonDocument.Parse(ShellContractTests.ReadClientFile("wwwroot", "manifest.webmanifest"));

        Assert.Equal("Overwatch", manifest.RootElement.GetProperty("name").GetString());
        Assert.Equal("Overwatch", manifest.RootElement.GetProperty("short_name").GetString());
    }

    [GeneratedRegex(@"<title>[^<]*</title>", RegexOptions.CultureInvariant)]
    private static partial Regex Title();

    [GeneratedRegex(@"<link\b[^>]*\brel=""manifest""[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex ManifestLink();
}
