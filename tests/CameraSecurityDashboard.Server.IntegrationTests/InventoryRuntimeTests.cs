using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Infrastructure.Persistence;
using CameraSecurityDashboard.Server.Cameras;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CameraSecurityDashboard.Server.IntegrationTests;

/// <summary>
/// R1 pass 2: the composed server derives catalog, media gating, capacity and event lookup from one immutable
/// effective snapshot. Legacy installs keep their exact behavior; an opted-in inventory owns camera enablement;
/// committed-but-not-active states stay visible and converge on restart; unreadable durable schemas are named
/// client/service errors, never raw 500s. Everything here is synthetic: no Home Assistant is reachable.
/// </summary>
public sealed class InventoryRuntimeTests : IDisposable
{
    private static readonly string[] LegacyCameraIds =
        ["sample-camera-01", "sample-camera-02", "sample-camera-03", "sample-camera-04", "sample-camera-05", "sample-camera-06", "sample-camera-07", "sample-camera-08"];

    private readonly string _dataDirectory = Directory.CreateTempSubdirectory("camera-dashboard-inventory-").FullName;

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

    private IngressFactory CreateFactory() => new(
        roles: new TestRoleResolver(new Dictionary<string, bool?>
        {
            ["admin-1"] = true,
            [Supervisor.UserId] = false,
        }),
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

    private static InventoryCamera Camera(
        string id, int order, bool enabled = true, string? live = null, string? snapshot = null) =>
        new(id, "Camera " + id, order, enabled, snapshotEntityId: snapshot, liveEntityId: live);

    private static DashboardConfiguration InventoryMode(params InventoryCamera[] cameras) => new(
        ["sample-camera-01"], ["sample-camera-04"], DashboardConfigurationSchema.CurrentVersion,
        new CameraInventory(cameras), CameraMonitoringMode.Inventory);

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonElement.Parse(await response.Content.ReadAsStringAsync());
    }

    private static string[] CameraIds(JsonElement payload, string property = "cameras") =>
        [.. payload.GetProperty(property).EnumerateArray().Select(camera => camera.GetProperty("id").GetString()!)];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    public async Task InventoryModeCatalogAndCountsDeriveFromTheSnapshot(int count)
    {
        var cameras = Enumerable.Range(0, count)
            .Select(index => Camera($"camera-{index}", index, enabled: index % 3 != 0, live: $"camera.live_{index}"))
            .ToArray();
        await SeedAsync(InventoryMode(cameras));
        await using var factory = CreateFactory();
        using var client = factory.CreateIngressClient();

        var bootstrap = await GetJsonAsync(client, "/api/v1/bootstrap");
        Assert.Equal(cameras.Select(camera => camera.Id), CameraIds(bootstrap));
        foreach (var entry in bootstrap.GetProperty("cameras").EnumerateArray())
        {
            var id = entry.GetProperty("id").GetString()!;
            Assert.Equal(cameras.Single(camera => camera.Id == id).Enabled, entry.GetProperty("enabled").GetBoolean());
        }

        var catalog = await GetJsonAsync(client, "/api/v1/cameras");
        Assert.Equal(count, catalog.GetArrayLength());

        if (count > 0)
        {
            // Synthetic environment: the bound camera entity has no reachable Home Assistant, so the tile is
            // honestly unavailable rather than an internal error; an unknown camera id stays 404.
            using var tile = await client.GetAsync($"/api/v1/cameras/{cameras[0].Id}/snapshot");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, tile.StatusCode);
        }

        using var unknown = await client.GetAsync("/api/v1/cameras/not-configured/snapshot");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task ExplicitEmptyInventoryShowsZeroCamerasNeverTheLegacyEight()
    {
        await SeedAsync(InventoryMode());
        await using var factory = CreateFactory();
        using var client = factory.CreateIngressClient();
        var bootstrap = await GetJsonAsync(client, "/api/v1/bootstrap");
        Assert.Empty(CameraIds(bootstrap));
    }

