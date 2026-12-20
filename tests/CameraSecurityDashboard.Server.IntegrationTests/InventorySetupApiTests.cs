using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Infrastructure.Persistence;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CameraSecurityDashboard.Server.IntegrationTests;

/// <summary>
/// R1 pass 3, composed host: the admin camera-setup surface. Discovery is explicit, bounded, read-only safe
/// metadata through the real Home Assistant adapter against fake HTTP — zero service or media calls ever.
/// The inventory GET/CAS-write/import endpoints are admin-only, Ingress/CSRF-guarded, validate before CAS,
/// preserve the legacy enable lists and sirens exactly, keep draft edits away from the effective legacy
/// runtime, and make activation an explicit monitoring-mode opt-in. Synthetic throughout: no real Home
/// Assistant, camera, siren or switch is ever contacted.
/// </summary>
public sealed class InventorySetupApiTests : IDisposable
{
    private static readonly string[] LegacyCameraIds =
        ["sample-camera-01", "sample-camera-02", "sample-camera-03", "sample-camera-04", "sample-camera-05", "sample-camera-06", "sample-camera-07", "sample-camera-08"];

    private static readonly string[] SampleLegacySirens = ["sample-camera-04", "sample-camera-08"];

    private readonly string _dataDirectory = Directory.CreateTempSubdirectory("camera-dashboard-setup-").FullName;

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

    /// <summary>A fake Home Assistant REST surface: records every request and answers GET states only.</summary>
    private sealed class HomeAssistantHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage?>? Respond { get; set; }

        public string StatesJson { get; set; } = "[]";

        public bool Unreachable { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            }

            if (Respond?.Invoke(request) is { } scripted)
            {
                return Task.FromResult(scripted);
            }

