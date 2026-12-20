using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using CameraSecurityDashboard.Server.Media;
using CameraSecurityDashboard.Server.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;
using HeaderSameSiteMode = Microsoft.Net.Http.Headers.SameSiteMode;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>
/// The panel as a browser in the Home Assistant sidebar sees it (Cartographer's ingress.spec.ts, ported to in-process requests): the
/// page is https://dashboard.test/api/hassio_ingress/testtoken/, every URL is resolved against the document base the shell declares,
/// exactly as a browser resolves it, and <see cref="SupervisorProxyHandler"/> plays the Supervisor (prefix stripped, chain added,
/// anything outside the prefix answered by "Home Assistant" with 404).
/// </summary>
public sealed partial class IngressEndToEndTests
{
    private const string Prefix = Supervisor.PathBase;
    private const string SessionId = "0123456789abcdef0123456789abcdef";
    private const string Upstream = "/api/hls/abc123/";
    private static readonly Uri Page = new(Supervisor.ExternalOrigin + Prefix + "/");
    private static readonly Uri App = new("http://app.internal/");

    private static readonly string LowLatencyPlaylist = Lines(
        "#EXTM3U",
        "#EXT-X-VERSION:9",
        "#EXT-X-TARGETDURATION:4",
        "#EXT-X-SERVER-CONTROL:CAN-BLOCK-RELOAD=YES,PART-HOLD-BACK=3.000",
        "#EXT-X-PART-INF:PART-TARGET=1.000",
        "#EXT-X-MEDIA-SEQUENCE:7",
        "#EXT-X-MAP:URI=\"init.mp4\"",
        "#EXT-X-PART:DURATION=1.000,URI=\"./segment/7.0.m4s\",INDEPENDENT=YES",
        "#EXTINF:4.000,",
        "./segment/7.m4s",
        "#EXT-X-PRELOAD-HINT:TYPE=PART,URI=\"./segment/8.0.m4s\"");

    public static TheoryData<string?, bool, int> RefusedUpgrades => new()
    {
        { null, true, StatusCodes.Status400BadRequest },
        { "https://evil.test", true, StatusCodes.Status400BadRequest },
        { "https://dashboard.test.evil.test", true, StatusCodes.Status400BadRequest },
        { "null", true, StatusCodes.Status400BadRequest },
        { Supervisor.ExternalOrigin, false, StatusCodes.Status401Unauthorized },
    };

