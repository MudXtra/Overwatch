using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using CameraSecurityDashboard.Server.Shell;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>One default host (no display-name setting, the harness shell template) shared by the read-only shell requests.</summary>
public sealed class IngressShellHost : IDisposable
{
    internal IngressFactory Factory { get; } = new();

    public void Dispose() => Factory.Dispose();
}

/// <summary>
/// The dashboard shell through the whole app, reached from the Supervisor's address (Cartographer's AppBaseHrefTests, ported from a
/// Razor-rendered base to a server-rewritten static index.html): the single <c>&lt;base href="/" /&gt;</c> becomes the ingress prefix
/// (or stays "/" when the header is absent or invalid), the single title becomes the display name, nothing else changes, and the
/// display name reaches the bootstrap and the manifest too.
/// </summary>
public sealed class IngressShellTests(IngressShellHost host) : IClassFixture<IngressShellHost>
{
    private static readonly string[] DisplayNames = ["Overwatch", "Porch Patrol", "Night Owl", "Security"];

    public static TheoryData<string, string?, string> ShellRequests
    {
        get
        {
            var data = new TheoryData<string, string?, string>();
            foreach (var path in new[] { "/", "/index.html", "/history", "/settings/x" })
            {
                data.Add(path, null, "/");
                data.Add(path, Supervisor.PathBase, Supervisor.PathBase + "/");
                data.Add(path, Supervisor.PathBase + "/", Supervisor.PathBase + "/");
                data.Add(path, "api/hassio_ingress/testtoken", "/");
                data.Add(path, "/api/hassio ingress/testtoken", "/");
                data.Add(path, "/api/hassio_ingress/\"testtoken", "/");
                data.Add(path, "/api/hassio_ingress/'testtoken", "/");
                data.Add(path, "/api/hassio_ingress/<testtoken", "/");
                data.Add(path, "/api/hassio_ingress/testtoken>", "/");
            }

            return data;
        }
    }

    public static TheoryData<string?, int> BrokenShells => new()
    {
        { IngressFactory.ShellTemplate.Replace(ShellHtml.TemplateBaseTag, ShellHtml.TemplateBaseTag + ShellHtml.TemplateBaseTag, StringComparison.Ordinal), 6102 },
        { IngressFactory.ShellTemplate.Replace(ShellHtml.TemplateTitle, string.Empty, StringComparison.Ordinal), 6102 },
        { IngressFactory.ShellTemplate.Replace(ShellHtml.TemplateTitle, ShellHtml.TemplateTitle + "<title>Second</title>", StringComparison.Ordinal), 6102 },
        { IngressFactory.ShellTemplate.Replace(ShellHtml.TemplateBaseTag, "<base href=\"/\">", StringComparison.Ordinal), 6102 },
        { null, 6101 },
    };

    public static TheoryData<string> BrokenManifests => new()
    {
        "{\"name\":\"Watchfloor\",\"start_url\":\"./\"}",
        "{\"short_name\":\"Watchfloor\",\"start_url\":\"./\"}",
        "[\"name\",\"short_name\"]",
        "{\"name\":\"Watchfloor\",",
    };

    [Theory]
    [MemberData(nameof(ShellRequests))]
    public async Task EveryShellRouteServesTheTemplateWithTheIngressBaseAndTheDisplayName(
        string path, string? ingressPath, string expectedBase)
    {
        using var client = ShellHtml.CreatePeerClient(host.Factory, ingressPath);

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(expectedBase, ShellHtml.BaseHref(html));
        Assert.Equal(1, ShellHtml.Occurrences(html, "<base "));
        Assert.Equal(1, ShellHtml.Occurrences(html, "<title>"));
        Assert.Equal(1, ShellHtml.Occurrences(html, "</title>"));
        Assert.Equal("Overwatch", ShellHtml.Title(html));
        Assert.Equal(ShellHtml.Expected(expectedBase, "Overwatch"), html);
    }