            if (Unreachable)
            {
                throw new HttpRequestException("Home Assistant is unreachable.");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/states", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(StatesJson, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private readonly HomeAssistantHandler _homeAssistant = new();

    private IngressFactory CreateFactory(bool freshInstall = false) => new(
        roles: new TestRoleResolver(new Dictionary<string, bool?>
        {
            ["admin-1"] = true,
            [Supervisor.UserId] = false,
        }),
        configure: services => services.AddHttpClient("home-assistant-media")
            .ConfigurePrimaryHttpMessageHandler(() => _homeAssistant),
        settings: new Dictionary<string, string?> { ["Dashboard:DataDirectory"] = _dataDirectory },
        freshInstall: freshInstall);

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

    private Task SeedSampleLegacyAsync() => SeedAsync(new DashboardConfiguration(LegacyCameraIds, SampleLegacySirens));

    private async Task SeedRawAsync(long revision, string json)
    {
        await using var database = DashboardDbContext.Create(DatabasePath);
        await database.Database.MigrateAsync();
        await database.Database.ExecuteSqlAsync(
            $"INSERT INTO Configurations (Id, Revision, Json) VALUES (1, {revision}, {json})");
    }

    private async Task<(long Revision, string Json)> ReadRowAsync()
    {
        await using var database = DashboardDbContext.Create(DatabasePath);
        var record = await database.Configurations.AsNoTracking().SingleAsync(row => row.Id == 1);
        return (record.Revision, record.Json);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync());

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private static HttpRequestMessage InventoryPut(long revision, string monitoringMode, params object[] cameras)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration/inventory")
        {
            Content = JsonContent.Create(new { monitoringMode, cameras }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
        return request;
    }

    private static HttpRequestMessage ImportPost(long revision)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/configuration/inventory/import");
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
        return request;
    }

    private static Dictionary<string, JsonElement> CamerasById(JsonElement payload) =>
        payload.GetProperty("cameras").EnumerateArray()
            .ToDictionary(camera => camera.GetProperty("id").GetString()!, camera => camera);

    private static string? OptionalText(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.String
            ? value.GetString()
            : null;

    [Fact]
    public async Task DiscoveryIsAdminOnlyAndServesOnlySafeMetadataWithZeroActionCalls()
    {
        _homeAssistant.StatesJson = """
            [
              {"entity_id":"camera.porch_live","state":"idle","attributes":{"friendly_name":"Porch Live",
               "access_token":"SECRET-TOKEN-VALUE","entity_picture":"/api/camera_proxy/camera.porch_live?token=SECRET-TOKEN-VALUE",
               "stream_source":"rtsp://private-host/stream"}},
              {"entity_id":"binary_sensor.porch_motion","state":"on","attributes":{"friendly_name":"Porch Motion","device_class":"motion"}},
              {"entity_id":"camera.dead_cam","state":"unavailable","attributes":{"friendly_name":"Dead\u0007Cam  "}},
              {"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen"}},
              {"entity_id":"camera.Bad-Shape","state":"idle","attributes":{}}
            ]
            """;
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var user = factory.CreateIngressClient();
        using var denied = await user.GetAsync("/api/v1/setup/entities");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var admin = factory.CreateIngressClient("admin-1");
        _homeAssistant.Requests.Clear();
        using var response = await admin.GetAsync("/api/v1/setup/entities");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("SECRET-TOKEN-VALUE", body, StringComparison.Ordinal);
        Assert.DoesNotContain("rtsp://", body, StringComparison.Ordinal);
        Assert.DoesNotContain("entity_picture", body, StringComparison.Ordinal);

        var payload = JsonElement.Parse(body);
        var entities = payload.GetProperty("entities").EnumerateArray().ToArray();
        Assert.Equal(["binary_sensor.porch_motion", "camera.dead_cam", "camera.porch_live"],
            entities.Select(entity => entity.GetProperty("entityId").GetString()!).ToArray());
        foreach (var entity in entities)
        {
            // The projection is an allowlist: exactly these five keys, nothing an attribute payload carries.
            Assert.Equal(["entityId", "name", "domain", "available", "deviceClass"],
                entity.EnumerateObject().Select(property => property.Name).ToArray());
        }

        var porch = entities.Single(entity => entity.GetProperty("entityId").GetString() == "camera.porch_live");
        Assert.Equal("Porch Live", porch.GetProperty("name").GetString());
        Assert.True(porch.GetProperty("available").GetBoolean());
        var dead = entities.Single(entity => entity.GetProperty("entityId").GetString() == "camera.dead_cam");
        Assert.Equal("DeadCam", dead.GetProperty("name").GetString());
        Assert.False(dead.GetProperty("available").GetBoolean());
        var motion = entities.Single(entity => entity.GetProperty("entityId").GetString() == "binary_sensor.porch_motion");
        Assert.Equal("motion", motion.GetProperty("deviceClass").GetString());
        Assert.False(payload.GetProperty("truncated").GetBoolean());

        // Discovery reads metadata once and commands nothing: no service, media, proxy or switch call exists.
        Assert.Equal(["GET /core/api/states"], _homeAssistant.Requests);
    }

    [Fact]
    public async Task DiscoveryFiltersByRoleAndSearchAndRefusesUnknownRoles()
    {
        _homeAssistant.StatesJson = """
            [
              {"entity_id":"camera.porch_live","state":"idle","attributes":{"friendly_name":"Porch Live"}},
              {"entity_id":"camera.gate_snap","state":"idle","attributes":{"friendly_name":"Gate Snapshot"}},
              {"entity_id":"binary_sensor.porch_motion","state":"off","attributes":{"device_class":"motion"}},
              {"entity_id":"binary_sensor.gate_person","state":"off","attributes":{"device_class":"occupancy"}}
            ]
            """;
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        var snapshots = await GetJsonAsync(admin, "/api/v1/setup/entities?role=snapshot");
        Assert.All(snapshots.GetProperty("entities").EnumerateArray(),
            entity => Assert.Equal("camera", entity.GetProperty("domain").GetString()));
        Assert.Equal(2, snapshots.GetProperty("entities").GetArrayLength());

        var motion = await GetJsonAsync(admin, "/api/v1/setup/entities?role=motion");
        Assert.All(motion.GetProperty("entities").EnumerateArray(),
            entity => Assert.Equal("binary_sensor", entity.GetProperty("domain").GetString()));

        var searched = await GetJsonAsync(admin, "/api/v1/setup/entities?search=PORCH");
        Assert.Equal(["binary_sensor.porch_motion", "camera.porch_live"],
            searched.GetProperty("entities").EnumerateArray()
                .Select(entity => entity.GetProperty("entityId").GetString()!).ToArray());

        using var unknown = await admin.GetAsync("/api/v1/setup/entities?role=shell");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task DiscoveryIsBoundedAndReportsTruncation()
    {
        var states = new StringBuilder("[");
        for (var index = 0; index < 450; index++)
        {
            if (index > 0)
            {
                states.Append(',');
            }

            states.Append("{\"entity_id\":\"camera.generated_")
                .Append(index.ToString("d4", System.Globalization.CultureInfo.InvariantCulture))
                .Append("\",\"state\":\"idle\",\"attributes\":{}}");
        }

        states.Append(']');
        _homeAssistant.StatesJson = states.ToString();
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        var payload = await GetJsonAsync(admin, "/api/v1/setup/entities");
        Assert.Equal(400, payload.GetProperty("entities").GetArrayLength());
        Assert.True(payload.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task DiscoveryOfflineIsNamedAndPreservesDraftAndSavedState()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");
        using var importReceipt = await admin.SendAsync(ImportPost(1));
        Assert.Equal(HttpStatusCode.OK, importReceipt.StatusCode);
        var before = await ReadRowAsync();

        _homeAssistant.Unreachable = true;
        using var offline = await admin.GetAsync("/api/v1/setup/entities");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, offline.StatusCode);
        Assert.Contains("discovery-unavailable", await offline.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // An unreachable integration never touches the draft or the saved configuration.
        Assert.Equal(before, await ReadRowAsync());
        var inventory = await GetJsonAsync(admin, "/api/v1/configuration/inventory");
        Assert.True(inventory.GetProperty("hasInventory").GetBoolean());
    }

    [Fact]
    public async Task DemoModeRefusesTheWholeSetupSurface()
    {
        await using var factory = CreateFactory(freshInstall: true);
        using var admin = factory.CreateIngressClient("admin-1");

        using var discovery = await admin.GetAsync("/api/v1/setup/entities");
        Assert.Equal(HttpStatusCode.Conflict, discovery.StatusCode);
        Assert.Contains("demo-mode", await discovery.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var read = await admin.GetAsync("/api/v1/configuration/inventory");
        Assert.Equal(HttpStatusCode.Conflict, read.StatusCode);

        using var save = await admin.SendAsync(InventoryPut(0, "Legacy"));
        Assert.Equal(HttpStatusCode.Conflict, save.StatusCode);
        Assert.Contains("demo-mode", await save.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var import = await admin.SendAsync(ImportPost(0));
        Assert.Equal(HttpStatusCode.Conflict, import.StatusCode);
    }

    [Fact]
    public async Task InventoryReadIsAdminOnlyAndTruthfulAboutDraftAbsence()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var user = factory.CreateIngressClient();
        using var denied = await user.GetAsync("/api/v1/configuration/inventory");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var admin = factory.CreateIngressClient("admin-1");
        var empty = await GetJsonAsync(admin, "/api/v1/configuration/inventory");
        Assert.Equal(1, empty.GetProperty("revision").GetInt64());
        Assert.Equal(1, empty.GetProperty("activeRevision").GetInt64());
        Assert.Equal("Legacy", empty.GetProperty("monitoringMode").GetString());
        Assert.False(empty.GetProperty("hasInventory").GetBoolean());
        Assert.Empty(empty.GetProperty("cameras").EnumerateArray());
        Assert.Equal(["sample-camera-02"], empty.GetProperty("sessionLimitedLiveCameraIds")
            .EnumerateArray().Select(id => id.GetString()!).ToArray());
    }

    [Fact]
    public async Task UnreadableStoredRowAnswersNamedErrorsOnTheInventorySurface()
    {
        await SeedRawAsync(2,
            """{"EnabledCameras":[],"EnabledSirens":[],"SchemaVersion":4,"CameraInventory":{"Cameras":[]}}""");
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        using var read = await admin.GetAsync("/api/v1/configuration/inventory");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
        Assert.Contains("configuration-schema-unsupported", await read.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var save = await admin.SendAsync(InventoryPut(2, "Legacy"));
        Assert.Equal(HttpStatusCode.Conflict, save.StatusCode);
        Assert.Contains("configuration-schema-unsupported", await save.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DraftSaveGeneratesServerIdsPreservesLegacyListsAndNeverChangesTheEffectiveRuntime()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        using var response = await admin.SendAsync(InventoryPut(1, "Legacy",
            new { displayName = "Porch", displayOrder = 0, enabled = true, snapshotEntityId = "camera.porch_snap" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await ReadJsonAsync(response);
        Assert.Equal(2, saved.GetProperty("revision").GetInt64());
        Assert.Equal(2, saved.GetProperty("activeRevision").GetInt64());
        Assert.True(saved.GetProperty("applied").GetBoolean());
        Assert.Equal("Legacy", saved.GetProperty("monitoringMode").GetString());
        var porch = Assert.Single(saved.GetProperty("cameras").EnumerateArray());
        var porchId = porch.GetProperty("id").GetString()!;
        Assert.Matches("^camera-[0-9a-f]{8}$", porchId);

        // The write is draft-only: stored enable lists and sirens stay exactly as saved, and the effective
        // legacy runtime still serves the compiled eight cameras.
        var durable = await new SqliteRevisionedConfigurationStore(DatabasePath).ReadAsync();
        Assert.Equal(LegacyCameraIds, durable.Configuration.EnabledCameras);
        Assert.Equal(SampleLegacySirens, durable.Configuration.EnabledSirens);
        Assert.Null(durable.Configuration.MonitoringMode);

        var bootstrap = await GetJsonAsync(factory.CreateIngressClient(), "/api/v1/bootstrap");
        Assert.Equal(LegacyCameraIds,
            bootstrap.GetProperty("cameras").EnumerateArray()
                .Select(camera => camera.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(2, bootstrap.GetProperty("activeConfigurationRevision").GetInt64());
    }

    [Fact]
    public async Task ClientInventedCameraIdsAreRefused()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        using var response = await admin.SendAsync(InventoryPut(1, "Legacy",
            new { id = "evil-cam", displayName = "Evil", displayOrder = 0, enabled = false }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("camera-unknown-id", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(1, (await ReadRowAsync()).Revision);
    }

    [Fact]
    public async Task MonitoringModeAcceptsOnlyTheLiteralNamesCaseInsensitively()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        // Numeric strings (defined enum numbers included) and undefined names are refused before any mutation.
        foreach (var mode in new[] { "0", "1", "7", "2", "-1", "unknown" })
        {
            using var refused = await admin.SendAsync(InventoryPut(1, mode,
                new { displayName = "Porch", displayOrder = 0, enabled = false }));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("unsupported-monitoring-mode", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Equal(1, (await ReadRowAsync()).Revision);
        }

        using var missing = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration/inventory")
        {
            Content = JsonContent.Create(new { cameras = Array.Empty<object>() }),
        };
        missing.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        using var missingResponse = await admin.SendAsync(missing);
        Assert.Equal(HttpStatusCode.BadRequest, missingResponse.StatusCode);
        Assert.Equal(1, (await ReadRowAsync()).Revision);

        // The literal names stay accepted case-insensitively.
        using var accepted = await admin.SendAsync(InventoryPut(1, "lEgAcY",
            new { displayName = "Porch", displayOrder = 0, enabled = false }));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task EnabledCameraWithoutDisplaySourceIsAFieldErrorWhileDisabledDraftsSave()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        using var refused = await admin.SendAsync(InventoryPut(1, "Legacy",
            new { displayName = "Porch", displayOrder = 0, enabled = true, motionEntityId = "binary_sensor.porch_motion" }));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var refusal = await ReadJsonAsync(refused);
        Assert.Equal("enabled-camera-needs-display-source", refusal.GetProperty("error").GetString());
        Assert.Equal("Porch", refusal.GetProperty("displayName").GetString());
        Assert.Equal(1, (await ReadRowAsync()).Revision);

        using var accepted = await admin.SendAsync(InventoryPut(1, "Legacy",
            new { displayName = "Porch", displayOrder = 0, enabled = false, motionEntityId = "binary_sensor.porch_motion" }));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task AmbiguousCrossCameraEventOwnershipIsRefusedByName()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        using var response = await admin.SendAsync(InventoryPut(1, "Legacy",
            new { displayName = "Porch", displayOrder = 0, enabled = false, motionEntityId = "binary_sensor.shared" },
            new { displayName = "Gate", displayOrder = 1, enabled = false, motionEntityId = "binary_sensor.shared" }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var refusal = await ReadJsonAsync(response);
        Assert.Equal("camera-inventory-invalid", refusal.GetProperty("error").GetString());
        Assert.Contains("binary_sensor.shared", refusal.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, (await ReadRowAsync()).Revision);
    }

    [Fact]
    public async Task StaleRevisionConflictNeverOverwritesTheStoredDraft()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");
        using var first = await admin.SendAsync(InventoryPut(1, "Legacy",
            new { displayName = "Porch", displayOrder = 0, enabled = false }));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var before = await ReadRowAsync();

        using var stale = await admin.SendAsync(InventoryPut(1, "Legacy",
            new { displayName = "Overwriter", displayOrder = 0, enabled = false }));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var conflict = await ReadJsonAsync(stale);
        Assert.Equal(1, conflict.GetProperty("expectedRevision").GetInt64());
        Assert.Equal(2, conflict.GetProperty("currentRevision").GetInt64());
        Assert.Equal(before, await ReadRowAsync());
    }

    [Fact]
    public async Task ImportComposesTheFullLegacyDraftWithoutActivatingMonitoring()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");

        using var response = await admin.SendAsync(ImportPost(1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var imported = await ReadJsonAsync(response);
        Assert.True(imported.GetProperty("imported").GetBoolean());
        Assert.Equal(2, imported.GetProperty("revision").GetInt64());
        var cameras = CamerasById(imported);
        Assert.Equal(LegacyCameraIds.ToHashSet(), cameras.Keys.ToHashSet());

        // A continuous legacy camera imports its full binding set.
        var sampleCamera01 = cameras["sample-camera-01"];
        Assert.Equal("camera.sample_camera_01_snapshots", sampleCamera01.GetProperty("snapshotEntityId").GetString());
        Assert.Equal("camera.sample_camera_01_fluent", sampleCamera01.GetProperty("liveEntityId").GetString());
        Assert.Equal("binary_sensor.sample_camera_01_motion", sampleCamera01.GetProperty("motionEntityId").GetString());
        Assert.Equal("binary_sensor.sample_camera_01_person", sampleCamera01.GetProperty("personEntityId").GetString());
        Assert.Equal("binary_sensor.sample_camera_01_vehicle", sampleCamera01.GetProperty("vehicleEntityId").GetString());
        Assert.True(sampleCamera01.GetProperty("enabled").GetBoolean());

        // A session-limited Ring camera has no continuous live representation in the inventory model; the
        // import carries its snapshot and events and leaves live honestly unbound.
        var sampleCamera02 = cameras["sample-camera-02"];
        Assert.Equal("camera.sample_camera_02_snapshot", sampleCamera02.GetProperty("snapshotEntityId").GetString());
        Assert.Null(OptionalText(sampleCamera02, "liveEntityId"));
        Assert.Equal("binary_sensor.sample_camera_02_doorbell", sampleCamera02.GetProperty("doorbellEntityId").GetString());
        Assert.Equal("binary_sensor.sample_camera_02_motion", sampleCamera02.GetProperty("motionEntityId").GetString());

        // Importing never activates: the stored mode stays legacy and the runtime keeps the compiled world.
        var durable = await new SqliteRevisionedConfigurationStore(DatabasePath).ReadAsync();
        Assert.Null(durable.Configuration.MonitoringMode);
        Assert.Equal(LegacyCameraIds, durable.Configuration.EnabledCameras);
        var bootstrap = await GetJsonAsync(factory.CreateIngressClient(), "/api/v1/bootstrap");
        Assert.Equal(LegacyCameraIds,
            bootstrap.GetProperty("cameras").EnumerateArray()
                .Select(camera => camera.GetProperty("id").GetString()!).ToArray());
    }

    [Fact]
    public async Task ImportIsIdempotentAndNeverOverwritesEdits()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");
        using var first = await admin.SendAsync(ImportPost(1));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var repeat = await admin.SendAsync(ImportPost(2));
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        var unchanged = await ReadJsonAsync(repeat);
        Assert.False(unchanged.GetProperty("imported").GetBoolean());
        Assert.Equal(2, unchanged.GetProperty("revision").GetInt64());

        // Edit the draft, then try importing again: the edit survives behind a named refusal.
        var inventory = await GetJsonAsync(admin, "/api/v1/configuration/inventory");
        var edited = inventory.GetProperty("cameras").EnumerateArray().Select(camera => (object)new
        {
            id = camera.GetProperty("id").GetString(),
            displayName = camera.GetProperty("id").GetString() == "sample-camera-01"
                ? "Sample Camera 01 Renamed"
                : camera.GetProperty("displayName").GetString(),
            displayOrder = camera.GetProperty("displayOrder").GetInt32(),
            enabled = camera.GetProperty("enabled").GetBoolean(),
            snapshotEntityId = OptionalText(camera, "snapshotEntityId"),
            liveEntityId = OptionalText(camera, "liveEntityId"),
            motionEntityId = OptionalText(camera, "motionEntityId"),
            personEntityId = OptionalText(camera, "personEntityId"),
            vehicleEntityId = OptionalText(camera, "vehicleEntityId"),
            doorbellEntityId = OptionalText(camera, "doorbellEntityId"),
        }).ToArray();
        using var editResponse = await admin.SendAsync(InventoryPut(2, "Legacy", edited));
        Assert.Equal(HttpStatusCode.OK, editResponse.StatusCode);

        using var blocked = await admin.SendAsync(ImportPost(3));
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("inventory-already-present", await blocked.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var retained = await GetJsonAsync(admin, "/api/v1/configuration/inventory");
        Assert.Equal("Sample Camera 01 Renamed", CamerasById(retained)["sample-camera-01"].GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task ExplicitActivationSwitchesTheRuntimeAndLeavesSirensAndStopUntouched()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();
        using var admin = factory.CreateIngressClient("admin-1");
        using var import = await admin.SendAsync(ImportPost(1));
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        var draft = await ReadJsonAsync(import);
        var echoed = draft.GetProperty("cameras").EnumerateArray().Select(camera => (object)new
        {
            id = camera.GetProperty("id").GetString(),
            displayName = camera.GetProperty("displayName").GetString(),
            displayOrder = camera.GetProperty("displayOrder").GetInt32(),
            enabled = camera.GetProperty("enabled").GetBoolean(),
            snapshotEntityId = OptionalText(camera, "snapshotEntityId"),
            liveEntityId = OptionalText(camera, "liveEntityId"),
            motionEntityId = OptionalText(camera, "motionEntityId"),
            personEntityId = OptionalText(camera, "personEntityId"),
            vehicleEntityId = OptionalText(camera, "vehicleEntityId"),
            doorbellEntityId = OptionalText(camera, "doorbellEntityId"),
        }).ToArray();

        using var activation = await admin.SendAsync(InventoryPut(2, "Inventory", echoed));
        Assert.Equal(HttpStatusCode.OK, activation.StatusCode);
        var activated = await ReadJsonAsync(activation);
        Assert.Equal(3, activated.GetProperty("revision").GetInt64());
        Assert.Equal(3, activated.GetProperty("activeRevision").GetInt64());
        Assert.True(activated.GetProperty("applied").GetBoolean());
        Assert.Equal("Inventory", activated.GetProperty("monitoringMode").GetString());

        // The runtime now serves the inventory world without a restart; sirens and Stop are untouched.
        var bootstrap = await GetJsonAsync(factory.CreateIngressClient(), "/api/v1/bootstrap");
        Assert.Equal(3, bootstrap.GetProperty("activeConfigurationRevision").GetInt64());
        Assert.Equal(LegacyCameraIds.ToHashSet(),
            bootstrap.GetProperty("cameras").EnumerateArray()
                .Select(camera => camera.GetProperty("id").GetString()!).ToHashSet());
        var durable = await new SqliteRevisionedConfigurationStore(DatabasePath).ReadAsync();
        Assert.Equal(SampleLegacySirens, durable.Configuration.EnabledSirens);

        // The legacy camera checkboxes are no longer an effective surface: a camera change is a named conflict.
        string[] fewer = ["sample-camera-01"];
        using var legacyWrite = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new { enabledCameras = fewer, enabledSirens = SampleLegacySirens }),
        };
        legacyWrite.Headers.TryAddWithoutValidation("If-Match", "\"3\"");
        using var refused = await admin.SendAsync(legacyWrite);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("camera-enablement-managed-by-inventory",
            await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var stop = await admin.PostAsync("/api/v1/alarm/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
    }

    [Fact]
    public async Task SetupModeActivationCreatesTheDurableRowAndConvergesToLiveOnRestart()
    {
        Directory.CreateDirectory(_dataDirectory);
        await File.WriteAllTextAsync(Path.Combine(_dataDirectory, "demo-exit.marker"), "2026-01-01T00:00:00Z\n");
        await using (var factory = CreateFactory(freshInstall: true))
        {
            using var admin = factory.CreateIngressClient("admin-1");
            var bootstrap = await GetJsonAsync(admin, "/api/v1/bootstrap");
            Assert.Equal("setup", bootstrap.GetProperty("mode").GetString());

            var empty = await GetJsonAsync(admin, "/api/v1/configuration/inventory");
            Assert.Equal(0, empty.GetProperty("revision").GetInt64());
            Assert.False(empty.GetProperty("hasInventory").GetBoolean());

            using var activation = await admin.SendAsync(InventoryPut(0, "Inventory",
                new { displayName = "Porch", displayOrder = 0, enabled = true, snapshotEntityId = "camera.porch_snap" }));
            Assert.Equal(HttpStatusCode.OK, activation.StatusCode);
            var saved = await ReadJsonAsync(activation);
            Assert.Equal(1, saved.GetProperty("revision").GetInt64());
            Assert.False(saved.GetProperty("applied").GetBoolean());

            // The setup process itself keeps serving setup until a restart composes the live host.
            var after = await GetJsonAsync(admin, "/api/v1/bootstrap");
            Assert.Equal("setup", after.GetProperty("mode").GetString());
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        await using var restarted = CreateFactory(freshInstall: true);
        using var client = restarted.CreateIngressClient();
        var live = await GetJsonAsync(client, "/api/v1/bootstrap");
        Assert.Equal("live", live.GetProperty("mode").GetString());
        Assert.Equal(1, live.GetProperty("configurationRevision").GetInt64());
        Assert.Equal(1, live.GetProperty("activeConfigurationRevision").GetInt64());
        var camera = Assert.Single(live.GetProperty("cameras").EnumerateArray());
        Assert.Equal("Porch", camera.GetProperty("name").GetString());
        Assert.True(camera.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task EveryInventoryMutationRequiresAdminAndTheBrowserCsrfPair()
    {
        await SeedSampleLegacyAsync();
        await using var factory = CreateFactory();

        using var user = factory.CreateIngressClient();
        using var userSave = await user.SendAsync(InventoryPut(1, "Legacy"));
        Assert.Equal(HttpStatusCode.Forbidden, userSave.StatusCode);
        using var userImport = await user.SendAsync(ImportPost(1));
        Assert.Equal(HttpStatusCode.Forbidden, userImport.StatusCode);

        // The installed boundary answers a missing double-submit pair with 400 before any handler runs.
        using var noCsrf = factory.CreateIngressClient("admin-1", csrf: null);
        using var save = await noCsrf.SendAsync(InventoryPut(1, "Legacy"));
        Assert.Equal(HttpStatusCode.BadRequest, save.StatusCode);
        using var import = await noCsrf.SendAsync(ImportPost(1));
        Assert.Equal(HttpStatusCode.BadRequest, import.StatusCode);
        Assert.Equal(1, (await ReadRowAsync()).Revision);
    }
}
