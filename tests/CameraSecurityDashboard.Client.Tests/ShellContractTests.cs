using System.Text.Json;
using System.Text.RegularExpressions;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// The server rewrites the static shell per request (<c>&lt;base href&gt;</c>, <c>&lt;title&gt;</c>, the manifest names), and
/// the page must work with or without a service worker. These tests pin the literal forms that contract depends on.
/// </summary>
public sealed partial class ShellContractTests
{
    [Fact]
    public void IndexHtmlKeepsExactlyOneLiteralBaseAndOneTitleForTheServerToRewrite()
    {
        var html = ReadClientFile("wwwroot", "index.html");

        Assert.Equal(1, Occurrences(html, "<base href=\"/\" />"));
        Assert.Equal(1, BaseElement().Count(html));
        Assert.Equal(1, Occurrences(html, "<title>"));
        Assert.Equal(1, Occurrences(html, "</title>"));
    }

    [Fact]
    public void WebManifestKeepsBothNameKeysAndEveryUrlRelative()
    {
        using var manifest = JsonDocument.Parse(ReadClientFile("wwwroot", "manifest.webmanifest"));
        var root = manifest.RootElement;

        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("name").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("short_name").GetString()));
        foreach (var key in new[] { "id", "start_url", "scope" })
        {
            if (root.TryGetProperty(key, out var value))
            {
                Assert.False(value.GetString()!.StartsWith('/'), $"{key} must be relative to the manifest URL.");
            }
        }

        foreach (var icon in root.GetProperty("icons").EnumerateArray())
        {
            Assert.False(icon.GetProperty("src").GetString()!.StartsWith('/'), "Manifest icons must be relative.");
        }
    }

    [Fact]
    public void LoginRedirectHookIsGoneButTheCsrfCookieReaderRemains()
    {
        var html = ReadClientFile("wwwroot", "index.html");

        Assert.DoesNotContain("beginLogin", html, StringComparison.Ordinal);
        Assert.DoesNotContain("/auth/", html, StringComparison.Ordinal);
        Assert.Contains("window.watchfloorSecurity = {", html, StringComparison.Ordinal);
        Assert.Contains("csrfToken: () =>", html, StringComparison.Ordinal);
        Assert.Contains("value.startsWith(\"dashboard_csrf=\")", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ServiceWorkerRegistrationOnlyRunsAtTheOriginRootAndAlwaysFailsSoft()
    {
        var html = ReadClientFile("wwwroot", "index.html");

        Assert.Equal(1, Occurrences(html, "serviceWorker.register("));
        var script = Assert.Single(RegistrationScript().Matches(html)).Groups["body"].Value;
        var capability = script.IndexOf("'serviceWorker' in navigator", StringComparison.Ordinal);
        var rootOnly = script.IndexOf("new URL(document.baseURI).pathname === '/'", StringComparison.Ordinal);
        var register = script.IndexOf("serviceWorker.register('service-worker.js'", StringComparison.Ordinal);
        Assert.True(capability >= 0, "Registration must be gated on 'serviceWorker' in navigator.");
        Assert.True(rootOnly >= 0, "Registration must be gated on the document base path being the origin root.");
        Assert.True(register > capability && register > rootOnly, "Registration must follow both gates.");
        Assert.Matches(CatchesEveryFailure(), script);
    }

    [Fact]
    public void PublishedServiceWorkerDerivesItsBaseFromItsScopeAndKeepsNotificationRouting()
    {
        var worker = ReadClientFile("wwwroot", "service-worker.published.js");

        Assert.DoesNotContain("const base = \"/\"", worker, StringComparison.Ordinal);
        Assert.Contains("self.registration.scope", worker, StringComparison.Ordinal);
        Assert.Contains("requestUrl.pathname.startsWith(baseUrl.pathname + 'api/')", worker, StringComparison.Ordinal);
        Assert.Contains("requestUrl.pathname.startsWith(baseUrl.pathname + 'hubs/')", worker, StringComparison.Ordinal);
        // The browser suite and the notification flow depend on these exact forms.
        Assert.Contains("notificationclick", worker, StringComparison.Ordinal);
        Assert.Contains("target.searchParams.set('incident', incidentId)", worker, StringComparison.Ordinal);
    }

    internal static string ReadClientFile(params string[] relative) => File.ReadAllText(
        Path.Combine([RepositoryRoot.Find(), "src", "CameraSecurityDashboard.Client", .. relative]));

    private static int Occurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    [GeneratedRegex(@"<base\b", RegexOptions.CultureInvariant)]
    private static partial Regex BaseElement();

    [GeneratedRegex(@"<script>(?<body>[^<]*serviceWorker\.register\([^<]*)</script>", RegexOptions.CultureInvariant)]
    private static partial Regex RegistrationScript();

    [GeneratedRegex(@"serviceWorker\.register\([^;]*\)\s*\.catch\(\s*\(\)\s*=>\s*\{\s*\}\s*\)\s*;", RegexOptions.CultureInvariant)]
    private static partial Regex CatchesEveryFailure();
}