    [Theory]
    [InlineData("Overwatch", "mdi:eye-circle")]
    [InlineData("Porch Patrol", "mdi:doorbell-video")]
    [InlineData("Night Owl", "mdi:owl")]
    [InlineData("Security", "mdi:shield-home")]
    public async Task TheDisplayNameIsTheTitleTheBootstrapDisplayAndTheManifestName(string name, string icon)
    {
        await using var factory = new IngressFactory(displayName: name);

        await AssertDisplayAsync(factory, name, icon);
    }

    [Fact]
    public async Task WithoutADisplayNameSettingTheDashboardIsOverwatch()
    {
        await AssertDisplayAsync(host.Factory, "Overwatch", "mdi:eye-circle");
    }

    [Theory]
    [InlineData("Watchtower")]
    [InlineData("overwatch")]
    [InlineData("Overwatch ")]
    [InlineData("Night-Owl")]
    public async Task AnUnknownDisplayNameStopsTheHostAndListsTheFourNames(string configured)
    {
        await using var factory = new IngressFactory(displayName: configured);

        var failure = Assert.Throws<InvalidOperationException>(() => factory.Server);

        Assert.Contains("Dashboard:DisplayName", failure.Message, StringComparison.Ordinal);
        Assert.All(DisplayNames, name => Assert.Contains(name, failure.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void AnAmpersandInAPathBaseIsHtmlEncodedEvenThoughTheHeaderCanNoLongerCarryOne()
    {
        // X-Ingress-Path is validated to /api/hassio_ingress/<token> before it becomes the path base, so a request cannot bring an
        // ampersand; the encoding is the second line of defence for any other caller of Rewrite.
        var shell = new DashboardShell(new StubEnvironment(), DashboardDisplay.FromConfiguration(null), NullLogger<DashboardShell>.Instance);

        var html = shell.Rewrite(IngressFactory.ShellTemplate, new PathString("/api/hassio_ingress/a&b"));

        Assert.Contains("<base href=\"/api/hassio_ingress/a&amp;b/\" />", html, StringComparison.Ordinal);
        Assert.DoesNotContain("a&b", html, StringComparison.Ordinal);
        Assert.Equal("/api/hassio_ingress/a&b/", ShellHtml.BaseHref(html));
    }

    [Theory]
    [InlineData("//evil.test")]
    [InlineData("/\\evil.test")]
    [InlineData("/api/hassio_ingress/t;Domain=evil.test")]
    public async Task AHostileIngressPathNeverReachesTheDocumentBaseTheMediaPathOrTheCookie(string hostile)
    {
        using var client = ShellHtml.CreatePeerClient(host.Factory, hostile);

        var html = await client.GetStringAsync("/");

        Assert.Equal("/", ShellHtml.BaseHref(html));
        Assert.DoesNotContain("evil.test", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/nope.js")]
    [InlineData("/css/nope.css")]
    [InlineData("/_framework/nope.wasm")]
    public async Task AMissingFileIsNotFoundRatherThanTheShell(string path)
    {
        using var client = ShellHtml.CreatePeerClient(host.Factory, Supervisor.PathBase);

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<base", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<title>", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST", "/")]
    [InlineData("POST", "/index.html")]
    [InlineData("POST", "/history")]
    [InlineData("PUT", "/settings/x")]
    [InlineData("DELETE", "/")]
    [InlineData("PATCH", "/manifest.webmanifest")]
    public async Task OnlyGetAndHeadAreAnsweredByTheShell(string method, string path)
    {
        using var client = ShellHtml.CreatePeerClient(host.Factory, Supervisor.PathBase);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(["GET", "HEAD"], response.Content.Headers.Allow);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/history")]
    public async Task HeadAnswersWithTheShellHeadersAndNoBody(string path)
    {
        using var client = ShellHtml.CreatePeerClient(host.Factory, Supervisor.PathBase);
        var shellLength = (await client.GetByteArrayAsync(path)).Length;
        using var request = new HttpRequestMessage(HttpMethod.Head, path);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal<long?>(shellLength, response.Content.Headers.ContentLength);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [MemberData(nameof(BrokenShells))]
    public async Task ABrokenOrMissingShellTemplateIsAServerErrorThatDisclosesNothing(string? template, int loggedEventId)
    {
        var logs = new CapturingLoggerProvider();
        await using var factory = new IngressFactory(
            shellTemplate: template,
            configure: services => services.AddSingleton<ILoggerProvider>(logs));
        using var client = ShellHtml.CreatePeerClient(factory, Supervisor.PathBase);

        foreach (var path in new[] { "/", "/index.html", "/history" })
        {
            using var response = await client.GetAsync(path);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            foreach (var sensitive in new[] { factory.WebRoot, "index.html", "<base", "<title", "Watchfloor", "Exception", Supervisor.PathBase })
            {
                Assert.DoesNotContain(sensitive, body, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Contains(logs.Of<DashboardShell>(LogLevel.Error), entry => entry.EventId.Id == loggedEventId);
    }

    [Theory]
    [MemberData(nameof(BrokenManifests))]
    public async Task AManifestWithoutBothNamesIsNotServed(string manifest)
    {
        var logs = new CapturingLoggerProvider();
        await using var factory = new IngressFactory(configure: services => services.AddSingleton<ILoggerProvider>(logs));
        await File.WriteAllTextAsync(Path.Combine(factory.WebRoot, "manifest.webmanifest"), manifest);
        using var client = ShellHtml.CreatePeerClient(factory, Supervisor.PathBase);

        using var response = await client.GetAsync("/manifest.webmanifest");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("Watchfloor", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains(logs.Of<DashboardShell>(LogLevel.Error), entry => entry.EventId.Id == 6103);
    }

    private static async Task AssertDisplayAsync(IngressFactory factory, string name, string icon)
    {
        using var peer = ShellHtml.CreatePeerClient(factory, Supervisor.PathBase);
        Assert.Equal(ShellHtml.Expected(Supervisor.PathBase + "/", name), await peer.GetStringAsync("/"));

        using var api = factory.CreateIngressClient();
        using var bootstrap = await api.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, bootstrap.StatusCode);
        var payload = await bootstrap.Content.ReadFromJsonAsync<JsonElement>();
        var display = payload.GetProperty("display");
        Assert.Equal(["name", "icon"], display.EnumerateObject().Select(property => property.Name));
        Assert.Equal(name, display.GetProperty("name").GetString());
        Assert.Equal(icon, display.GetProperty("icon").GetString());
        Assert.Equal(Supervisor.UserId, payload.GetProperty("identity").GetProperty("userId").GetString());
        Assert.Equal("user", payload.GetProperty("identity").GetProperty("role").GetString());

        using var manifestResponse = await peer.GetAsync("/manifest.webmanifest");
        Assert.Equal(HttpStatusCode.OK, manifestResponse.StatusCode);
        Assert.Equal("application/manifest+json; charset=utf-8", manifestResponse.Content.Headers.ContentType?.ToString());
        Assert.Equal("no-store", manifestResponse.Headers.CacheControl?.ToString());
        var manifest = JsonNode.Parse(await manifestResponse.Content.ReadAsStringAsync());
        var expected = JsonNode.Parse(IngressFactory.ManifestTemplate)!.AsObject();
        expected["name"] = name;
        expected["short_name"] = name;
        Assert.True(JsonNode.DeepEquals(expected, manifest), manifest?.ToJsonString());

        // Only the owned paths are rewritten: any other file, even one that looks like the shell or the manifest, is served as stored.
        await File.WriteAllTextAsync(Path.Combine(factory.WebRoot, "shell-copy.html"), IngressFactory.ShellTemplate);
        await File.WriteAllTextAsync(Path.Combine(factory.WebRoot, "copy.webmanifest"), IngressFactory.ManifestTemplate);
        foreach (var file in new[] { "static.js", "shell-copy.html", "copy.webmanifest" })
        {
            Assert.Equal(
                await File.ReadAllBytesAsync(Path.Combine(factory.WebRoot, file)),
                await peer.GetByteArrayAsync("/" + file));
        }
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "stub";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = string.Empty;

        public string EnvironmentName { get; set; } = "Testing";

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = string.Empty;
    }
}