    [Fact]
    public async Task InventoryOwnsCameraEnablementOnTheLegacyConfigurationSurface()
    {
        await SeedAsync(InventoryMode(
            Camera("porch", 0, live: "camera.porch_live"),
            Camera("gate", 1, enabled: false, snapshot: "camera.gate_snapshot")));
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        // GET presents the effective enabled set so an old client echoes truth back.
        var configuration = await GetJsonAsync(admin, "/api/v1/configuration");
        var revision = configuration.GetProperty("revision").GetInt64();
        Assert.Equal(["porch"],
            configuration.GetProperty("configuration").GetProperty("enabledCameras")
                .EnumerateArray().Select(value => value.GetString()!).ToArray());

        // A camera enablement change through the legacy list is a named conflict, never an ineffective success.
        string[] changedCameras = ["porch", "gate"];
        string[] keptSirens = ["sample-camera-04"];
        using var cameraChange = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new { enabledCameras = changedCameras, enabledSirens = keptSirens }),
        };
        cameraChange.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
        using var rejected = await admin.SendAsync(cameraChange);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("camera-enablement-managed-by-inventory",
            await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // A siren-only write (echoing the effective camera set) succeeds and preserves the inventory exactly.
        string[] echoedCameras = ["porch"];
        string[] newSirens = ["sample-camera-04", "sample-camera-08"];
        using var sirenOnly = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new { enabledCameras = echoedCameras, enabledSirens = newSirens }),
        };
        sirenOnly.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
        using var accepted = await admin.SendAsync(sirenOnly);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var acceptedBody = JsonElement.Parse(await accepted.Content.ReadAsStringAsync());
        Assert.Equal(revision + 1, acceptedBody.GetProperty("revision").GetInt64());
        Assert.Equal(revision + 1, acceptedBody.GetProperty("activeRevision").GetInt64());
        Assert.True(acceptedBody.GetProperty("applied").GetBoolean());

        var durable = await factory.Services.GetRequiredService<SqliteRevisionedConfigurationStore>().ReadAsync();
        Assert.Equal(["sample-camera-04", "sample-camera-08"], durable.Configuration.EnabledSirens);
        Assert.Equal(["sample-camera-01"], durable.Configuration.EnabledCameras);
        Assert.Equal(2, durable.Configuration.CameraInventory!.Cameras.Count);
        Assert.Equal(CameraMonitoringMode.Inventory, durable.Configuration.MonitoringMode);
    }

    [Fact]
    public async Task UnreadableFutureSchemaRowYieldsNamedResponsesNotFiveHundreds()
    {
        const string futureJson =
            """{"EnabledCameras":[],"EnabledSirens":["sample-camera-04"],"SchemaVersion":4,"CameraInventory":{"Cameras":[]}}""";
        await SeedRawAsync(2, futureJson);
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        using var bootstrap = await admin.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, bootstrap.StatusCode);
        Assert.Contains("configuration-schema-unsupported",
            await bootstrap.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var cameras = await admin.GetAsync("/api/v1/cameras");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, cameras.StatusCode);

        using var read = await admin.GetAsync("/api/v1/configuration");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
        Assert.Contains("configuration-schema-unsupported",
            await read.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        string[] noCameras = [];
        using var update = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new { enabledCameras = noCameras, enabledSirens = noCameras }),
        };
        update.Headers.TryAddWithoutValidation("If-Match", "\"2\"");
        using var updateResponse = await admin.SendAsync(update);
        Assert.Equal(HttpStatusCode.Conflict, updateResponse.StatusCode);
        Assert.Contains("configuration-schema-unsupported",
            await updateResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var intent = await admin.PostAsync("/api/v1/alarm/intents", null);
        Assert.Equal(HttpStatusCode.Conflict, intent.StatusCode);
        Assert.Contains("configuration-schema-unsupported",
            await intent.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await using var database = DashboardDbContext.Create(DatabasePath);
        var row = await database.Configurations.AsNoTracking().SingleAsync(record => record.Id == 1);
        Assert.Equal((2L, futureJson), (row.Revision, row.Json));
    }

    [Fact]
    public async Task CommittedButNotActiveStaysVisibleAndConvergesOnRestart()
    {
        await SeedAsync(new DashboardConfiguration(LegacyCameraIds, ["sample-camera-04", "sample-camera-08"]));
        var inventory = InventoryMode(
            Camera("porch", 0, live: "camera.porch_live"),
            Camera("gate", 1, snapshot: "camera.gate_snapshot"));

        await using (var factory = CreateFactory())
        {
            using var client = factory.CreateIngressClient();
            var bootstrap = await GetJsonAsync(client, "/api/v1/bootstrap");
            Assert.Equal(LegacyCameraIds, CameraIds(bootstrap));
            Assert.Equal(1, bootstrap.GetProperty("activeConfigurationRevision").GetInt64());

            // A direct durable write bypasses the publication seam: the row is committed but the active world
            // must keep serving the last published revision, visibly, instead of mixing half-applied state.
            var store = factory.Services.GetRequiredService<SqliteRevisionedConfigurationStore>();
            Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryUpdateAsync(1, inventory));

            var stale = await GetJsonAsync(client, "/api/v1/bootstrap");
            Assert.Equal(LegacyCameraIds, CameraIds(stale));
            Assert.Equal(2, stale.GetProperty("configurationRevision").GetInt64());
            Assert.Equal(1, stale.GetProperty("activeConfigurationRevision").GetInt64());
        }

        // Restart converges the committed state without rewriting the revision.
        await using var restarted = CreateFactory();
        using var restartedClient = restarted.CreateIngressClient();
        var converged = await GetJsonAsync(restartedClient, "/api/v1/bootstrap");
        Assert.Equal(["porch", "gate"], CameraIds(converged));
        Assert.Equal(2, converged.GetProperty("configurationRevision").GetInt64());
        Assert.Equal(2, converged.GetProperty("activeConfigurationRevision").GetInt64());
        var durable = await new SqliteRevisionedConfigurationStore(DatabasePath).ReadAsync();
        Assert.Equal(2, durable.Revision);
    }

    [Fact]
    public async Task PublicationInvalidatesOnlyChangedCameraSessions()
    {
        await SeedAsync(InventoryMode(
            Camera("porch", 0, live: "camera.porch_live"),
            Camera("yard", 1, live: "camera.yard_live")));
        await using var factory = CreateFactory();
        using var client = factory.CreateIngressClient();

        async Task<string> CreateSessionAsync(string cameraId)
        {
            using var response = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var path = JsonElement.Parse(await response.Content.ReadAsStringAsync()).GetProperty("path").GetString()!;
            return path[(path.LastIndexOf('/') + 1)..];
        }

        var porchSession = await CreateSessionAsync("porch");
        var yardSession = await CreateSessionAsync("yard");

        // Rebind porch's live entity through the owning store, then activate through the publication seam.
        var store = factory.Services.GetRequiredService<SqliteRevisionedConfigurationStore>();
        var current = await store.ReadAsync();
        var rebound = new DashboardConfiguration(
            current.Configuration.EnabledCameras,
            current.Configuration.EnabledSirens,
            DashboardConfigurationSchema.CurrentVersion,
            new CameraInventory([
                Camera("porch", 0, live: "camera.porch_new_live"),
                Camera("yard", 1, live: "camera.yard_live"),
            ]),
            CameraMonitoringMode.Inventory);
        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryUpdateAsync(current.Revision, rebound));
        var publication = await factory.Services.GetRequiredService<ICameraConfigurationPublication>()
            .PublishCommittedAsync();
        Assert.True(publication.Applied);
        Assert.Equal(["porch"], publication.InvalidatedCameraIds);

        // The changed camera's session is revoked; the unchanged camera's session survives (its fetch may still
        // be unavailable without Home Assistant, but the session itself resolves).
        using var revoked = await client.GetAsync($"/api/v1/media/sessions/{porchSession}");
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        using var kept = await client.GetAsync($"/api/v1/media/sessions/{yardSession}");
        Assert.NotEqual(HttpStatusCode.NotFound, kept.StatusCode);
    }

    [Fact]
    public async Task LegacyInstallKeepsItsCatalogAndEnablementPublishesWithoutRestart()
    {
        await SeedAsync(new DashboardConfiguration(LegacyCameraIds, ["sample-camera-04", "sample-camera-08"]));
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        var bootstrap = await GetJsonAsync(admin, "/api/v1/bootstrap");
        Assert.Equal(LegacyCameraIds, CameraIds(bootstrap));
        Assert.All(bootstrap.GetProperty("cameras").EnumerateArray(),
            camera => Assert.True(camera.GetProperty("enabled").GetBoolean()));
        var sampleCamera02 = bootstrap.GetProperty("cameras").EnumerateArray()
            .Single(camera => camera.GetProperty("id").GetString() == "sample-camera-02");
        Assert.False(sampleCamera02.GetProperty("primaryEligible").GetBoolean());
        Assert.False(sampleCamera02.GetProperty("persistentLive").GetBoolean());

        string[] onlySampleCamera01 = ["sample-camera-01"];
        string[] keptSirens = ["sample-camera-04", "sample-camera-08"];
        using var update = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new { enabledCameras = onlySampleCamera01, enabledSirens = keptSirens }),
        };
        update.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        using var response = await admin.SendAsync(update);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var refreshed = await GetJsonAsync(admin, "/api/v1/bootstrap");
        Assert.Equal(onlySampleCamera01,
            refreshed.GetProperty("cameras").EnumerateArray()
                .Where(camera => camera.GetProperty("enabled").GetBoolean())
                .Select(camera => camera.GetProperty("id").GetString()!)
                .ToArray());

        using var media = await admin.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" });
        Assert.Equal(HttpStatusCode.OK, media.StatusCode);
    }
}
