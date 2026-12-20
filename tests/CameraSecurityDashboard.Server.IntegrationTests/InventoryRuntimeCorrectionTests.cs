using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Domain.Incidents;
using CameraSecurityDashboard.Infrastructure.Persistence;
using CameraSecurityDashboard.Server.Cameras;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CameraSecurityDashboard.Server.IntegrationTests;

/// <summary>
/// Pass 2 correction 1, composed host: a durable row with duplicate JSON keys starts the host in the disabled
/// safe world with named errors while Stop stays available; a client disconnect after a committed save cannot
/// strand the revision inactive until the next save or restart; and one captured snapshot drives a response's
/// catalog identity and enablement together. Synthetic throughout: no Home Assistant is reachable.
/// </summary>
public sealed class InventoryRuntimeCorrectionTests : IDisposable
{
    private static readonly string[] LegacyCameraIds =
        ["sample-camera-01", "sample-camera-02", "sample-camera-03", "sample-camera-04", "sample-camera-05", "sample-camera-06", "sample-camera-07", "sample-camera-08"];

    private readonly string _dataDirectory = Directory.CreateTempSubdirectory("camera-dashboard-correction1-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string DatabasePath => Path.Combine(_dataDirectory, "dashboard.db");

    private IngressFactory CreateFactory(Action<IServiceCollection>? configure = null) => new(
        roles: new TestRoleResolver(new Dictionary<string, bool?>
        {
            ["admin-1"] = true,
            [Supervisor.UserId] = false,
        }),
        configure: configure,
        settings: new Dictionary<string, string?> { ["Dashboard:DataDirectory"] = _dataDirectory });

    private async Task SeedAsync(DashboardConfiguration configuration)
    {
        await using (var database = DashboardDbContext.Create(DatabasePath))
        {
            await database.Database.MigrateAsync();
        }

        var store = new SqliteRevisionedConfigurationStore(DatabasePath);
        await store.InitializeAsync(new DashboardConfiguration(LegacyCameraIds, []));
        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryUpdateAsync(0, configuration));
    }

    private async Task SeedRawAsync(long revision, string json)
    {
        await using var database = DashboardDbContext.Create(DatabasePath);
        await database.Database.MigrateAsync();
        await database.Database.ExecuteSqlAsync(
            $"INSERT INTO Configurations (Id, Revision, Json) VALUES (1, {revision}, {json})");
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonElement.Parse(await response.Content.ReadAsStringAsync());
    }

    private static string[] EnabledIds(JsonElement cameras) =>
        [.. cameras.EnumerateArray()
            .Where(camera => camera.GetProperty("enabled").GetBoolean())
            .Select(camera => camera.GetProperty("id").GetString()!)];

