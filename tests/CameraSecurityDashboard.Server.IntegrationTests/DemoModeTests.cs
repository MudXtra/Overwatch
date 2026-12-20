using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Infrastructure.Persistence;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;

namespace CameraSecurityDashboard.Server.IntegrationTests;

/// <summary>
/// Mode selection and demo isolation. Fresh means no saved camera configuration and no legacy camera options;
/// a Supervisor token or a reachable Home Assistant is never part of the decision. Demo must be unable to reach
/// Home Assistant through any path, alarm workers included, and leaving demo must land in a durable, truthful
/// setup state rather than merely hiding the banner.
/// </summary>
public sealed class DemoModeTests : IDisposable
{
    private static readonly string[] CompiledCameraIds =
        ["sample-camera-01", "sample-camera-02", "sample-camera-03", "sample-camera-04", "sample-camera-05", "sample-camera-06", "sample-camera-07", "sample-camera-08"];

    private readonly string _dataDirectory = Directory.CreateTempSubdirectory("camera-dashboard-demo-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private IngressFactory CreateFactory(IReadOnlyDictionary<string, string?>? extraSettings = null)
    {
        var settings = new Dictionary<string, string?> { ["Dashboard:DataDirectory"] = _dataDirectory };
        foreach (var setting in extraSettings ?? new Dictionary<string, string?>())
        {
            settings[setting.Key] = setting.Value;
        }

        return new IngressFactory(settings: settings, freshInstall: true);
    }

    private string DatabasePath => Path.Combine(_dataDirectory, "dashboard.db");

    private async Task SeedSavedConfigurationAsync(DashboardConfiguration configuration)
    {
        await using (var database = DashboardDbContext.Create(DatabasePath))
        {
            await database.Database.MigrateAsync();
        }

        var store = new SqliteRevisionedConfigurationStore(DatabasePath);
        await store.InitializeAsync(new DashboardConfiguration(CompiledCameraIds, []));
        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryUpdateAsync(0, configuration));
    }

