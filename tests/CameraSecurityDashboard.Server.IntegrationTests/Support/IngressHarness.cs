using System.Net;
using CameraSecurityDashboard.Server.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CameraSecurityDashboard.Server.IntegrationTests.Support;

/// <summary>What the Home Assistant Supervisor's ingress proxy looks like to the app, as constants and header recipes.</summary>
internal static class Supervisor
{
    public const string Peer = "172.30.32.2";
    public const string PathBase = "/api/hassio_ingress/testtoken";
    public const string TestPeerHeader = "X-Test-Peer";
    public const string ExternalHost = "dashboard.test";
    public const string ExternalOrigin = "https://dashboard.test";
    public const string UserId = "user-1";
    public const string AdminId = "admin-1";

    /// <summary>Headers the Supervisor (and Core before it) put on every request it forwards for a logged-in user.</summary>
    public static void ApplyChain(HttpClient client, string userId = UserId, string pathBase = PathBase)
    {
        Set(client, TestPeerHeader, Peer);
        Set(client, "X-Ingress-Path", pathBase);
        Set(client, "X-Remote-User-Id", userId);
        Set(client, "X-Remote-User-Name", "test.user");
        Set(client, "X-Remote-User-Display-Name", "Test User");
        Set(client, "X-Forwarded-Proto", "https");
        Set(client, "X-Forwarded-Host", ExternalHost);
        client.DefaultRequestHeaders.Host = ExternalHost;
    }

    /// <summary>The browser-supplied part: same-origin Origin plus the double-submit CSRF pair.</summary>
    public static void ApplyBrowser(HttpClient client, string? csrf = "proof")
    {
        Set(client, "Origin", ExternalOrigin);
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Remove("X-CSRF-Token");
        if (csrf is not null)
        {
            client.DefaultRequestHeaders.Add("Cookie", $"dashboard_csrf={csrf}");
            client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        }
    }

    public static void Set(HttpClient client, string name, string value)
    {
        client.DefaultRequestHeaders.Remove(name);
        client.DefaultRequestHeaders.Add(name, value);
    }
}

/// <summary>
/// Test-only: stands in for the TCP peer, which TestServer does not have. <c>X-Test-Peer</c> becomes
/// <c>Connection.RemoteIpAddress</c> and is removed before the app can see it; a request without it has no peer at all.
/// </summary>
internal sealed class SimulatedPeerStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, continuation) =>
        {
            if (context.Request.Headers.TryGetValue(Supervisor.TestPeerHeader, out var peer) &&
                IPAddress.TryParse(peer.ToString(), out var address))
            {
                context.Connection.RemoteIpAddress = address;
            }

            context.Request.Headers.Remove(Supervisor.TestPeerHeader);
            await continuation();
        });
        next(app);
    };
}

/// <summary>Answers the administrator question from a fixed table; unlisted users are unresolvable (null).</summary>
internal sealed class TestRoleResolver(IReadOnlyDictionary<string, bool?>? answers = null) : IIngressRoleResolver
{
    private readonly IReadOnlyDictionary<string, bool?> _answers = answers ?? new Dictionary<string, bool?>
    {
        [Supervisor.UserId] = false,
        [Supervisor.AdminId] = true,
    };

    public List<string> Asked { get; } = [];

    public ValueTask<bool?> IsAdministratorAsync(string homeAssistantUserId, CancellationToken cancellationToken)
    {
        lock (Asked)
        {
            Asked.Add(homeAssistantUserId);
        }

        return ValueTask.FromResult(_answers.GetValueOrDefault(homeAssistantUserId));
    }
}

/// <summary>
/// The dashboard host for ingress tests: Testing environment, simulated Supervisor peer, table-driven roles, and a throwaway
/// web root holding the shell files the Server project does not own (they come from the Client at publish time).
/// </summary>
internal sealed class IngressFactory : WebApplicationFactory<Program>
{
    public const string ShellTemplate =
        "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\" />\n<title>Watchfloor</title>\n<base href=\"/\" />\n" +
        "<link href=\"manifest.webmanifest\" rel=\"manifest\" /></head><body><div id=\"app\">loading</div></body></html>\n";

    public const string ManifestTemplate =
        "{\"name\":\"Watchfloor\",\"short_name\":\"Watchfloor\",\"start_url\":\"./\",\"display\":\"standalone\"}";

    private readonly string _webRoot = Directory.CreateTempSubdirectory("camera-dashboard-webroot-").FullName;

