using System.Net;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>Reads the served shell the way a browser does (entities decoded) and builds the one output the shell may produce.</summary>
internal static class ShellHtml
{
    public const string TemplateBaseTag = "<base href=\"/\" />";
    public const string TemplateTitle = "<title>Watchfloor</title>";

    public static string BaseHref(string html)
    {
        const string marker = "<base href=\"";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "The page has no <base href=\"...\"> tag.");
        start += marker.Length;
        var end = html.IndexOf('"', start);
        Assert.True(end > start, "The href of <base> is not closed.");
        return WebUtility.HtmlDecode(html[start..end]);
    }

    public static string Title(string html)
    {
        var start = html.IndexOf("<title>", StringComparison.Ordinal);
        Assert.True(start >= 0, "The page has no <title>.");
        start += "<title>".Length;
        var end = html.IndexOf("</title>", start, StringComparison.Ordinal);
        Assert.True(end >= start, "The <title> is not closed.");
        return WebUtility.HtmlDecode(html[start..end]);
    }

    public static int Occurrences(string text, string value)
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

    /// <summary>The harness template with exactly the two substitutions the shell is allowed to make, and nothing else.</summary>
    public static string Expected(string baseHref, string title) =>
        IngressFactory.ShellTemplate
            .Replace(TemplateBaseTag, $"<base href=\"{WebUtility.HtmlEncode(baseHref)}\" />", StringComparison.Ordinal)
            .Replace(TemplateTitle, $"<title>{WebUtility.HtmlEncode(title)}</title>", StringComparison.Ordinal);

    /// <summary>
    /// A client that reaches the app from the Supervisor's address (the peer gate admits nothing else) with an optional, unvalidated
    /// <c>X-Ingress-Path</c>, and no cookie handling, so every request is exactly what the test wrote.
    /// </summary>
    public static HttpClient CreatePeerClient(IngressFactory factory, string? ingressPath = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        Assert.True(client.DefaultRequestHeaders.TryAddWithoutValidation(Supervisor.TestPeerHeader, Supervisor.Peer));
        if (ingressPath is not null)
        {
            Assert.True(client.DefaultRequestHeaders.TryAddWithoutValidation("X-Ingress-Path", ingressPath));
        }

        return client;
    }
}
