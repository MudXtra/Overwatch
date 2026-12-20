using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using CameraSecurityDashboard.Server.Media;
using CameraSecurityDashboard.Server.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CameraSecurityDashboard.Server.IntegrationTests;

public sealed class ProductionIntegrationCorrectionTests
{
    [Fact]
    public async Task ProductionRegistrationsUseServerOwnedRoleResolverAndMediaImplementations()
    {
        await using var factory = new ProductionFactory();
        _ = factory.CreateClient();

        Assert.IsType<CachedIngressRoleResolver>(
            factory.Services.GetRequiredService<IIngressRoleResolver>());
        Assert.IsType<SupervisorHomeAssistantUserDirectory>(
            factory.Services.GetRequiredService<IHomeAssistantUserDirectory>());
        Assert.IsType<HomeAssistantMediaTransport>(
            factory.Services.GetRequiredService<IAllowlistedMediaTransport>());
    }

    [Fact]
    public async Task WithoutASupervisorConnectionProductionNeverElevatesAnyone()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SUPERVISOR_TOKEN")))
        {
            return;
        }

        await using var factory = new ProductionFactory(supervisorToken: string.Empty);
        using var client = factory.CreateClient();
        Supervisor.ApplyChain(client, Supervisor.AdminId);
        Supervisor.ApplyBrowser(client);

        Assert.IsType<RejectingIngressRoleResolver>(factory.Services.GetRequiredService<IIngressRoleResolver>());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/diagnostics")).StatusCode);
        var identity = (await client.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap")).GetProperty("identity");
        Assert.Equal("user", identity.GetProperty("role").GetString());
    }

    [Fact]
    public async Task ProductionRoleResolverElevatesExactlyTheAdministratorsHomeAssistantReports()
    {
        var directory = new FixedUserDirectory(
            new HomeAssistantUser("owner-1", IsOwner: true, IsActive: true, GroupIds: []),
            new HomeAssistantUser("admin-2", IsOwner: false, IsActive: true, GroupIds: ["system-admin"]),
            new HomeAssistantUser("deactivated-3", IsOwner: false, IsActive: false, GroupIds: ["system-admin"]),
            new HomeAssistantUser("user-4", IsOwner: false, IsActive: true, GroupIds: ["system-users"]));
        await using var factory = new ProductionFactory(directory: directory);

        foreach (var (userId, expected) in new[]
                 {
                     ("owner-1", HttpStatusCode.OK),
                     ("admin-2", HttpStatusCode.OK),
                     ("deactivated-3", HttpStatusCode.Forbidden),
                     ("user-4", HttpStatusCode.Forbidden),
                     ("unlisted-5", HttpStatusCode.Forbidden),
                 })
        {
            using var client = factory.CreateClient();
            Supervisor.ApplyChain(client, userId);
            Supervisor.ApplyBrowser(client);

            using var response = await client.GetAsync("/api/v1/admin/diagnostics");

            Assert.Equal(expected, response.StatusCode);
        }
    }

    [Fact]
    public async Task AllowlistedMediaTransportFetchesOnlyTheMappedSupervisorCameraEndpoint()
    {
        var handler = new RecordingHomeAssistantHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://supervisor/core/api/") };
        client.DefaultRequestHeaders.Authorization = new("Bearer", "fixture-supervisor-token");
        var transport = new HomeAssistantMediaTransport(client, TimeProvider.System);

        var payload = await transport.FetchSnapshotAsync("sample-camera-01", CancellationToken.None);
        var unknown = await transport.FetchSnapshotAsync("not-allowlisted", CancellationToken.None);

        Assert.NotNull(payload);
        Assert.Equal([0xff, 0xd8, 0xff, 0xd9], payload.Content);
        Assert.Equal("image/jpeg", payload.ContentType);
        Assert.Null(unknown);
        Assert.Equal(["/core/api/camera_proxy/camera.sample_camera_01_snapshots"], handler.Paths);
        Assert.Equal("fixture-supervisor-token", handler.Authorization);

        handler.ContentType = "text/html";
        var activeContent = await transport.FetchSnapshotAsync("sample-camera-01", CancellationToken.None);
        Assert.Null(activeContent);
    }

    [Fact]
    public async Task RetiredAuthRoutesNeverRedirectToHomeAssistantOrIssueACookie()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        Supervisor.ApplyChain(client);
        Supervisor.ApplyBrowser(client);

        foreach (var route in new[] { "/auth/login", "/auth/callback?code=fixture-code&state=fixture-state", "/auth/logout" })
        {
            using var response = await client.GetAsync(route);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Null(response.Headers.Location);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }

