using System.Collections.Concurrent;
using System.Text.Json;
using CameraSecurityDashboard.BrowserTests.Fixtures;
using Microsoft.Playwright;

namespace CameraSecurityDashboard.BrowserTests;

/// <summary>
/// The panel the way Home Assistant serves it: real Chrome → a stand-in for Home Assistant/Supervisor that strips the
/// <c>/api/hassio_ingress/testtoken</c> prefix and adds the header chain → the real dashboard server (real Kestrel, the
/// published client as its web root). Nothing here talks to the app directly except the tests that prove it refuses to.
/// </summary>
public sealed class IngressBrowserTests : IAsyncLifetime
{
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public async Task InitializeAsync()
    {
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new()
        {
            Headless = true,
            ExecutablePath = "/usr/bin/google-chrome",
            Args = ["--no-sandbox"],
        });
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
        _playwright?.Dispose();
    }

    [Theory]
    [InlineData(null, "Overwatch")]
    [InlineData("Overwatch", "Overwatch")]
    [InlineData("Porch Patrol", "Porch Patrol")]
    [InlineData("Night Owl", "Night Owl")]
    [InlineData("Security", "Security")]
    public async Task TheShellCarriesTheIngressDocumentBaseAndTheSelectedNameAsTitle(string? option, string expectedTitle)
    {
        await using var server = new IngressServer(ClientRoot(), option);
        await server.StartAsync();
        await using var proxy = await IngressProxy.StartAsync(server.Address);
        await using var context = await _browser!.NewContextAsync();
        var page = await context.NewPageAsync();

        var response = await page.GotoAsync(proxy.PanelUrl);

        Assert.Equal(200, response!.Status);
        Assert.Equal(proxy.PanelUrl, await page.EvaluateAsync<string>("document.baseURI"));
        Assert.Equal(expectedTitle, await page.TitleAsync());
        Assert.Equal("no-store", response.Headers["cache-control"]);
        Assert.Empty(proxy.Rejected);
    }

    [Fact]
    public async Task OnlyTheSupervisorIsServedAnythingElseGetsAnEmptyForbidden()
    {
        await using var server = new IngressServer(ClientRoot());
        await server.StartAsync();
        await using var proxy = await IngressProxy.StartAsync(server.Address);
        await using var context = await _browser!.NewContextAsync();
        var page = await context.NewPageAsync();

        // The browser straight at the app's own port: no Supervisor, no peer, no panel. (Chrome reports a navigation to an
        // empty 403 as a failed load, so the answers are read through the browser context's request API.)
        var direct = await context.APIRequest.GetAsync(server.Address.ToString());
        Assert.Equal(403, direct.Status);
        Assert.Empty(await direct.BodyAsync());
        await Assert.ThrowsAsync<PlaywrightException>(() => page.GotoAsync(server.Address.ToString()));

        // The same panel through a proxy that is not the Supervisor.
        proxy.Peer = "10.0.0.9";
        var wrongPeer = await context.APIRequest.GetAsync(proxy.PanelUrl);
        Assert.Equal(403, wrongPeer.Status);
        Assert.Empty(await wrongPeer.BodyAsync());

        // The container's health probe is the one thing that is not gated.
        var health = await context.APIRequest.GetAsync(new Uri(server.Address, "healthz").ToString());
        Assert.Equal(200, health.Status);
    }

    [Theory]
    [InlineData("Overwatch", "mdi:eye-circle")]
    [InlineData("Porch Patrol", "mdi:doorbell-video")]
    [InlineData("Night Owl", "mdi:owl")]
    [InlineData("Security", "mdi:shield-home")]
    public async Task ThePanelBootsBelowThePrefixShowsTheSelectedNameAndIconAndNothingEscapesThePrefix(string option, string icon)
    {
        await using var server = new IngressServer(ClientRoot(), option);
        await server.StartAsync();
        await using var proxy = await IngressProxy.StartAsync(server.Address);
        await using var context = await _browser!.NewContextAsync();
        var page = await context.NewPageAsync();
        var urls = new ConcurrentQueue<string>();
        var sockets = new ConcurrentQueue<string>();
        var errors = new ConcurrentQueue<string>();
        page.Request += (_, request) => urls.Enqueue(request.Url);
        page.WebSocket += (_, socket) => sockets.Enqueue(socket.Url);
        page.PageError += (_, message) => errors.Enqueue(message);

        await page.GotoAsync(proxy.PanelUrl);

        await Assertions.Expect(page.Locator("[data-display-name]")).ToHaveTextAsync(option);
        await Assertions.Expect(page.Locator($"svg[data-display-icon='{icon}']")).ToBeVisibleAsync();
        Assert.Equal($"Monitor · {option}", await page.TitleAsync()); // the page title the client sets once it has started
        Assert.Equal(0, await page.Locator("[data-not-signed-in]").CountAsync());
        await WaitForAsync(() => !sockets.IsEmpty && proxy.Forwarded.Any(line => line.StartsWith("POST /hubs/state/negotiate", StringComparison.Ordinal)));

        Assert.Empty(proxy.Rejected);
        Assert.Empty(errors);
        Assert.All(urls.Where(url => !url.StartsWith("data:", StringComparison.Ordinal) && !url.StartsWith("blob:", StringComparison.Ordinal)),
            url => Assert.StartsWith(proxy.PanelUrl, url, StringComparison.Ordinal));
        Assert.All(sockets, url => Assert.StartsWith(proxy.PanelUrl.Replace("http://", "ws://", StringComparison.Ordinal) + "hubs/state", url, StringComparison.Ordinal));
        Assert.Contains("GET /api/v1/bootstrap", proxy.Forwarded);
        Assert.DoesNotContain(urls, url => url.Contains("service-worker", StringComparison.Ordinal));
        Assert.Equal(0, await page.EvaluateAsync<int>("navigator.serviceWorker.getRegistrations().then(registrations => registrations.length)"));
    }

    [Fact]
    public async Task TheCsrfCookieIsScopedToThePrefixReadableByThePageAndStateChangesNeedItsPair()
    {
        await using var server = new IngressServer(ClientRoot());
        await server.StartAsync();
        await using var proxy = await IngressProxy.StartAsync(server.Address);
        proxy.UserId = "admin-1"; // only an administrator gets past the alarm gate to the endpoint; an ordinary user is told 403
        await using var context = await _browser!.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(proxy.PanelUrl);
        await Assertions.Expect(page.Locator("[data-display-name]")).ToBeVisibleAsync();
        await WaitForAsync(() => proxy.Forwarded.Any(line => line == "GET /api/v1/bootstrap"));

        var cookie = Assert.Single(await context.CookiesAsync(), candidate => candidate.Name == "dashboard_csrf");
        Assert.Equal(IngressProxy.Prefix + "/", cookie.Path);
        Assert.False(cookie.HttpOnly);
        Assert.Equal(SameSiteAttribute.Lax, cookie.SameSite);

        // From the page itself, with relative URLs: the same-origin Origin, the prefix-scoped cookie and the header all travel.
        var accepted = await page.EvaluateAsync<int>("""
            async () => {
                const token = watchfloorSecurity.csrfToken();
                if (!token) return -1;
                return (await fetch('api/v1/alarm/intents', { method: 'POST', headers: { 'X-CSRF-Token': token }, credentials: 'same-origin' })).status;
            }
            """);
        Assert.Equal(409, accepted); // reached the alarm endpoint as an administrator (no verified sirens): Origin, cookie and token all passed
        var withoutToken = await page.EvaluateAsync<int>(
            "async () => (await fetch('api/v1/alarm/intents', { method: 'POST', credentials: 'same-origin' })).status");
        Assert.Equal(400, withoutToken);
    }

    [Theory]
    [InlineData("user-1", "user")]
    [InlineData("admin-1", "administrator")]
    [InlineData("ghost-9", "user")]
    public async Task TheRoleTheBrowserSeesIsTheServersResolutionOfTheSupervisorsUser(string userId, string role)
    {
        await using var server = new IngressServer(ClientRoot());
        await server.StartAsync();
        await using var proxy = await IngressProxy.StartAsync(server.Address);
        proxy.UserId = userId;
        await using var context = await _browser!.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(proxy.PanelUrl);
        await Assertions.Expect(page.Locator("[data-display-name]")).ToBeVisibleAsync();

        var json = await page.EvaluateAsync<string>("async () => JSON.stringify(await (await fetch('api/v1/bootstrap')).json())");
        using var bootstrap = JsonDocument.Parse(json);
        var identity = bootstrap.RootElement.GetProperty("identity");
        Assert.Equal(userId, identity.GetProperty("userId").GetString());
        Assert.Equal(role, identity.GetProperty("role").GetString());
        var configuration = await page.EvaluateAsync<int>("async () => (await fetch('api/v1/configuration')).status");
        Assert.Equal(role == "administrator" ? 200 : 403, configuration);
    }

    [Fact]
    public async Task WithoutTheSupervisorsUserTheShellLoadsAndTheClientAsksForTheSidebarWithoutAnyLoginRedirect()
    {
        await using var server = new IngressServer(ClientRoot());
        await server.StartAsync();
        await using var proxy = await IngressProxy.StartAsync(server.Address);
        proxy.UserId = null;
        await using var context = await _browser!.NewContextAsync();
        var page = await context.NewPageAsync();
        var urls = new ConcurrentQueue<string>();
        page.Request += (_, request) => urls.Enqueue(request.Url);

        var response = await page.GotoAsync(proxy.PanelUrl);

        Assert.Equal(200, response!.Status);
        await Assertions.Expect(page.Locator("[data-not-signed-in]")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("[data-not-signed-in]")).ToContainTextAsync("Home Assistant sidebar");
        Assert.Equal(proxy.PanelUrl, page.Url);
        Assert.DoesNotContain(urls, url => url.Contains("/auth/", StringComparison.Ordinal));
        Assert.Empty(proxy.Rejected);
    }

    [Fact]
    public async Task TheRuntimeLoadsItsCompressedWasmBehindIngressThatDoesNotNegotiateEncoding()
    {
        // Home Assistant Ingress does not forward Accept-Encoding; the stand-in drops it the same way here, so only the
        // client-side loader can avoid the uncompressed .wasm.
        await using var server = new IngressServer(ClientRoot());
        await server.StartAsync();
        await using var proxy = await IngressProxy.StartAsync(server.Address);
        proxy.UserId = "admin-1";
        await using var context = await _browser!.NewContextAsync();
        await context.RouteAsync("**/*", route =>
        {
            var headers = new Dictionary<string, string>(route.Request.Headers);
            headers.Remove("accept-encoding");
            return route.ContinueAsync(new() { Headers = headers });
        });
        var page = await context.NewPageAsync();
        var urls = new ConcurrentQueue<string>();
        page.Request += (_, request) => urls.Enqueue(new Uri(request.Url).AbsolutePath);

        await page.GotoAsync(proxy.PanelUrl);
        await page.Locator("[data-main-camera]").WaitForAsync(new() { Timeout = 30000 });

        var wasm = urls.Where(url => url.Contains("/_framework/", StringComparison.Ordinal) &&
            (url.EndsWith(".wasm", StringComparison.Ordinal) || url.EndsWith(".wasm.gz", StringComparison.Ordinal))).ToArray();
        Assert.NotEmpty(wasm);
        Assert.All(wasm, url => Assert.EndsWith(".wasm.gz", url, StringComparison.Ordinal));
        Assert.All(wasm, url => Assert.StartsWith(IngressProxy.Prefix + "/_framework/", url, StringComparison.Ordinal));
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
        Assert.Empty(proxy.Rejected);
    }

    [Fact]
    public async Task TheLoaderIntegrityHashMatchesTheBrowsersSha256()
    {
        await using var server = new IngressServer(ClientRoot());
        await server.StartAsync();
        await using var proxy = await IngressProxy.StartAsync(server.Address);
        proxy.UserId = "admin-1";
        await using var context = await _browser!.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(proxy.PanelUrl);
        await page.WaitForFunctionAsync("typeof window.watchfloorBoot?.sha256 === 'function'");

        // The fallback hash is what plain-http LAN pages (no crypto.subtle) use to check every inflated .wasm.
        var matches = await page.EvaluateAsync<bool>("""
            async () => {
              for (const length of [0, 1, 55, 56, 63, 64, 65, 1000, 100003]) {
                const bytes = new Uint8Array(length);
                for (let i = 0; i < length; i++) bytes[i] = (i * 131 + 7) & 255;
                const expected = new Uint8Array(await crypto.subtle.digest('SHA-256', bytes));
                const actual = window.watchfloorBoot.sha256(bytes);
                if (expected.length !== actual.length || expected.some((value, index) => value !== actual[index])) return false;
              }
              return true;
            }
            """);
        Assert.True(matches);
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        for (var attempt = 0; attempt < 400 && !predicate(); attempt++)
        {
            await Task.Delay(25);
        }

        Assert.True(predicate(), "The expected request did not happen within 10 seconds.");
    }

    private static string ClientRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "CameraSecurityDashboard.slnx")))
        {
            current = current.Parent;
        }

        var root = current?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        var clientRoot = Path.Combine(root, "artifacts", "browser-client", "wwwroot");
        return File.Exists(Path.Combine(clientRoot, "index.html"))
            ? clientRoot
            : throw new InvalidOperationException("Build the Release client before running browser tests.");
    }
}
