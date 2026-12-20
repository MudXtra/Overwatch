using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using CameraSecurityDashboard.Server.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>
/// The door: who may talk to the ingress port at all (only the Supervisor), who counts as a user (the Supervisor's header chain,
/// exactly once, never a default user), where the administrator role comes from (the server-side resolver, never the request),
/// and the same-origin / CSRF rules for state changes. Every negative case here is a request that must not reach <c>/api</c> or
/// <c>/hubs</c>.
/// </summary>
public sealed class IngressDoorTests
{
    private const string Intents = "/api/v1/alarm/intents";
    private const string Revoke = "/api/v1/push/subscriptions/00000000-0000-4000-8000-000000000001";
    private static readonly string[] OwnedPaths =
        ["/", "/index.html", "/history", "/static.js", "/manifest.webmanifest", "/api/v1/bootstrap", "/api/v1/does-not-exist"];

    private static HttpRequestMessage Request(
        HttpMethod method,
        string path,
        string? peer = Supervisor.Peer,
        string? userId = Supervisor.UserId,
        string? pathBase = Supervisor.PathBase,
        string? origin = null,
        string? csrfCookie = null,
        string? csrfHeader = null,
        string forwardedHost = Supervisor.ExternalHost)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Host = forwardedHost;
        Add(request, Supervisor.TestPeerHeader, peer);
        Add(request, "X-Ingress-Path", pathBase);
        Add(request, "X-Remote-User-Id", userId);
        Add(request, "X-Forwarded-Proto", "https");
        Add(request, "X-Forwarded-Host", forwardedHost);
        Add(request, "Origin", origin);
        Add(request, "X-CSRF-Token", csrfHeader);
        if (csrfCookie is not null)
        {
            Add(request, "Cookie", $"dashboard_csrf={csrfCookie}");
        }