    private static async Task<JsonElement> BootstrapAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonElement.Parse(await response.Content.ReadAsStringAsync());
    }

    private static string[] CameraIds(JsonElement bootstrap) =>
        [.. bootstrap.GetProperty("cameras").EnumerateArray().Select(camera => camera.GetProperty("id").GetString()!)];

    [Fact]
    public async Task FreshInstallStartsInDemoWithSampleCamerasAndWithoutSeedingTheDurableConfiguration()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateIngressClient();

        var bootstrap = await BootstrapAsync(client);

        Assert.Equal("demo", bootstrap.GetProperty("mode").GetString());
        Assert.Equal(["demo-entrance", "demo-camera-02", "demo-garden", "demo-camera-04"], CameraIds(bootstrap));
        Assert.Equal("Demo Entrance", bootstrap.GetProperty("cameras")[0].GetProperty("name").GetString());
        Assert.True(bootstrap.GetProperty("capabilities").GetProperty("globalAlarm").GetBoolean());

        // The durable store was never seeded: freshness is still provable after this boot.
        Assert.Null(await new SqliteRevisionedConfigurationStore(DatabasePath).TryReadRevisionAsync());
    }

    [Fact]
    public async Task ConfiguredSampleInstallStaysLiveWithItsConfigurationUnchanged()
    {
        await SeedSavedConfigurationAsync(new DashboardConfiguration(CompiledCameraIds, ["sample-camera-04", "sample-camera-08"]));
        var sirenConfigurationBefore = await new SqliteRevisionedConfigurationStore(DatabasePath).ReadAsync();
        Assert.Equal(1, sirenConfigurationBefore.Revision);

        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["Dashboard:HomeAssistant:RingStreamEntities:sample_camera_04"] = "camera.sample_camera_04_stream",
            ["Dashboard:HomeAssistant:RingStreamEntities:sample_camera_08"] = "camera.sample_camera_08_stream",
        });
        using var client = factory.CreateIngressClient();

        var bootstrap = await BootstrapAsync(client);

        Assert.Equal("live", bootstrap.GetProperty("mode").GetString());
        Assert.Equal(CompiledCameraIds, CameraIds(bootstrap));
        Assert.True(bootstrap.GetProperty("capabilities").GetProperty("globalAlarm").GetBoolean());

        var after = await new SqliteRevisionedConfigurationStore(DatabasePath).ReadAsync();
        Assert.Equal(sirenConfigurationBefore.Revision, after.Revision);
        Assert.Equal(sirenConfigurationBefore.Configuration.EnabledCameras, after.Configuration.EnabledCameras);
        Assert.Equal(sirenConfigurationBefore.Configuration.EnabledSirens, after.Configuration.EnabledSirens);
    }

    [Fact]
    public async Task PreexistingSeededRevisionZeroInstallStaysLiveWithItsRowUnchanged()
    {
        // Every pre-demo build seeded the revision 0 row on every boot, so an existing row at revision 0 proves this
        // install previously ran live (for example viewing the default Reolink cameras without ever saving).
        await using (var database = DashboardDbContext.Create(DatabasePath))
        {
            await database.Database.MigrateAsync();
        }

        var store = new SqliteRevisionedConfigurationStore(DatabasePath);
        await store.InitializeAsync(new DashboardConfiguration(CompiledCameraIds, []));
        Assert.Equal(0, await store.TryReadRevisionAsync());

        using var factory = CreateFactory();
        using var client = factory.CreateIngressClient();

        var bootstrap = await BootstrapAsync(client);

        Assert.Equal("live", bootstrap.GetProperty("mode").GetString());
        Assert.Equal(CompiledCameraIds, CameraIds(bootstrap));
        Assert.False(bootstrap.GetProperty("capabilities").GetProperty("globalAlarm").GetBoolean());

        var after = await store.ReadAsync();
        Assert.Equal(0, after.Revision);
        Assert.Equal(CompiledCameraIds, after.Configuration.EnabledCameras);
        Assert.Empty(after.Configuration.EnabledSirens);
    }

    [Fact]
    public async Task LegacyCameraOptionsAloneKeepAnUnsavedInstallLive()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["Dashboard:HomeAssistant:RingStreamEntities:sample_camera_04"] = "camera.sample_camera_04_stream",
        });
        using var client = factory.CreateIngressClient();

        var bootstrap = await BootstrapAsync(client);

        Assert.Equal("live", bootstrap.GetProperty("mode").GetString());
        Assert.Equal(CompiledCameraIds, CameraIds(bootstrap));
        // Live still seeds the default configuration row exactly as before.
        Assert.Equal(0, await new SqliteRevisionedConfigurationStore(DatabasePath).TryReadRevisionAsync());
    }

    [Fact]
    public async Task ExplicitlyEmptySavedConfigurationIsNotFreshAndStaysLive()
    {
        await SeedSavedConfigurationAsync(new DashboardConfiguration([], []));

        using var factory = CreateFactory();
        using var client = factory.CreateIngressClient();

        var bootstrap = await BootstrapAsync(client);

        Assert.Equal("live", bootstrap.GetProperty("mode").GetString());
        Assert.Equal(CompiledCameraIds, CameraIds(bootstrap));
        Assert.False(bootstrap.GetProperty("capabilities").GetProperty("globalAlarm").GetBoolean());
    }

    [Fact]
    public async Task MissingSupervisorTokenNeverMakesAConfiguredInstallFresh()
    {
        // No SUPERVISOR_TOKEN is configured in tests and the Home Assistant endpoints are unreachable; a saved
        // configuration alone must keep the install live.
        await SeedSavedConfigurationAsync(new DashboardConfiguration(CompiledCameraIds, []));

        using var factory = CreateFactory();
        using var client = factory.CreateIngressClient();

        Assert.Equal("live", (await BootstrapAsync(client)).GetProperty("mode").GetString());
    }

    [Fact]
    public async Task DemoAlarmFlowAndWorkersNeverContactHomeAssistant()
    {
        using var recorder = new ConnectionRecorder();
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["Dashboard:HomeAssistant:ApiBaseUri"] = $"http://127.0.0.1:{recorder.Port}/",
            ["Dashboard:HomeAssistant:MediaWebSocketUri"] = $"ws://127.0.0.1:{recorder.Port}/websocket",
        });
        using var admin = factory.CreateIngressClient(Supervisor.AdminId);

        var bootstrap = await BootstrapAsync(admin);
        Assert.Equal("demo", bootstrap.GetProperty("mode").GetString());

        using var intentResponse = await admin.PostAsync("/api/v1/alarm/intents", null);
        Assert.Equal(HttpStatusCode.OK, intentResponse.StatusCode);
        var intent = JsonElement.Parse(await intentResponse.Content.ReadAsStringAsync());
        Assert.Equal(["Demo Siren"],
            intent.GetProperty("enabledSirens").EnumerateArray().Select(item => item.GetString()!).ToArray());

        using var confirmContent = new StringContent(
            $$"""{"intentId":"{{intent.GetProperty("intentId").GetString()}}"}""", Encoding.UTF8, "application/json");
        using var confirmResponse = await admin.PostAsync("/api/v1/alarm/confirm", confirmContent);
        Assert.Equal(HttpStatusCode.OK, confirmResponse.StatusCode);

        // Intents, confirm and stop are distinct paths, so one admin stays inside the per-path command limits.
        using var stopResponse = await admin.PostAsync("/api/v1/alarm/stop", null);
        Assert.Equal(HttpStatusCode.OK, stopResponse.StatusCode);

        // Give the alarm and media workers a moment: any leak would show up as a connection to the recorder.
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(0, recorder.Connections);
    }

    [Fact]
    public async Task DemoSnapshotsAreServedWithoutHomeAssistant()
    {
        using var recorder = new ConnectionRecorder();
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["Dashboard:HomeAssistant:ApiBaseUri"] = $"http://127.0.0.1:{recorder.Port}/",
            ["Dashboard:HomeAssistant:MediaWebSocketUri"] = $"ws://127.0.0.1:{recorder.Port}/websocket",
        });
        using var client = factory.CreateIngressClient();

        using var response = await client.GetAsync("/api/v1/cameras/demo-entrance/snapshot");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType!.MediaType);
        var image = await response.Content.ReadAsByteArrayAsync();
        Assert.True(image.Length > 1000);
        Assert.Equal(0, recorder.Connections);
    }

    [Fact]
    public async Task DemoExitIsAdministratorOnlyProgressesToSetupAndSurvivesRestart()
    {
        using (var factory = CreateFactory())
        {
            using var ordinary = factory.CreateIngressClient();
            using var denied = await ordinary.PostAsync("/api/v1/demo/exit", null);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

            using var admin = factory.CreateIngressClient(Supervisor.AdminId);
            using var accepted = await admin.PostAsync("/api/v1/demo/exit", null);
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            Assert.Equal("setup", JsonElement.Parse(await accepted.Content.ReadAsStringAsync()).GetProperty("mode").GetString());

            var bootstrap = await BootstrapAsync(admin);
            Assert.Equal("setup", bootstrap.GetProperty("mode").GetString());
            Assert.Empty(CameraIds(bootstrap));
            Assert.False(bootstrap.GetProperty("capabilities").GetProperty("globalAlarm").GetBoolean());
            Assert.True(File.Exists(Path.Combine(_dataDirectory, "demo-exit.marker")));
        }

        // A restarted server honors the durable marker: setup, not demo, and still not live.
        using var restarted = CreateFactory();
        using var restartedAdmin = restarted.CreateIngressClient(Supervisor.AdminId);
        var afterRestart = await BootstrapAsync(restartedAdmin);
        Assert.Equal("setup", afterRestart.GetProperty("mode").GetString());
        Assert.Empty(CameraIds(afterRestart));

        using var secondExit = await restartedAdmin.PostAsync("/api/v1/demo/exit", null);
        Assert.Equal(HttpStatusCode.Conflict, secondExit.StatusCode);
    }

    [Fact]
    public async Task ConfigurationWritesAreRefusedOutsideLiveMode()
    {
        using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient(Supervisor.AdminId);

        using var read = await admin.GetAsync("/api/v1/configuration");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(0, JsonElement.Parse(await read.Content.ReadAsStringAsync()).GetProperty("revision").GetInt64());

        using var content = new StringContent("""{"enabledCameras":[],"enabledSirens":[]}""", Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration") { Content = content };
        request.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        using var refused = await admin.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("demo-mode", JsonElement.Parse(await refused.Content.ReadAsStringAsync()).GetProperty("error").GetString());
        Assert.Null(await new SqliteRevisionedConfigurationStore(DatabasePath).TryReadRevisionAsync());
    }

    /// <summary>Counts every TCP connection attempt: a stand-in Home Assistant that must never be reached from demo.</summary>
    private sealed class ConnectionRecorder : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _lifetime = new();
        private int _connections;

        public ConnectionRecorder()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _ = AcceptLoopAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                    Interlocked.Increment(ref _connections);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            _listener.Stop();
            _lifetime.Dispose();
        }
    }
}