        using var logout = await client.PostAsync("/auth/logout", null);
        Assert.False(logout.IsSuccessStatusCode);
        Assert.Null(logout.Headers.Location);
        Assert.False(logout.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task ProductionIssuesOnlyAHardenedCsrfCookieScopedToTheIngressPrefix()
    {
        await using var factory = new IngressFactory();
        using var client = factory.CreateClient();
        Supervisor.ApplyChain(client);

        using var first = await client.GetAsync("/api/v1/bootstrap");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var cookie = Assert.Single(first.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("dashboard_csrf=", cookie, StringComparison.Ordinal);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=" + Supervisor.PathBase + "/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Supervisor.UserId, cookie, StringComparison.Ordinal);

        var token = cookie.Split(';')[0]["dashboard_csrf=".Length..];
        Supervisor.ApplyBrowser(client, token);
        using var second = await client.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.False(second.Headers.Contains("Set-Cookie"));

        using var write = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" });
        Assert.Equal(HttpStatusCode.OK, write.StatusCode);
    }

    [Fact]
    public async Task ProductionMediaSessionServesOnlyTheMappedSupervisorSnapshotWithHardenedHeaders()
    {
        var handler = new RecordingHomeAssistantHandler();
        await using var factory = new ProductionFactory(handler: handler, directory: new FixedUserDirectory());
        using var client = factory.CreateClient();
        Supervisor.ApplyChain(client);
        Supervisor.ApplyBrowser(client);

        using var created = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var document = JsonDocument.Parse(await created.Content.ReadAsStreamAsync());
        var external = document.RootElement.GetProperty("path").GetString()!;
        Assert.StartsWith(Supervisor.PathBase + "/api/v1/media/sessions/", external, StringComparison.Ordinal);

        using var media = await client.GetAsync(external[Supervisor.PathBase.Length..]);

        Assert.Equal(HttpStatusCode.OK, media.StatusCode);
        Assert.Equal("image/jpeg", media.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", media.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("default-src 'none'; sandbox", media.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(["/core/api/camera_proxy/camera.sample_camera_01_snapshots"], handler.Paths);
    }

    private sealed class ProductionFactory(
        HttpMessageHandler? handler = null,
        IHomeAssistantUserDirectory? directory = null,
        string supervisorToken = "fixture-supervisor-token") : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            // A configured install: the inert legacy camera option keeps the production composition in live mode.
            builder.UseSetting("Dashboard:HomeAssistant:RingStreamEntities:sample_camera_02", "camera.sample_camera_02_stream");
            builder.UseSetting("Dashboard:HomeAssistant:ApiBaseUri", "http://supervisor/core/api/");
            builder.UseSetting("SUPERVISOR_TOKEN", supervisorToken);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter, SimulatedPeerStartupFilter>();
                if (directory is not null)
                {
                    services.RemoveAll<IHomeAssistantUserDirectory>();
                    services.AddSingleton(directory);
                }

                if (handler is not null)
                {
                    // No test may open a Supervisor WebSocket: the stream lookup is answered locally, the HTTP client is replaced.
                    services.RemoveAll<IHttpClientFactory>();
                    services.AddSingleton<IHttpClientFactory>(new FixedHttpClientFactory(handler));
                    services.RemoveAll<IHomeAssistantMediaCommands>();
                    services.AddSingleton<IHomeAssistantMediaCommands, NoStreamMediaCommands>();
                }
            });
        }
    }

    private sealed class NoStreamMediaCommands : IHomeAssistantMediaCommands
    {
        public Task<string?> GetStreamAsync(string entityId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<bool?> GetSwitchAsync(string entityId, CancellationToken cancellationToken) => Task.FromResult<bool?>(null);

        public Task<bool> SetSwitchAsync(string entityId, bool enabled, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class FixedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://supervisor/core/api/"),
        };
    }

    private sealed class FixedUserDirectory(params HomeAssistantUser[] users) : IHomeAssistantUserDirectory
    {
        public Task<IReadOnlyList<HomeAssistantUser>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<HomeAssistantUser>>(users);
    }

    private sealed class RecordingHomeAssistantHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public string ContentType { get; set; } = "image/jpeg";
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri?.AbsolutePath ?? string.Empty);
            Authorization = request.Headers.Authorization?.Parameter;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0xff, 0xd8, 0xff, 0xd9])
                {
                    Headers = { ContentType = new MediaTypeHeaderValue(ContentType) },
                },
            });
        }
    }
}