        return request;
    }

    private static void Add(HttpRequestMessage request, string name, string? value)
    {
        if (value is not null)
        {
            Assert.True(request.Headers.TryAddWithoutValidation(name, value), $"header {name} was not accepted by the test client");
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    // ---- the peer gate -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task OnlyTheSupervisorIsServedAndEveryOtherPeerIsRefusedWithAnEmptyBody()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();
        string?[] peers = [null, "127.0.0.1", "10.0.0.5", "172.30.32.1", "172.30.32.3", "172.30.33.2", "192.168.1.50", "::1", "::ffff:10.0.0.5"];

        foreach (var peer in peers)
        {
            foreach (var path in OwnedPaths.Concat(["/hubs/state/negotiate"]))
            {
                // The complete, valid header chain is sent on purpose: a header chain proves nothing from the wrong peer.
                using var response = await client.SendAsync(Request(
                    HttpMethod.Get, path, peer, origin: Supervisor.ExternalOrigin));
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"peer {peer ?? "(none)"} {path} -> {(int)response.StatusCode}");
                Assert.Empty(await response.Content.ReadAsStringAsync());
            }

            using var post = await client.SendAsync(Request(
                HttpMethod.Post, Intents, peer, origin: Supervisor.ExternalOrigin, csrfCookie: "proof", csrfHeader: "proof"));
            Assert.True(post.StatusCode == HttpStatusCode.Forbidden, $"peer {peer ?? "(none)"} POST -> {(int)post.StatusCode}");
        }

        Assert.Empty(factory.Roles.Asked);
    }

    [Theory]
    [InlineData("172.30.32.2")]
    [InlineData("::ffff:172.30.32.2")]
    public async Task TheSupervisorAddressIsAcceptedInBothRepresentations(string peer)
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Request(HttpMethod.Get, "/", peer, userId: null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task OnlyTheContainersOwnHealthProbeIsExemptFromThePeerGate()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        foreach (var peer in new string?[] { null, "127.0.0.1", "10.0.0.5" })
        {
            using var probe = await client.SendAsync(Request(HttpMethod.Get, "/healthz", peer, userId: null, pathBase: null));
            Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
            var body = await probe.Content.ReadAsStringAsync();
            Assert.Contains("healthy", body, StringComparison.Ordinal);
            Assert.DoesNotContain("/", body, StringComparison.Ordinal);

            using var post = await client.SendAsync(Request(HttpMethod.Post, "/healthz", peer, userId: null, pathBase: null));
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
            using var sibling = await client.SendAsync(Request(HttpMethod.Get, "/healthz/extra", peer, userId: null, pathBase: null));
            Assert.Equal(HttpStatusCode.Forbidden, sibling.StatusCode);
        }
    }

    [Fact]
    public async Task ForwardedHeadersCannotRelabelThePeerOrBorrowTheSupervisorsAuthority()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();
        using var request = Request(HttpMethod.Get, "/api/v1/bootstrap", peer: "10.0.0.5");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", Supervisor.Peer);
        request.Headers.TryAddWithoutValidation("Forwarded", $"for={Supervisor.Peer}");
        request.Headers.TryAddWithoutValidation("X-Real-IP", Supervisor.Peer);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ARefusedPeerIsLoggedOncePerDistinctAddress()
    {
        var logs = new CapturingLoggerProvider();
        await using var factory = new IngressFactory(configure: services => services.AddLogging(builder => builder.AddProvider(logs)));
        using var client = factory.CreateClient();

        foreach (var peer in new[] { "10.0.0.5", "10.0.0.5", "10.0.0.6" })
        {
            using var response = await client.SendAsync(Request(HttpMethod.Get, "/", peer));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        var refusals = logs.Messages.Where(message => message.Contains("Refused a request from", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, refusals.Length);
        Assert.Contains(refusals, message => message.Contains("10.0.0.5", StringComparison.Ordinal));
        Assert.Contains(refusals, message => message.Contains("10.0.0.6", StringComparison.Ordinal));
        Assert.All(refusals, message => Assert.Contains("172.30.32.2", message, StringComparison.Ordinal));
    }

    // ---- the identity chain ------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheShellIsServedToTheSupervisorWithoutAUserButApiAndHubsNeverAre()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        using var shell = await client.SendAsync(Request(HttpMethod.Get, "/", userId: null, pathBase: null));
        Assert.Equal(HttpStatusCode.OK, shell.StatusCode);

        // Unknown API routes answer 401 too, so an unauthenticated peer cannot map the surface by 404 vs 401.
        foreach (var path in new[] { "/api/v1/bootstrap", "/api/v1/does-not-exist", "/api/", "/hubs/state", "/hubs/nothing" })
        {
            using var response = await client.SendAsync(Request(HttpMethod.Get, path, userId: null, pathBase: null));
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{path} -> {(int)response.StatusCode}");
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task EveryLinkOfTheChainIsRequiredForApiAndHubs(bool withPathBase, bool withUserId)
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/api/v1/bootstrap"), (HttpMethod.Get, "/api/v1/cameras"),
                     (HttpMethod.Post, "/hubs/state/negotiate"), (HttpMethod.Get, "/hubs/state"),
                 })
        {
            using var response = await client.SendAsync(Request(
                method, path,
                userId: withUserId ? Supervisor.UserId : null,
                pathBase: withPathBase ? Supervisor.PathBase : null,
                origin: Supervisor.ExternalOrigin, csrfCookie: "proof", csrfHeader: "proof"));
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} {path} -> {(int)response.StatusCode}");
        }

        Assert.Empty(factory.Roles.Asked);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two words")]
    [InlineData("../admin-1")]
    [InlineData("admin-1;user-1")]
    [InlineData("admin-1,user-1")]
    [InlineData("<script>")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123x")]
    public async Task MalformedUserIdsNeverAuthenticate(string userId)
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/bootstrap", userId: userId));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(factory.Roles.Asked);
    }

    [Fact]
    public async Task RepeatedIdentityOrPathHeadersAreRefusedInsteadOfPickingOne()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        // A smuggled second X-Remote-User-Id next to the Supervisor's own must never select the identity.
        using var twoUsers = Request(HttpMethod.Get, "/api/v1/bootstrap", userId: Supervisor.UserId);
        twoUsers.Headers.TryAddWithoutValidation("X-Remote-User-Id", Supervisor.AdminId);
        using var twoUsersResponse = await client.SendAsync(twoUsers);
        Assert.Equal(HttpStatusCode.Unauthorized, twoUsersResponse.StatusCode);

        using var twoPaths = Request(HttpMethod.Get, "/api/v1/bootstrap");
        twoPaths.Headers.TryAddWithoutValidation("X-Ingress-Path", "/api/hassio_ingress/other");
        using var twoPathsResponse = await client.SendAsync(twoPaths);
        Assert.Equal(HttpStatusCode.Unauthorized, twoPathsResponse.StatusCode);

        Assert.Empty(factory.Roles.Asked);
    }

    [Fact]
    public async Task AnInvalidIngressPathIsIgnoredAndThereforeNotAChain()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        foreach (var bad in new[] { "no-leading-slash", "/has space", "/quote\"", "/angle<", "/" })
        {
            using var response = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/bootstrap", pathBase: bad));
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"'{bad}' -> {(int)response.StatusCode}");
        }
    }

    // ---- roles -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheAdministratorRoleComesOnlyFromTheServerSideResolver()
    {
        await using var factory = new IngressFactory();
        using var user = factory.CreateIngressClient(Supervisor.UserId);
        using var admin = factory.CreateIngressClient(Supervisor.AdminId);
        using var unresolvable = factory.CreateIngressClient("unknown-9");

        foreach (var (client, role, configurationStatus) in new[]
                 {
                     (user, "user", HttpStatusCode.Forbidden),
                     (admin, "administrator", HttpStatusCode.OK),
                     (unresolvable, "user", HttpStatusCode.Forbidden), // resolver could not answer: authenticated, never elevated
                 })
        {
            using var bootstrap = await client.GetAsync("/api/v1/bootstrap");
            Assert.Equal(HttpStatusCode.OK, bootstrap.StatusCode);
            var identity = (await ReadAsync(bootstrap)).GetProperty("identity");
            Assert.Equal(role, identity.GetProperty("role").GetString());
            Assert.Equal(role == "administrator", identity.GetProperty("capabilities").GetProperty("manageGlobalConfiguration").GetBoolean());

            using var configuration = await client.GetAsync("/api/v1/configuration");
            Assert.Equal(configurationStatus, configuration.StatusCode);
        }

        Assert.Equal(["user-1", "user-1", "admin-1", "admin-1", "unknown-9", "unknown-9"], factory.Roles.Asked);
    }

    [Fact]
    public async Task NothingTheClientSendsCanGrantTheAdministratorRoleOrChooseTheUser()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateIngressClient(Supervisor.UserId);
        foreach (var (name, value) in new[]
                 {
                     ("X-Remote-Role", "Administrator"), ("X-Remote-User-Role", "admin"), ("X-Remote-User-Groups", "system-admin"),
                     ("X-Remote-User-Is-Admin", "true"), ("X-User-Id", Supervisor.AdminId), ("X-Forwarded-User", Supervisor.AdminId),
                     ("X-Hass-User-Id", Supervisor.AdminId), ("Authorization", "Bearer admin"),
                 })
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
        }

        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", "dashboard_csrf=proof; role=Administrator; dashboard_session=valid-admin");

        using var bootstrap = await client.GetAsync("/api/v1/bootstrap");
        var identity = (await ReadAsync(bootstrap)).GetProperty("identity");

        Assert.Equal("user-1", identity.GetProperty("userId").GetString());
        Assert.Equal("user", identity.GetProperty("role").GetString());
        foreach (var path in new[] { "/api/v1/configuration", "/api/v1/audit", "/api/v1/diagnostics", "/api/v1/admin/diagnostics", "/api/v1/admin/push/subscriptions" })
        {
            using var response = await client.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{path} -> {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task AuditEnvelopesCarryTheIngressUserNotACloudflareIdentity()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateIngressClient(Supervisor.AdminId);

        using var response = await client.PostAsync(Intents, null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode); // default configuration has no verified sirens

        var entry = factory.Services.GetRequiredService<InMemoryAuditWriter>().Entries.First(e => e.Action == "alarm-intent");
        Assert.Equal(Supervisor.AdminId, entry.ActorId);
        Assert.True(entry.IsAdministrator);
        Assert.Equal("ingress", entry.Ingress);
        Assert.Null(entry.CloudflareIdentity);
    }

    // ---- same origin -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, false)]
    [InlineData("https://evil.test", false)]
    [InlineData("https://dashboard.test.evil.test", false)]
    [InlineData("https://evil.test:443", false)]
    [InlineData("https://dashboard.test:8443", false)]
    [InlineData("null", false)]
    [InlineData("https://dashboard.test/path", false)]
    [InlineData("https://user@dashboard.test", false)]
    [InlineData("dashboard.test", false)]
    [InlineData("https://dashboard.test", true)]
    [InlineData("HTTPS://DASHBOARD.TEST", true)]
    [InlineData("http://dashboard.test", true)]
    public async Task StateChangesNeedAnOriginWhoseAuthorityIsTheRequestHost(string? origin, bool accepted)
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Request(
            HttpMethod.Post, Intents, userId: Supervisor.AdminId, origin: origin, csrfCookie: "proof", csrfHeader: "proof"));

        // 409 = the request reached the alarm endpoint as an administrator (no verified sirens); 400 = refused by the door.
        Assert.Equal(accepted ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("ha.example.test:8123", "http://ha.example.test:8123", true)]
    [InlineData("ha.example.test:8123", "http://ha.example.test", false)]
    [InlineData("ha.example.test:8123", "http://ha.example.test:8124", false)]
    [InlineData("ha.example.test:443", "https://ha.example.test", true)]
    [InlineData("ha.example.test", "https://ha.example.test:443", false)]
    [InlineData("[::1]:8123", "http://[::1]:8123", true)]
    public async Task TheComparedHostIsTheForwardedHostTheBrowserUsed(string forwardedHost, string origin, bool accepted)
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Request(
            HttpMethod.Post, Intents, userId: Supervisor.AdminId, origin: origin, csrfCookie: "proof", csrfHeader: "proof", forwardedHost: forwardedHost));

        Assert.Equal(accepted ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task WebSocketUpgradesWithoutOrAgainstTheWrongOriginNeverReachTheHub()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        foreach (var origin in new string?[] { null, "https://evil.test", "https://dashboard.test:8443" })
        {
            using var request = Request(HttpMethod.Get, "/hubs/state?id=abc", origin: origin);
            request.Headers.TryAddWithoutValidation("Connection", "Upgrade");
            request.Headers.TryAddWithoutValidation("Upgrade", "websocket");
            request.Headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
            request.Headers.TryAddWithoutValidation("Sec-WebSocket-Key", Convert.ToBase64String(new byte[16])); // a valid 16-byte nonce; no literal, so no secret scanner reads it as a key

            using var response = await client.SendAsync(request);

            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"origin {origin ?? "(none)"} -> {(int)response.StatusCode}");
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task CorsHeadersAreEchoedOnlyForTheSameOriginAndNeverForAForeignOne()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        using var same = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/cameras", origin: Supervisor.ExternalOrigin));
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        Assert.Equal(Supervisor.ExternalOrigin, same.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("true", same.Headers.GetValues("Access-Control-Allow-Credentials").Single());
        Assert.Contains("Origin", same.Headers.GetValues("Vary"));

        using var foreign = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/cameras", origin: "https://evil.test"));
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        Assert.False(foreign.Headers.Contains("Access-Control-Allow-Origin"));

        using var none = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/cameras"));
        Assert.Equal(HttpStatusCode.OK, none.StatusCode);
        Assert.False(none.Headers.Contains("Access-Control-Allow-Origin"));
    }

    // ---- CSRF --------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("proof", null, false)]
    [InlineData(null, "proof", false)]
    [InlineData("proof", "other", false)]
    [InlineData("", "", false)]
    [InlineData("proof", "proof", true)]
    public async Task StateChangesNeedTheMatchingDoubleSubmitPair(string? cookie, string? header, bool accepted)
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Request(
            HttpMethod.Post, Intents, userId: Supervisor.AdminId, origin: Supervisor.ExternalOrigin, csrfCookie: cookie, csrfHeader: header));

        Assert.Equal(accepted ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SafeRequestsNeedNoCsrfPairAndAFirstOneIsGivenACookieScopedToTheIngressPath()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        using var first = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/cameras"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var cookie = Assert.Single(first.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("dashboard_csrf=", cookie, StringComparison.Ordinal);
        Assert.Contains($"path={Supervisor.PathBase}/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("httponly", cookie, StringComparison.OrdinalIgnoreCase);

        using var repeat = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/cameras", csrfCookie: "already-issued"));
        Assert.False(repeat.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task ADuplicateCsrfCookiePlantedByAnotherPageDoesNotBreakStateChanges()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        // DELETE of an unknown push subscription: 404 means the request got past the door to the endpoint, 400 means the door refused
        // it (and, unlike the alarm intent, the endpoint has no rate limit that would end the loop after two requests).
        // A browser sends the longer-path cookie first; a same-host page can plant another one with Path=/. The page reads the
        // first, so the header must be accepted when it equals ANY dashboard_csrf cookie, in either order and in either form.
        foreach (var (cookie, header, accepted) in new[]
                 {
                     ("dashboard_csrf=real; dashboard_csrf=planted", "real", true),
                     ("dashboard_csrf=real; dashboard_csrf=planted", "planted", true),
                     ("dashboard_csrf=planted; dashboard_csrf=real", "real", true),
                     ("dashboard_csrf=real; dashboard_csrf=planted", "other", false),
                     ("dashboard_csrf=; dashboard_csrf=real", "real", true),
                     ("dashboard_csrf=; dashboard_csrf=real", "", false),
                     ("other=real; dashboard_csrf=real; unrelated=x", "real", true),
                     ("other=real", "real", false),
                 })
        {
            using var request = Request(HttpMethod.Delete, Revoke, origin: Supervisor.ExternalOrigin, csrfHeader: header.Length == 0 ? null : header);
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await client.SendAsync(request);
            Assert.True(
                response.StatusCode == (accepted ? HttpStatusCode.NotFound : HttpStatusCode.BadRequest),
                $"cookie '{cookie}' header '{header}' -> {(int)response.StatusCode}");
        }

        // The same pair spread over two Cookie header lines.
        using var split = Request(HttpMethod.Delete, Revoke, origin: Supervisor.ExternalOrigin, csrfHeader: "planted");
        split.Headers.TryAddWithoutValidation("Cookie", "dashboard_csrf=real");
        split.Headers.TryAddWithoutValidation("Cookie", "dashboard_csrf=planted");
        using var splitResponse = await client.SendAsync(split);
        Assert.Equal(HttpStatusCode.NotFound, splitResponse.StatusCode);

        // A safe request that already carries a cookie of that name (planted or not) is not given another one.
        using var safe = Request(HttpMethod.Get, "/api/v1/cameras");
        safe.Headers.TryAddWithoutValidation("Cookie", "dashboard_csrf=planted");
        using var safeResponse = await client.SendAsync(safe);
        Assert.Equal(HttpStatusCode.OK, safeResponse.StatusCode);
        Assert.False(safeResponse.Headers.Contains("Set-Cookie"));
    }

    [Theory]
    [InlineData("websocket")]
    [InlineData("foo, websocket")]
    [InlineData("websocket, foo")]
    [InlineData("WebSocket")]
    [InlineData("h2c")]
    public async Task AnyUpgradeNeedsASameOriginOriginLikeAPlainWebSocketUpgrade(string upgrade)
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();

        foreach (var origin in new string?[] { null, "https://evil.test" })
        {
            using var request = Request(HttpMethod.Get, "/hubs/state?id=abc", origin: origin);
            request.Headers.TryAddWithoutValidation("Connection", "Upgrade");
            request.Headers.TryAddWithoutValidation("Upgrade", upgrade);
            using var response = await client.SendAsync(request);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"Upgrade '{upgrade}' origin {origin ?? "(none)"} -> {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task APathVariantCannotBuyAFreshRateLimitAllowance()
    {
        await using var factory = new IngressFactory(roles: new TestRoleResolver(new Dictionary<string, bool?>
        {
            [Supervisor.AdminId] = true,
            ["admin-2"] = true,
        }));
        using var client = factory.CreateIngressClient(Supervisor.AdminId);

        // "commands" allows two requests a minute per user and path; routing ignores case and a trailing slash, so the key must too.
        // Administrators, because only they get past the alarm gate: an ordinary user would be told 403 whether or not the key held.
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(Intents, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(Intents, null)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsync(Intents, null)).StatusCode);

        foreach (var variant in new[] { "/API/v1/alarm/intents", "/api/V1/ALARM/intents", "/Api/v1/alarm/Intents", Intents + "/" })
        {
            using var response = await client.PostAsync(variant, null);
            Assert.NotEqual(HttpStatusCode.Conflict, response.StatusCode); // 429, or 404 when the variant does not route at all
        }

        // Another administrator has their own allowance.
        using var other = factory.CreateIngressClient("admin-2");
        Assert.Equal(HttpStatusCode.Conflict, (await other.PostAsync(Intents, null)).StatusCode);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return _messages.ToArray();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Capture(this);

        public void Dispose()
        {
        }

        private sealed class Capture(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._messages)
                {
                    owner._messages.Add(formatter(state, exception));
                }
            }
        }
    }
}