    // (a) Relative URLs stay under the prefix; a root-absolute one leaves the panel.
    [Fact]
    public async Task EveryRelativeUrlOfThePageResolvesUnderThePrefixAndReachesTheAppWithoutIt()
    {
        await using var factory = new IngressFactory();
        WriteWebRootFile(factory, "js/watchfloor-live.js", "window.watchfloorLive = {};");
        WriteWebRootFile(factory, "css/app.css", "body { margin: 0; }");
        using var browser = new IngressBrowser(factory);

        await browser.OpenAsync();

        Assert.Equal(Page, browser.DocumentBase);
        Assert.Equal([App], browser.Proxy.Forwarded);
        using (var bootstrap = await browser.FetchAsync(HttpMethod.Get, "api/v1/bootstrap"))
        {
            Assert.Equal(HttpStatusCode.OK, bootstrap.StatusCode);
            var payload = await bootstrap.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(Supervisor.UserId, payload.GetProperty("identity").GetProperty("userId").GetString());
        }

        using (var cameras = await browser.FetchAsync(HttpMethod.Get, "api/v1/cameras"))
        {
            Assert.Equal(HttpStatusCode.OK, cameras.StatusCode);
            Assert.NotEqual(0, (await cameras.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());
        }

        Assert.False(string.IsNullOrEmpty(await NegotiateAsync(browser)));
        using (var manifest = await browser.FetchAsync(HttpMethod.Get, "manifest.webmanifest"))
        {
            Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
            Assert.Equal("Overwatch", (await manifest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());
        }

        foreach (var file in new[] { "js/watchfloor-live.js", "css/app.css", "static.js" })
        {
            using var response = await browser.FetchAsync(HttpMethod.Get, file);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(
                await File.ReadAllBytesAsync(Path.Combine(factory.WebRoot, file)),
                await response.Content.ReadAsByteArrayAsync());
        }

        // Root-absolute, the same URL is Home Assistant's own path on Home Assistant's origin: it never reaches the app. This is why
        // the client must build every URL relative to the document base.
        Assert.Equal(new Uri(Supervisor.ExternalOrigin + "/api/v1/bootstrap"), browser.Resolve("/api/v1/bootstrap"));
        var reached = browser.Proxy.Forwarded.Count;
        using (var escaped = await browser.SendAsync(HttpMethod.Get, "/api/v1/bootstrap"))
        {
            Assert.Equal(HttpStatusCode.NotFound, escaped.StatusCode);
        }

        Assert.Equal(reached, browser.Proxy.Forwarded.Count);
    }

    // (b) The double-submit cookie belongs to this panel only.
    [Fact]
    public async Task TheCsrfCookieIsIssuedOnceScopedToThePrefixSecureLaxAndReadableByThePage()
    {
        await using var factory = new IngressFactory();
        using var browser = new IngressBrowser(factory);
        await browser.OpenAsync();

        using var first = await browser.FetchAsync(HttpMethod.Get, "api/v1/bootstrap");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var cookie = Assert.Single(SetCookieHeaderValue.ParseList(first.Headers.GetValues(HeaderNames.SetCookie).ToList()));
        Assert.Equal(DashboardSecurityMiddleware.CsrfCookieName, cookie.Name.ToString());
        Assert.Matches("^[A-Za-z0-9_-]{43}$", cookie.Value.ToString());
        Assert.Equal(Prefix + "/", cookie.Path.ToString());
        Assert.Equal(HeaderSameSiteMode.Lax, cookie.SameSite);
        Assert.True(cookie.Secure);
        Assert.False(cookie.HttpOnly);
        Assert.False(cookie.Domain.HasValue);

        // document.cookie at the page URL holds it; the browser returns it under this prefix only, not to another panel or to Home
        // Assistant's own paths on the same origin.
        Assert.Equal(cookie.Value.ToString(), browser.CsrfToken);
        Assert.Empty(browser.Cookies.GetCookieHeader(new Uri(Supervisor.ExternalOrigin + "/api/hassio_ingress/othertoken/api/v1/bootstrap")));
        Assert.Empty(browser.Cookies.GetCookieHeader(new Uri(Supervisor.ExternalOrigin + "/api/v1/bootstrap")));

        using var second = await browser.FetchAsync(HttpMethod.Get, "api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.False(second.Headers.Contains(HeaderNames.SetCookie));
        Assert.Equal(cookie.Value.ToString(), browser.CsrfToken);
    }

    // (c) The media session path is root-relative with the prefix, and the client can use it as given.
    [Fact]
    public async Task AMediaSessionPathCarriesThePrefixAndRoundTripsThroughTheProxy()
    {
        await using var factory = new IngressFactory();
        using var browser = await OpenWithCsrfCookieAsync(factory);

        var path = await CreateMediaSessionAsync(browser, "sample-camera-01");

        Assert.Matches(MediaSessionPath(), path);
        var reached = browser.Proxy.Forwarded.Count;
        using (var unprefixed = await browser.SendAsync(HttpMethod.Delete, path[Prefix.Length..]))
        {
            Assert.Equal(HttpStatusCode.NotFound, unprefixed.StatusCode);
            Assert.Equal(reached, browser.Proxy.Forwarded.Count);
        }

        using (var released = await browser.FetchAsync(HttpMethod.Delete, path))
        {
            Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
        }

        using var again = await browser.FetchAsync(HttpMethod.Delete, path);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    // (d) HLS references are written under the PathBase, and nothing that was rejected before is accepted now.
    [Theory]
    [InlineData(Prefix)]
    [InlineData("")]
    public void TheHlsBrokerWritesEveryReferenceUnderThePathBase(string prefix)
    {
        var broker = new HlsManifestBroker();

        var rewritten = broker.Rewrite(SessionId, Upstream + "playlist.m3u8", LowLatencyPlaylist, new PathString(prefix));

        Assert.Equal(ExpectedLowLatency(prefix), rewritten);
        Assert.DoesNotContain("abc123", rewritten, StringComparison.Ordinal);
        foreach (var resource in new[] { "init.mp4", "segment/7.0.m4s", "segment/7.m4s", "segment/8.0.m4s" })
        {
            Assert.True(broker.TryResolve(SessionId, Key(Upstream + resource), out var path));
            Assert.Equal(Upstream + resource, path);
        }
    }

    [Fact]
    public void WithoutAPathBaseTheReferencesStayAtTheRoot()
    {
        var broker = new HlsManifestBroker();

        Assert.Equal(ExpectedLowLatency(string.Empty), broker.Rewrite(SessionId, Upstream + "playlist.m3u8", LowLatencyPlaylist, PathString.Empty));
    }

    [Fact]
    public void ANestedPlaylistIsReferencedAndRewrittenUnderThePathBase()
    {
        var broker = new HlsManifestBroker();
        const string variant = "#EXT-X-STREAM-INF:BANDWIDTH=2000000,CODECS=\"avc1.640028\"";

        var master = broker.Rewrite(
            SessionId, Upstream + "master_playlist.m3u8", Lines("#EXTM3U", variant, "playlist.m3u8"), new PathString(Prefix));

        Assert.Equal(Lines("#EXTM3U", variant, Asset(Prefix, "playlist.m3u8")), master);
        Assert.True(broker.TryResolve(SessionId, Key(Upstream + "playlist.m3u8"), out var nested));
        Assert.Equal(ExpectedLowLatency(Prefix), broker.Rewrite(SessionId, nested!, LowLatencyPlaylist, new PathString(Prefix)));
    }

    [Theory]
    [InlineData("https://attacker.invalid/api/hls/abc123/segment/1.m4s")]
    [InlineData("//attacker.invalid/api/hls/abc123/segment/1.m4s")]
    [InlineData("../other/playlist.m3u8")]
    [InlineData("segment/%2e%2e/1.m4s")]
    [InlineData("segment\\1.m4s")]
    [InlineData("segment/1.m4s?token=1")]
    [InlineData("segment/1.m4s#part")]
    [InlineData("segment/1.ts")]
    [InlineData("index.m3u8")]
    [InlineData("/api/hls/other999/segment/1.m4s")]
    [InlineData(Prefix + "/api/v1/media/sessions/x/assets/y")]
    public void AReferenceOutsideTheUpstreamStreamIsStillRejectedWithAPathBase(string reference)
    {
        var broker = new HlsManifestBroker();
        var asLine = Lines("#EXTM3U", "segment/1.m4s", reference);
        var asAttribute = Lines("#EXTM3U", $"#EXT-X-MAP:URI=\"{reference}\"", "segment/1.m4s");

        Assert.Throws<InvalidDataException>(() =>
            broker.Rewrite(SessionId, Upstream + "playlist.m3u8", asLine, new PathString(Prefix)));
        Assert.Throws<InvalidDataException>(() =>
            broker.Rewrite(SessionId, Upstream + "playlist.m3u8", asAttribute, new PathString(Prefix)));

        Assert.Equal(0, broker.ResourceCount(SessionId));
    }

    [Theory]
    [InlineData("/api/hls/abc123/../x/playlist.m3u8", "#EXTM3U\n")]
    [InlineData("/api/hls/abc123/playlist.m3u8?x=1", "#EXTM3U\n")]
    [InlineData("/api/hls/abc123/segment/1.m4s.m3u8", "#EXTM3U\n")]
    [InlineData("/api/hls/abc123/playlist.m3u8", "segment/1.m4s\n")]
    public void AnInvalidManifestIsStillRejectedWithAPathBase(string manifestPath, string manifest)
    {
        Assert.Throws<InvalidDataException>(() =>
            new HlsManifestBroker().Rewrite(SessionId, manifestPath, manifest, new PathString(Prefix)));
    }

    [Fact]
    public void AnOversizedManifestAndAnExhaustedSessionCapacityAreStillRejected()
    {
        var broker = new HlsManifestBroker(maximumSessions: 1);
        var playlist = Upstream + "playlist.m3u8";

        Assert.Throws<InvalidDataException>(() =>
            broker.Rewrite(SessionId, playlist, "#EXTM3U\n" + new string('#', 256 * 1024), new PathString(Prefix)));
        broker.Rewrite("session-a", playlist, Lines("#EXTM3U", "segment/1.m4s"), new PathString(Prefix));
        Assert.Throws<InvalidOperationException>(() =>
            broker.Rewrite("session-b", playlist, Lines("#EXTM3U", "segment/1.m4s"), new PathString(Prefix)));
    }

    [Fact]
    public async Task HlsPlaylistsServedThroughTheProxyReferenceOnlyPrefixedUrlsThatRoundTrip()
    {
        var upstream = new FakeHlsUpstream();
        await using var factory = new IngressFactory(configure: services =>
        {
            services.RemoveAll<IHomeAssistantMediaCommands>();
            services.AddSingleton<IHomeAssistantMediaCommands>(new StreamCommands());
            services.AddHttpClient("home-assistant-media").ConfigurePrimaryHttpMessageHandler(upstream.CreateHandler);
        });
        using var browser = await OpenWithCsrfCookieAsync(factory);
        var sessionPath = await CreateMediaSessionAsync(browser, "sample-camera-01");
        var assets = $"{Prefix}/api/v1/media/sessions/{sessionPath[(sessionPath.LastIndexOf('/') + 1)..]}/assets/";

        // The upstream playlist has no parts, so the app falls back to the master playlist, whose one reference is the nested playlist.
        var masterUri = browser.Resolve(sessionPath);
        var master = await FetchPlaylistAsync(browser, masterUri);
        var nestedUri = new Uri(masterUri, Assert.Single(References(master)));
        Assert.StartsWith(Supervisor.ExternalOrigin + assets, nestedUri.AbsoluteUri, StringComparison.Ordinal);

        // hls.js resolves a playlist's references against the playlist URL; each one is under the prefix and reaches the asset.
        var media = await FetchPlaylistAsync(browser, nestedUri);
        var references = References(media);
        Assert.Equal(3, references.Count);
        var bodies = new List<string>();
        foreach (var reference in references)
        {
            var uri = new Uri(nestedUri, reference);
            Assert.StartsWith(Supervisor.ExternalOrigin + assets, uri.AbsoluteUri, StringComparison.Ordinal);
            using var asset = await browser.FetchAsync(HttpMethod.Get, uri.AbsoluteUri);
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            bodies.Add(await asset.Content.ReadAsStringAsync());
        }

        Assert.Equal(["init-bytes", "segment-7", "segment-8"], bodies);
        Assert.DoesNotContain("abc123", master + media, StringComparison.Ordinal);
        Assert.All(upstream.Requested, path => Assert.StartsWith("/core/api/hls/abc123/", path, StringComparison.Ordinal));
    }

    // (e) SignalR through the prefix: negotiate as the page does, then the upgrade as the Supervisor forwards it.
    [Fact]
    public async Task TheStateHubNegotiatesThroughThePrefixAndUpgradesWithTheSupervisorChain()
    {
        await using var factory = new IngressFactory();
        using var browser = await OpenWithCsrfCookieAsync(factory);
        var token = await NegotiateAsync(browser);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var socket = await ConnectStateHubAsync(factory, token, Supervisor.ExternalOrigin, chain: true);
        await socket.SendAsync(
            Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, timeout.Token);

        Assert.Equal("{}\u001e", await ReceiveTextAsync(socket, timeout.Token));
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
    }

    [Theory]
    [MemberData(nameof(RefusedUpgrades))]
    public async Task AnUpgradeWithoutTheSameOriginOrWithoutTheChainNeverReachesTheHub(string? origin, bool chain, int status)
    {
        await using var factory = new IngressFactory();
        using var browser = await OpenWithCsrfCookieAsync(factory);
        var token = await NegotiateAsync(browser);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ConnectStateHubAsync(factory, token, origin, chain));

        Assert.EndsWith($"status code: {status}", failure.Message, StringComparison.Ordinal);
    }

    [GeneratedRegex("^/api/hassio_ingress/testtoken/api/v1/media/sessions/[0-9a-f]{32}$")]
    private static partial Regex MediaSessionPath();

    private static string Lines(params string[] lines) => string.Join('\n', lines) + "\n";

    private static string Key(string upstreamPath) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(upstreamPath)));

    private static string Asset(string prefix, string upstreamResource) =>
        $"{prefix}/api/v1/media/sessions/{SessionId}/assets/{Key(Upstream + upstreamResource)}";

    private static string ExpectedLowLatency(string prefix) => Lines(
        "#EXTM3U",
        "#EXT-X-VERSION:9",
        "#EXT-X-TARGETDURATION:4",
        "#EXT-X-SERVER-CONTROL:CAN-BLOCK-RELOAD=YES,PART-HOLD-BACK=3.000",
        "#EXT-X-PART-INF:PART-TARGET=1.000",
        "#EXT-X-MEDIA-SEQUENCE:7",
        $"#EXT-X-MAP:URI=\"{Asset(prefix, "init.mp4")}\"",
        $"#EXT-X-PART:DURATION=1.000,URI=\"{Asset(prefix, "segment/7.0.m4s")}\",INDEPENDENT=YES",
        "#EXTINF:4.000,",
        Asset(prefix, "segment/7.m4s"),
        $"#EXT-X-PRELOAD-HINT:TYPE=PART,URI=\"{Asset(prefix, "segment/8.0.m4s")}\"");

    /// <summary>Every URI a player would request from a playlist: the URI lines and the URI="…" attributes, in order.</summary>
    private static List<string> References(string playlist)
    {
        var references = new List<string>();
        foreach (var line in playlist.Split('\n'))
        {
            if (line.StartsWith('#'))
            {
                references.AddRange(UriAttribute().Matches(line).Select(match => match.Groups[1].Value));
            }
            else if (line.Length > 0)
            {
                references.Add(line);
            }
        }

        return references;
    }

    [GeneratedRegex("URI=\"([^\"]+)\"")]
    private static partial Regex UriAttribute();

    private static void WriteWebRootFile(IngressFactory factory, string relativePath, string content)
    {
        var path = Path.Combine(factory.WebRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>The page is open and its first API call has issued the CSRF cookie, as the client's bootstrap does.</summary>
    private static async Task<IngressBrowser> OpenWithCsrfCookieAsync(IngressFactory factory)
    {
        var browser = new IngressBrowser(factory);
        await browser.OpenAsync();
        using var bootstrap = await browser.FetchAsync(HttpMethod.Get, "api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, bootstrap.StatusCode);
        Assert.NotNull(browser.CsrfToken);
        return browser;
    }

    private static async Task<string> NegotiateAsync(IngressBrowser browser)
    {
        using var response = await browser.FetchAsync(HttpMethod.Post, "hubs/state/negotiate?negotiateVersion=1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(
            payload.GetProperty("availableTransports").EnumerateArray(),
            transport => transport.GetProperty("transport").GetString() == "WebSockets");
        return payload.GetProperty("connectionToken").GetString() ?? throw new InvalidOperationException("No connection token.");
    }

    private static async Task<string> CreateMediaSessionAsync(IngressBrowser browser, string cameraId)
    {
        using var response = await browser.FetchAsync(HttpMethod.Post, "api/v1/media/sessions", JsonContent.Create(new { cameraId }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.String, payload.GetProperty("expiresAt").ValueKind);
        return payload.GetProperty("path").GetString() ?? throw new InvalidOperationException("No media session path.");
    }

    private static async Task<string> FetchPlaylistAsync(IngressBrowser browser, Uri playlist)
    {
        using var response = await browser.FetchAsync(HttpMethod.Get, playlist.AbsoluteUri);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/vnd.apple.mpegurl", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>The WebSocket upgrade as the Supervisor forwards it: prefix stripped, peer and forwarded headers, optionally the chain.</summary>
    private static async Task<WebSocket> ConnectStateHubAsync(IngressFactory factory, string connectionToken, string? origin, bool chain)
    {
        var client = factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers[Supervisor.TestPeerHeader] = Supervisor.Peer;
            request.Headers["X-Forwarded-Proto"] = "https";
            request.Headers["X-Forwarded-Host"] = Supervisor.ExternalHost;
            if (origin is not null)
            {
                request.Headers.Origin = origin;
            }

            if (chain)
            {
                request.Headers["X-Ingress-Path"] = Supervisor.PathBase;
                request.Headers["X-Remote-User-Id"] = Supervisor.UserId;
                request.Headers["X-Remote-User-Name"] = "test.user";
                request.Headers["X-Remote-User-Display-Name"] = "Test User";
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await client.ConnectAsync(
            new Uri($"ws://{Supervisor.ExternalHost}/hubs/state?id={Uri.EscapeDataString(connectionToken)}"), timeout.Token);
    }

    private static async Task<string> ReceiveTextAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>();
        while (true)
        {
            var read = await socket.ReceiveAsync(buffer.GetMemory(1024), cancellationToken);
            Assert.Equal(WebSocketMessageType.Text, read.MessageType);
            buffer.Advance(read.Count);
            if (read.EndOfMessage)
            {
                return Encoding.UTF8.GetString(buffer.WrittenSpan);
            }
        }
    }

    /// <summary>
    /// A browser that opened the panel from the Home Assistant sidebar: it talks only to Home Assistant's origin, resolves URLs against
    /// the document base the shell declared, keeps cookies by the browser's path rules, reads the CSRF cookie the way the page script
    /// does (document.cookie at the document URL) and sends Origin and the CSRF header on state-changing requests.
    /// </summary>
    private sealed class IngressBrowser : IDisposable
    {
        private readonly HttpClient _client;

        public IngressBrowser(IngressFactory factory)
        {
            Proxy = new SupervisorProxyHandler(factory.Server.CreateHandler());
            _client = new HttpClient(new CookieJarHandler(Cookies, Proxy));
        }

        public SupervisorProxyHandler Proxy { get; }

        public CookieContainer Cookies { get; } = new();

        public Uri DocumentBase { get; private set; } = Page;

        public string? CsrfToken => Cookies.GetCookies(DocumentBase)[DashboardSecurityMiddleware.CsrfCookieName]?.Value;

        public async Task OpenAsync()
        {
            using var response = await SendAsync(HttpMethod.Get, Page.AbsoluteUri);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            DocumentBase = new Uri(Page, ShellHtml.BaseHref(await response.Content.ReadAsStringAsync()));
        }

        public Uri Resolve(string reference) => new(DocumentBase, reference);

        /// <summary>Sends to the resolved URL, asserting it lies under the prefix and reached the app with the prefix stripped.</summary>
        public async Task<HttpResponseMessage> FetchAsync(HttpMethod method, string reference, HttpContent? content = null)
        {
            var external = Resolve(reference);
            Assert.StartsWith(Page.AbsoluteUri, external.AbsoluteUri, StringComparison.Ordinal);
            var before = Proxy.Forwarded.Count;
            var response = await SendAsync(method, reference, content);
            Assert.Equal(new Uri(App, external.PathAndQuery[Page.AbsolutePath.Length..]), Assert.Single(Proxy.Forwarded.Skip(before)));
            return response;
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string reference, HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(method, Resolve(reference)) { Content = content };
            if (method != HttpMethod.Get && method != HttpMethod.Head)
            {
                request.Headers.Add(HeaderNames.Origin, Supervisor.ExternalOrigin);
                if (CsrfToken is { } token)
                {
                    request.Headers.Add(DashboardSecurityMiddleware.CsrfHeaderName, token);
                }
            }

            return await _client.SendAsync(request);
        }

        public void Dispose() => _client.Dispose();
    }

    /// <summary>Applies a browser's cookie rules (path, Secure) to the external URL, before the proxy rewrites it.</summary>
    private sealed class CookieJarHandler(CookieContainer cookies, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var external = request.RequestUri ?? throw new InvalidOperationException("An absolute request URI is required.");
            var cookieHeader = cookies.GetCookieHeader(external);
            if (cookieHeader.Length > 0)
            {
                request.Headers.Add(HeaderNames.Cookie, cookieHeader);
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues(HeaderNames.SetCookie, out var values))
            {
                foreach (var value in values)
                {
                    cookies.SetCookies(external, value);
                }
            }

            return response;
        }
    }

    /// <summary>Core's stream command: the sample camera's HLS stream lives under a capability token the browser must never see.</summary>
    private sealed class StreamCommands : IHomeAssistantMediaCommands
    {
        public Task<string?> GetStreamAsync(string entityId, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(entityId == "camera.sample_camera_01_fluent" ? Upstream + "master_playlist.m3u8" : null);

        public Task<bool> SetSwitchAsync(string entityId, bool enabled, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    /// <summary>Core's HLS view behind the Supervisor: a master playlist, a media playlist without parts, an init section, two segments.</summary>
    private sealed class FakeHlsUpstream
    {
        private static readonly Dictionary<string, string> Bodies = new(StringComparer.Ordinal)
        {
            ["/core/api/hls/abc123/master_playlist.m3u8"] =
                Lines("#EXTM3U", "#EXT-X-STREAM-INF:BANDWIDTH=2000000,CODECS=\"avc1.640028\"", "playlist.m3u8"),
            ["/core/api/hls/abc123/playlist.m3u8"] = Lines(
                "#EXTM3U",
                "#EXT-X-VERSION:7",
                "#EXT-X-TARGETDURATION:4",
                "#EXT-X-MEDIA-SEQUENCE:7",
                "#EXT-X-MAP:URI=\"init.mp4\"",
                "#EXTINF:4.000,",
                "./segment/7.m4s",
                "#EXTINF:4.000,",
                "./segment/8.m4s"),
            ["/core/api/hls/abc123/init.mp4"] = "init-bytes",
            ["/core/api/hls/abc123/segment/7.m4s"] = "segment-7",
            ["/core/api/hls/abc123/segment/8.m4s"] = "segment-8",
        };

        public ConcurrentQueue<string> Requested { get; } = new();

        public HttpMessageHandler CreateHandler() => new Handler(this);

        private sealed class Handler(FakeHlsUpstream upstream) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri?.AbsolutePath ?? string.Empty;
                upstream.Requested.Enqueue(path);
                return Task.FromResult(Bodies.TryGetValue(path, out var body)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }
    }
}