    [Theory]
    [InlineData("""{"EnabledCameras":["sample-camera-01"],"EnabledCameras":["sample-camera-07"],"EnabledSirens":[]}""")]
    [InlineData("""{"EnabledCameras":["sample-camera-01"],"EnabledSirens":["sample-camera-04"],"EnabledSirens":["sample-camera-08"]}""")]
    [InlineData("""{"EnabledCameras":[],"EnabledSirens":[],"SchemaVersion":3,"CameraInventory":{"Cameras":[],"Cameras":[]},"MonitoringMode":"Inventory"}""")]
    public async Task DuplicateKeyRowStartsTheHostDisabledWithNamedErrorsAndStopAvailable(string json)
    {
        await SeedRawAsync(3, json);
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        using var bootstrap = await admin.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, bootstrap.StatusCode);
        Assert.Contains("configuration-unreadable",
            await bootstrap.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var cameras = await admin.GetAsync("/api/v1/cameras");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, cameras.StatusCode);
        Assert.Contains("configuration-unreadable",
            await cameras.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var read = await admin.GetAsync("/api/v1/configuration");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
        Assert.Contains("configuration-unreadable",
            await read.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // An update against the unreadable row is a named refusal, never a rewrite of the row.
        string[] none = [];
        using var update = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new { enabledCameras = none, enabledSirens = none }),
        };
        update.Headers.TryAddWithoutValidation("If-Match", "\"3\"");
        using var refused = await admin.SendAsync(update);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("configuration-unreadable",
            await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Stop never reads configuration: the retained safety path stays available on the started host.
        using var stop = await admin.PostAsync("/api/v1/alarm/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);

        await using var database = DashboardDbContext.Create(DatabasePath);
        var row = await database.Configurations.AsNoTracking().SingleAsync(record => record.Id == 1);
        Assert.Equal((3L, json), (row.Revision, row.Json));
    }

    /// <summary>Holds the publication the PUT triggers until the test releases it; timing control only.</summary>
    private sealed class HoldPublication(
        ICameraConfigurationPublication inner,
        TaskCompletionSource entered,
        Task proceed) : ICameraConfigurationPublication
    {
        public async ValueTask<CameraRuntimePublication> PublishCommittedAsync(CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await proceed;
            return await inner.PublishCommittedAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task ClientDisconnectAfterCommitStillActivatesTheCommittedRevision()
    {
        await SeedAsync(new DashboardConfiguration(LegacyCameraIds, ["sample-camera-04"]));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var factory = CreateFactory(services =>
        {
            var descriptor = services.Single(found => found.ServiceType == typeof(ICameraConfigurationPublication));
            services.Remove(descriptor);
            services.AddSingleton<ICameraConfigurationPublication>(provider => new HoldPublication(
                (ICameraConfigurationPublication)descriptor.ImplementationFactory!(provider), entered, proceed.Task));
        });
        using var admin = factory.CreateIngressClient("admin-1");

        string[] onlySampleCamera01 = ["sample-camera-01"];
        string[] keptSirens = ["sample-camera-04"];
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new { enabledCameras = onlySampleCamera01, enabledSirens = keptSirens }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        using var disconnect = new CancellationTokenSource();
        var put = admin.SendAsync(request, disconnect.Token);

        // The decorator is reached only after the CAS committed; the client then disconnects before publication.
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await disconnect.CancelAsync();
        await Task.Delay(200);
        proceed.TrySetResult();
        try
        {
            // The client task settles as a cancellation or as an aborted response depending on the in-memory
            // transport; neither is the contract under test, which is server-side convergence below.
            (await put).Dispose();
        }
        catch (OperationCanceledException)
        {
        }

        // The committed revision activates without another save or a restart, visible to the next viewer.
        using var fresh = factory.CreateIngressClient();
        var converged = default(JsonElement);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            converged = await GetJsonAsync(fresh, "/api/v1/bootstrap");
            if (converged.GetProperty("activeConfigurationRevision").GetInt64() == 2)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.Equal(2, converged.GetProperty("configurationRevision").GetInt64());
        Assert.Equal(2, converged.GetProperty("activeConfigurationRevision").GetInt64());
        Assert.Equal(onlySampleCamera01, EnabledIds(converged.GetProperty("cameras")));
    }

    /// <summary>The first snapshot read answers with the pre-publication world, later reads with the live one.</summary>
    private sealed class FirstReadStaleSource(
        EffectiveCameraSnapshot stale,
        IEffectiveCameraSnapshotSource live) : IEffectiveCameraSnapshotSource
    {
        private int _reads;

        public EffectiveCameraSnapshot Current =>
            Interlocked.Increment(ref _reads) == 1 ? stale : live.Current;
    }

    private static EffectiveCameraSnapshot StaleWorld() => new(1, 1, CameraMonitoringMode.Inventory,
        [new EffectiveCamera("porch", "Porch", 0, Enabled: false,
            PrimaryEligible: true, IsDefaultPrimary: true, PersistentLive: true, CameraLiveAccess.Continuous,
            SnapshotEntityId: null, LiveEntityId: "camera.porch_live", LiveControlSwitchEntityId: null,
            SnapshotBindingToken: null, new Dictionary<string, SecurityActivity>(StringComparer.Ordinal))]);

    private static DashboardConfiguration TwoCameraInventory() => new(
        ["sample-camera-01"], ["sample-camera-04"], DashboardConfigurationSchema.CurrentVersion,
        new CameraInventory(
        [
            new InventoryCamera("porch", "Porch", 0, enabled: true, liveEntityId: "camera.porch_live"),
            new InventoryCamera("gate", "Gate", 1, enabled: true, liveEntityId: "camera.gate_live"),
        ]),
        CameraMonitoringMode.Inventory);

    private IngressFactory CreateFirstReadStaleFactory() => CreateFactory(services =>
    {
        var descriptor = services.Single(found => found.ServiceType == typeof(IEffectiveCameraSnapshotSource));
        services.Remove(descriptor);
        services.AddSingleton<IEffectiveCameraSnapshotSource>(new FirstReadStaleSource(
            StaleWorld(), (IEffectiveCameraSnapshotSource)descriptor.ImplementationInstance!));
    });

    [Fact]
    public async Task CamerasResponseDerivesIdentityAndEnablementFromOneCapturedSnapshot()
    {
        await SeedAsync(TwoCameraInventory());
        await using var factory = CreateFirstReadStaleFactory();
        using var client = factory.CreateIngressClient();

        // The request's captured snapshot is the pre-publication world: every returned field must come from it.
        var captured = await GetJsonAsync(client, "/api/v1/cameras");
        Assert.Equal(["porch"],
            captured.EnumerateArray().Select(camera => camera.GetProperty("id").GetString()!).ToArray());
        Assert.Empty(EnabledIds(captured));

        // The next request reads the published world and is coherent on the other side of the switch.
        var current = await GetJsonAsync(client, "/api/v1/cameras");
        Assert.Equal(["porch", "gate"],
            current.EnumerateArray().Select(camera => camera.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(["porch", "gate"], EnabledIds(current));
    }

    [Fact]
    public async Task BootstrapDerivesIdentityAndEnablementFromOneCapturedSnapshot()
    {
        await SeedAsync(TwoCameraInventory());
        await using var factory = CreateFirstReadStaleFactory();
        using var client = factory.CreateIngressClient();

        var captured = await GetJsonAsync(client, "/api/v1/bootstrap");
        Assert.Equal(["porch"],
            captured.GetProperty("cameras").EnumerateArray()
                .Select(camera => camera.GetProperty("id").GetString()!).ToArray());
        Assert.Empty(EnabledIds(captured.GetProperty("cameras")));

        var current = await GetJsonAsync(client, "/api/v1/bootstrap");
        Assert.Equal(["porch", "gate"],
            current.GetProperty("cameras").EnumerateArray()
                .Select(camera => camera.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(["porch", "gate"], EnabledIds(current.GetProperty("cameras")));
    }
}
