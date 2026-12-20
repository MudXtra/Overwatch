using System.Text.Json;
using CameraSecurityDashboard.Application.Configuration;

namespace CameraSecurityDashboard.Application.Tests;

public sealed class CameraInventoryConfigurationTests
{
    private static readonly string[] LegacyRegistryIds =
    [
        "sample-camera-01", "sample-camera-02", "sample-camera-03", "sample-camera-04",
        "sample-camera-05", "sample-camera-06", "sample-camera-07", "sample-camera-08",
    ];

    private static InventoryCamera Camera(string id, int order = 0, bool enabled = true) =>
        new(id, "Camera " + order, order, enabled);

    private static CameraInventory Inventory(int count) =>
        new([.. Enumerable.Range(0, count).Select(index => Camera($"camera-{index}", index))]);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    public void InventoryIsStructurallyValidAtRepresentativeCounts(int count)
    {
        var inventory = Inventory(count);
        Assert.Equal(count, inventory.Cameras.Count);
        Assert.Equal(count, inventory.Cameras.Select(camera => camera.Id).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void InventoryBoundsCameraCountWithoutImposingTwelveCameraCap()
    {
        Assert.Equal(64, Inventory(64).Cameras.Count);
        Assert.ThrowsAny<ArgumentException>(() => Inventory(65));
    }

    [Fact]
    public void InventoryCollectionsAreDefensivelyCopiedAndReadOnly()
    {
        var source = new List<InventoryCamera> { Camera("sample-camera-01") };
        var inventory = new CameraInventory(source);
        source.Add(Camera("smuggled", 1));
        Assert.Single(inventory.Cameras);
        Assert.True(((ICollection<InventoryCamera>)inventory.Cameras).IsReadOnly);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bad-Id")]
    [InlineData("bad_id")]
    [InlineData("-bad")]
    [InlineData("bad-")]
    public void CameraRejectsInvalidStableIds(string id) =>
        Assert.ThrowsAny<ArgumentException>(() => Camera(id));

    [Fact]
    public void CameraRejectsOverlongStableId() =>
        Assert.ThrowsAny<ArgumentException>(() => Camera(new string('a', 65)));

    [Fact]
    public void CameraRejectsInvalidDisplayNames()
    {
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "", 0, true));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "  padded  ", 0, true));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", new string('n', 81), 0, true));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "line\nbreak", 0, true));
        Assert.Equal(new string('n', 80), new InventoryCamera("cam", new string('n', 80), 0, true).DisplayName);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10000)]
    public void CameraRejectsOutOfRangeDisplayOrder(int order) =>
        Assert.ThrowsAny<ArgumentException>(() => Camera("cam", order));

    [Fact]
    public void CameraRejectsWrongRoleDomainsAndMalformedEntityReferences()
    {
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, snapshotEntityId: "switch.not_a_camera"));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, liveEntityId: "binary_sensor.motion"));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, motionEntityId: "camera.sample"));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, personEntityId: "sensor.person"));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, vehicleEntityId: "camera.vehicle"));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, doorbellEntityId: "camera.ding"));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, snapshotEntityId: "camera."));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, snapshotEntityId: "cameranodot"));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, snapshotEntityId: "camera.two.dots"));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, snapshotEntityId: "camera.Upper"));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera("cam", "Cam", 0, true, snapshotEntityId: ""));
        Assert.ThrowsAny<ArgumentException>(() => new InventoryCamera(
            "cam", "Cam", 0, true, snapshotEntityId: "camera." + new string('a', 255)));

        var valid = new InventoryCamera(
            "cam", "Cam", 0, true,
            snapshotEntityId: "camera.sample_camera_01_snapshots",
            liveEntityId: "camera.sample_camera_01_fluent",
            motionEntityId: "binary_sensor.sample_camera_01_motion",
            personEntityId: "binary_sensor.sample_camera_01_person",
            vehicleEntityId: "binary_sensor.sample_camera_01_vehicle");
        Assert.Equal("camera.sample_camera_01_fluent", valid.LiveEntityId);
    }

    [Fact]
    public void MissingCapabilityIsValidSnapshotOnlyAndBareCamerasAreNotExcluded()
    {
        var snapshotOnly = new InventoryCamera("gate", "Gate", 0, true, snapshotEntityId: "camera.gate_snapshot");
        var bare = new InventoryCamera("offline", "Offline Spare", 1, false);
        var inventory = new CameraInventory([snapshotOnly, bare]);
        Assert.Equal(2, inventory.Cameras.Count);
        Assert.Null(inventory.Cameras[1].SnapshotEntityId);
    }

    [Fact]
    public void InventoryRejectsDuplicateCameraIds() =>
        Assert.ThrowsAny<ArgumentException>(() => new CameraInventory([Camera("same"), Camera("same", 1)]));

    [Fact]
    public void InventoryRejectsAmbiguousEventEntityOwnershipAcrossCameras()
    {
        var first = new InventoryCamera("one", "One", 0, true, motionEntityId: "binary_sensor.shared_motion");
        var second = new InventoryCamera("two", "Two", 1, true, personEntityId: "binary_sensor.shared_motion");
        Assert.ThrowsAny<ArgumentException>(() => new CameraInventory([first, second]));

        var doorbellOwner = new InventoryCamera("one", "One", 0, true, doorbellEntityId: "binary_sensor.shared_ding");
        var doorbellClaimer = new InventoryCamera("two", "Two", 1, true, motionEntityId: "binary_sensor.shared_ding");
        Assert.ThrowsAny<ArgumentException>(() => new CameraInventory([doorbellOwner, doorbellClaimer]));

        var sameCameraReuse = new InventoryCamera(
            "one", "One", 0, true,
            motionEntityId: "binary_sensor.combined",
            personEntityId: "binary_sensor.combined");
        Assert.Single(new CameraInventory([sameCameraReuse]).Cameras);
    }

    [Fact]
    public void ConfigurationCouplesSchemaVersionToInventoryFields()
    {
        Assert.ThrowsAny<ArgumentException>(() => new DashboardConfiguration([], [], cameraInventory: Inventory(0)));
        Assert.ThrowsAny<ArgumentException>(() => new DashboardConfiguration([], [], monitoringMode: CameraMonitoringMode.Legacy));
        Assert.ThrowsAny<ArgumentException>(() => new DashboardConfiguration([], [], schemaVersion: DashboardConfigurationSchema.CurrentVersion));
        Assert.ThrowsAny<ArgumentException>(() => new DashboardConfiguration([], [], schemaVersion: 4, cameraInventory: Inventory(1)));
        Assert.ThrowsAny<ArgumentException>(() => new DashboardConfiguration(
            [], [], schemaVersion: DashboardConfigurationSchema.CurrentVersion, monitoringMode: CameraMonitoringMode.Inventory));
        Assert.ThrowsAny<ArgumentException>(() => new DashboardConfiguration(
            [], [], schemaVersion: DashboardConfigurationSchema.CurrentVersion, cameraInventory: Inventory(1), monitoringMode: (CameraMonitoringMode)7));

        // Schema 2 documents stay readable, but the doorbell role is a schema 3 shape.
        var doorbellCamera = new CameraInventory([new InventoryCamera(
            "porch", "Porch", 0, true, doorbellEntityId: "binary_sensor.porch_ding")]);
        Assert.NotNull(new DashboardConfiguration([], [], DashboardConfigurationSchema.InventoryIntroducedVersion, Inventory(1)).CameraInventory);
        Assert.NotNull(new DashboardConfiguration([], [], DashboardConfigurationSchema.CurrentVersion, doorbellCamera).CameraInventory);
        Assert.ThrowsAny<ArgumentException>(() => new DashboardConfiguration(
            [], [], DashboardConfigurationSchema.InventoryIntroducedVersion, doorbellCamera));

        var explicitEmptyActivated = new DashboardConfiguration(
            [], [], DashboardConfigurationSchema.CurrentVersion, Inventory(0), CameraMonitoringMode.Inventory);
        Assert.Equal(CameraMonitoringMode.Inventory, explicitEmptyActivated.EffectiveMonitoringMode);
    }

    [Fact]
    public void EffectiveMonitoringModeStaysLegacyForDraftInventories()
    {
        var draft = new DashboardConfiguration(
            ["sample-camera-01"], [], DashboardConfigurationSchema.CurrentVersion, Inventory(8));
        Assert.Null(draft.MonitoringMode);
        Assert.Equal(CameraMonitoringMode.Legacy, draft.EffectiveMonitoringMode);
        Assert.True(draft.CarriesInventoryExtensions);
        Assert.False(new DashboardConfiguration(["sample-camera-01"], []).CarriesInventoryExtensions);
    }

    [Fact]
    public void LegacyConfigurationSerializesByteCompatiblyWithOldDocuments()
    {
        var legacy = new DashboardConfiguration(["sample-camera-01"], ["sample-camera-04", "sample-camera-08"]);
        Assert.Equal(
            """{"EnabledCameras":["sample-camera-01"],"EnabledSirens":["sample-camera-04","sample-camera-08"]}""",
            JsonSerializer.Serialize(legacy));

        var parsed = JsonSerializer.Deserialize<DashboardConfiguration>(
            """{"EnabledCameras":["sample-camera-01"],"EnabledSirens":["sample-camera-04","sample-camera-08"]}""");
        Assert.NotNull(parsed);
        Assert.Null(parsed.SchemaVersion);
        Assert.Null(parsed.CameraInventory);
        Assert.Null(parsed.MonitoringMode);
        Assert.False(parsed.CarriesInventoryExtensions);
    }

    [Fact]
    public void InventoryConfigurationRoundTripsThroughJsonWithStringMonitoringMode()
    {
        var configuration = new DashboardConfiguration(
            ["sample-camera-01"],
            ["sample-camera-04"],
            DashboardConfigurationSchema.CurrentVersion,
            new CameraInventory([
                new InventoryCamera(
                    "sample-camera-01", "Sample Camera 01", 0, true,
                    snapshotEntityId: "camera.sample_camera_01_snapshots",
                    liveEntityId: "camera.sample_camera_01_fluent",
                    motionEntityId: "binary_sensor.sample_camera_01_motion",
                    personEntityId: "binary_sensor.sample_camera_01_person",
                    vehicleEntityId: "binary_sensor.sample_camera_01_vehicle",
                    doorbellEntityId: "binary_sensor.sample_camera_01_doorbell"),
                new InventoryCamera("spare", "Spare", 1, false),
            ]),
            CameraMonitoringMode.Inventory);

        var json = JsonSerializer.Serialize(configuration);
        Assert.Contains("\"MonitoringMode\":\"Inventory\"", json, StringComparison.Ordinal);
        var parsed = JsonSerializer.Deserialize<DashboardConfiguration>(json);
        Assert.NotNull(parsed);
        Assert.Equal(DashboardConfigurationSchema.CurrentVersion, parsed.SchemaVersion);
        Assert.Equal(CameraMonitoringMode.Inventory, parsed.MonitoringMode);
        Assert.NotNull(parsed.CameraInventory);
        Assert.Equal(configuration.CameraInventory!.Cameras, parsed.CameraInventory.Cameras);
    }

    [Fact]
    public void ProjectionBuildsEightStableDefinitionsInRegistryOrder()
    {
        var draft = LegacyCameraProjection.ProjectDraft(
            ["sample-camera-01", "sample-camera-05"], new Dictionary<string, string>(StringComparer.Ordinal));
        Assert.Equal(LegacyRegistryIds, draft.Cameras.Select(camera => camera.Id).ToArray());
        Assert.Equal(Enumerable.Range(0, 8), draft.Cameras.Select(camera => camera.DisplayOrder));
        Assert.Equal("Sample Camera 01", draft.Cameras[0].DisplayName);
        Assert.Equal("Sample Camera 08", draft.Cameras[7].DisplayName);
        Assert.Equal(["sample-camera-01", "sample-camera-05"], draft.Cameras.Where(camera => camera.Enabled).Select(camera => camera.Id));
        Assert.All(draft.Cameras, camera => Assert.Null(camera.LiveEntityId));
    }

    [Fact]
    public void ProjectionAppliesOnlyValidRingOverridesAndTreatsExplicitEmptyLikeMissing()
    {
        var withOverride = LegacyCameraProjection.ProjectDraft([], new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sample-camera-02"] = "camera.sample_camera_02_live",
            ["sample-camera-04"] = "",
            ["sample-camera-06"] = "switch.not_a_camera",
            ["sample-camera-01"] = "camera.reolink_is_not_ring",
        });
        Assert.Equal(
            "camera.sample_camera_02_live",
            withOverride.Cameras.Single(camera => camera.Id == "sample-camera-02").LiveEntityId);
        Assert.Null(withOverride.Cameras.Single(camera => camera.Id == "sample-camera-04").LiveEntityId);
        Assert.Null(withOverride.Cameras.Single(camera => camera.Id == "sample-camera-06").LiveEntityId);
        Assert.Null(withOverride.Cameras.Single(camera => camera.Id == "sample-camera-01").LiveEntityId);

        var missing = LegacyCameraProjection.ProjectDraft([], new Dictionary<string, string>(StringComparer.Ordinal));
        var explicitEmpty = LegacyCameraProjection.ProjectDraft([], new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sample-camera-04"] = "",
        });
        Assert.Equal(JsonSerializer.Serialize(missing), JsonSerializer.Serialize(explicitEmpty));
    }

    [Fact]
    public void ProjectionIsIdempotent()
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal) { ["sample-camera-02"] = "camera.ring_live" };
        var first = LegacyCameraProjection.ProjectDraft(["sample-camera-01"], options);
        var second = LegacyCameraProjection.ProjectDraft(["sample-camera-01"], options);
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second));
    }

    [Fact]
    public void ImporterCreatesDraftOnceAndNeverOverwritesPersistedEdits()
    {
        var legacy = new DashboardConfiguration(["sample-camera-01"], ["sample-camera-04", "sample-camera-08"]);
        var options = new Dictionary<string, string>(StringComparer.Ordinal) { ["sample-camera-02"] = "camera.ring_live" };

        var draft = LegacyCameraImporter.CreateDraft(legacy, options);
        Assert.Equal(DashboardConfigurationSchema.CurrentVersion, draft.SchemaVersion);
        Assert.NotNull(draft.CameraInventory);
        Assert.Equal(8, draft.CameraInventory.Cameras.Count);
        Assert.Null(draft.MonitoringMode);
        Assert.Equal(legacy.EnabledCameras, draft.EnabledCameras);
        Assert.Equal(legacy.EnabledSirens, draft.EnabledSirens);

        var persistedEdit = new DashboardConfiguration(
            ["sample-camera-01"], ["sample-camera-04", "sample-camera-08"], DashboardConfigurationSchema.CurrentVersion,
            new CameraInventory([new InventoryCamera("owner-added", "Owner Added", 0, true)]));
        var reimported = LegacyCameraImporter.CreateDraft(persistedEdit, options);
        Assert.Same(persistedEdit, reimported);
        Assert.Equal("owner-added", reimported.CameraInventory!.Cameras.Single().Id);
    }

    [Fact]
    public void InMemoryLegacyUpdatePreservesExistingInventoryAndMode()
    {
        var inventory = new CameraInventory([new InventoryCamera("sample-camera-01", "Sample Camera 01", 0, true)]);
        var store = new RevisionedConfigurationStore(new DashboardConfiguration(
            ["sample-camera-01"], ["sample-camera-04"], DashboardConfigurationSchema.CurrentVersion, inventory, CameraMonitoringMode.Inventory));

        Assert.Equal(ConfigurationUpdateResult.Updated, store.TryUpdate(0, new DashboardConfiguration(["sample-camera-05"], [])));

        var current = store.Read();
        Assert.Equal(1, current.Revision);
        Assert.Equal(["sample-camera-05"], current.Configuration.EnabledCameras);
        Assert.NotNull(current.Configuration.CameraInventory);
        Assert.Equal("sample-camera-01", current.Configuration.CameraInventory.Cameras.Single().Id);
        Assert.Equal(DashboardConfigurationSchema.CurrentVersion, current.Configuration.SchemaVersion);
        Assert.Equal(CameraMonitoringMode.Inventory, current.Configuration.MonitoringMode);
    }

    [Fact]
    public void InMemoryExplicitEmptyInventoryReplacesExistingInventory()
    {
        var store = new RevisionedConfigurationStore(new DashboardConfiguration(
            ["sample-camera-01"], [], DashboardConfigurationSchema.CurrentVersion,
            new CameraInventory([new InventoryCamera("sample-camera-01", "Sample Camera 01", 0, true)])));

        Assert.Equal(ConfigurationUpdateResult.Updated, store.TryUpdate(0, new DashboardConfiguration(
            [], [], DashboardConfigurationSchema.CurrentVersion, new CameraInventory([]))));

        var current = store.Read();
        Assert.NotNull(current.Configuration.CameraInventory);
        Assert.Empty(current.Configuration.CameraInventory.Cameras);
    }
}