    public IngressFactory(
        string? displayName = null,
        TestRoleResolver? roles = null,
        string? shellTemplate = ShellTemplate,
        Action<IServiceCollection>? configure = null,
        IReadOnlyDictionary<string, string?>? settings = null,
        bool freshInstall = false)
    {
        DisplayName = displayName;
        Roles = roles ?? new TestRoleResolver();
        Configure = configure;
        Settings = settings;
        FreshInstall = freshInstall;
        if (shellTemplate is not null)
        {
            File.WriteAllText(Path.Combine(_webRoot, "index.html"), shellTemplate);
        }

        File.WriteAllText(Path.Combine(_webRoot, "manifest.webmanifest"), ManifestTemplate);
        File.WriteAllText(Path.Combine(_webRoot, "static.js"), "console.log('static');");
    }

    public string? DisplayName { get; }

    public TestRoleResolver Roles { get; }

    public Action<IServiceCollection>? Configure { get; }

    public IReadOnlyDictionary<string, string?>? Settings { get; }

    /// <summary>True boots the server as a genuinely fresh install (demo mode); the default is a configured install.</summary>
    public bool FreshInstall { get; }

    public string WebRoot => _webRoot;

    /// <summary>A client that already carries the Supervisor chain for <paramref name="userId"/> (and, optionally, the browser pair).</summary>
    public HttpClient CreateIngressClient(string userId = Supervisor.UserId, bool browser = true, string? csrf = "proof")
    {
        var client = CreateClient();
        Supervisor.ApplyChain(client, userId);
        if (browser)
        {
            Supervisor.ApplyBrowser(client, csrf);
        }

        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseWebRoot(_webRoot);
        if (DisplayName is not null)
        {
            builder.UseSetting("Dashboard:DisplayName", DisplayName);
        }

        if (!FreshInstall)
        {
            // These suites describe a configured install, so the server must stay in live mode. A legacy camera
            // option is the durable live signal; with AllowRingCommands left false the mapping itself is inert,
            // which keeps every pre-demo behavior byte-identical.
            builder.UseSetting("Dashboard:HomeAssistant:RingStreamEntities:sample_camera_02", "camera.sample_camera_02_stream");
        }

        foreach (var setting in Settings ?? new Dictionary<string, string?>())
        {
            builder.UseSetting(setting.Key, setting.Value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, SimulatedPeerStartupFilter>();
            services.RemoveAll<IIngressRoleResolver>();
            services.AddSingleton<IIngressRoleResolver>(Roles);
            Configure?.Invoke(services);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            try
            {
                Directory.Delete(_webRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}

/// <summary>
/// The browser's view of Home Assistant: URLs under <c>{externalOrigin}{pathBase}/…</c> are forwarded to the app the way the
/// Supervisor does it — prefix stripped, header chain added, peer simulated — everything else is a 404 as Home Assistant would
/// answer. Lets a test resolve relative URLs against a real document base and see what the app receives.
/// </summary>
internal sealed class SupervisorProxyHandler(
    HttpMessageHandler app,
    string userId = Supervisor.UserId,
    string pathBase = Supervisor.PathBase,
    string externalOrigin = Supervisor.ExternalOrigin) : DelegatingHandler(app)
{
    public List<Uri> Forwarded { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var external = request.RequestUri ?? throw new InvalidOperationException("An absolute request URI is required.");
        var prefix = pathBase + "/";
        if (!string.Equals(external.GetLeftPart(UriPartial.Authority), externalOrigin, StringComparison.OrdinalIgnoreCase) ||
            !(external.AbsolutePath + "/").StartsWith(prefix, StringComparison.Ordinal))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var remainder = external.AbsolutePath.Length >= prefix.Length ? external.AbsolutePath[(prefix.Length - 1)..] : "/";
        var internalUri = new Uri("http://app.internal" + remainder + external.Query);
        Forwarded.Add(internalUri);
        request.RequestUri = internalUri;
        request.Headers.Host = new Uri(externalOrigin).Authority;
        Replace(request, Supervisor.TestPeerHeader, Supervisor.Peer);
        Replace(request, "X-Ingress-Path", pathBase);
        Replace(request, "X-Remote-User-Id", userId);
        Replace(request, "X-Remote-User-Name", "test.user");
        Replace(request, "X-Remote-User-Display-Name", "Test User");
        Replace(request, "X-Forwarded-Proto", new Uri(externalOrigin).Scheme);
        Replace(request, "X-Forwarded-Host", new Uri(externalOrigin).Authority);
        return base.SendAsync(request, cancellationToken);
    }

    private static void Replace(HttpRequestMessage request, string name, string value)
    {
        request.Headers.Remove(name);
        request.Headers.Add(name, value);
    }
}
