using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Domain.Incidents;

namespace CameraSecurityDashboard.Application.Tests;

public sealed class EffectiveCameraRuntimeTests
{
    private static EffectiveCamera LegacyCamera(string id, int order, bool ring = false) => new(
        id,
        "Legacy " + id,
        order,
        Enabled: false,
        PrimaryEligible: !ring,
        IsDefaultPrimary: order == 0,
        PersistentLive: !ring,
        ring ? CameraLiveAccess.SessionLimited : CameraLiveAccess.Continuous,
        SnapshotEntityId: $"camera.{id.Replace('-', '_')}_snapshot",
        LiveEntityId: ring ? null : $"camera.{id.Replace('-', '_')}_live",
        LiveControlSwitchEntityId: ring ? $"switch.{id.Replace('-', '_')}_stream" : null,
        SnapshotBindingToken: $"camera.{id.Replace('-', '_')}_snapshot",
        new Dictionary<string, SecurityActivity>(StringComparer.Ordinal)
        {
            [$"binary_sensor.{id.Replace('-', '_')}_motion"] = SecurityActivity.GenericMotion,
        });

    private static readonly EffectiveCamera[] LegacyWorld =
    [
        LegacyCamera("sample-camera-01", 0),
        LegacyCamera("sample-camera-02", 1, ring: true),
        LegacyCamera("sample-camera-05", 2),
    ];

    private static InventoryCamera Camera(
        string id, int order, bool enabled = true, string? live = null, string? snapshot = null, string? doorbell = null) =>
        new(id, "Camera " + id, order, enabled,
            snapshotEntityId: snapshot, liveEntityId: live, doorbellEntityId: doorbell);

    private static DashboardConfiguration InventoryConfiguration(
        CameraInventory inventory, CameraMonitoringMode mode = CameraMonitoringMode.Inventory) =>
        new([], ["sample-camera-04"], DashboardConfigurationSchema.CurrentVersion, inventory, mode);

    [Fact]
    public void LegacyAndDraftConfigurationsResolveToTheLegacyWorldWithEnablementApplied()
    {
        var legacy = EffectiveCameraResolver.Resolve(
            5, 1, new DashboardConfiguration(["sample-camera-01", "sample-camera-05"], []), LegacyWorld);
        Assert.Equal(CameraMonitoringMode.Legacy, legacy.Mode);
        Assert.Equal(["sample-camera-01", "sample-camera-02", "sample-camera-05"], legacy.Cameras.Select(camera => camera.Id));
        Assert.Equal(["sample-camera-01", "sample-camera-05"], legacy.EnabledCameraIds);
        Assert.Equal("camera.sample_camera_02_snapshot", legacy.FindCamera("sample-camera-02")!.SnapshotEntityId);
        Assert.Equal(("sample-camera-01", SecurityActivity.GenericMotion), legacy.ResolveEvent("binary_sensor.sample_camera_01_motion"));

        // A draft inventory without the explicit mode stays on the legacy projection.
        var draft = EffectiveCameraResolver.Resolve(
            6, 2, InventoryConfiguration(new CameraInventory([Camera("inventory-cam", 0)]), CameraMonitoringMode.Legacy),
            LegacyWorld);
        Assert.Equal(CameraMonitoringMode.Legacy, draft.Mode);
        Assert.Null(draft.FindCamera("inventory-cam"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    public void InventoryModeResolvesStructurallyAtRepresentativeCounts(int count)
    {
        var inventory = new CameraInventory([.. Enumerable.Range(0, count)
            .Select(index => Camera($"camera-{index}", index, live: $"camera.live_{index}"))]);
        var snapshot = EffectiveCameraResolver.Resolve(3, 1, InventoryConfiguration(inventory), LegacyWorld);
        Assert.Equal(CameraMonitoringMode.Inventory, snapshot.Mode);
        Assert.Equal(count, snapshot.Cameras.Count);
        Assert.Equal(count, snapshot.EnabledCameraIds.Count);
    }

    [Fact]
    public void ExplicitEmptyInventoryResolvesToZeroCamerasNeverTheLegacyEight()
    {
        var snapshot = EffectiveCameraResolver.Resolve(9, 4, InventoryConfiguration(new CameraInventory([])), LegacyWorld);
        Assert.Empty(snapshot.Cameras);
        Assert.Empty(snapshot.EnabledCameraIds);
    }

    [Fact]
    public void InventoryCapabilitiesAreHonestAndDefaultPrimaryIsFirstEnabledContinuous()
    {
        var inventory = new CameraInventory([
            Camera("snapshot-only", 0, snapshot: "camera.gate_snapshot"),
            Camera("offline-spare", 1, enabled: false),
            Camera("porch", 2, live: "camera.porch_live", doorbell: "binary_sensor.porch_ding"),
            Camera("yard", 3, live: "camera.yard_live"),
        ]);
        var snapshot = EffectiveCameraResolver.Resolve(2, 1, InventoryConfiguration(inventory), LegacyWorld);

        var snapshotOnly = snapshot.FindCamera("snapshot-only")!;
        Assert.Equal(CameraLiveAccess.None, snapshotOnly.LiveAccess);
        Assert.False(snapshotOnly.PrimaryEligible);
        Assert.False(snapshotOnly.PersistentLive);
        Assert.Equal("camera.gate_snapshot", snapshotOnly.SnapshotBindingToken);

        var porch = snapshot.FindCamera("porch")!;
        Assert.True(porch.PrimaryEligible);
        Assert.True(porch.IsDefaultPrimary);
        Assert.False(snapshot.FindCamera("yard")!.IsDefaultPrimary);
        Assert.Equal(("porch", SecurityActivity.Doorbell), snapshot.ResolveEvent("binary_sensor.porch_ding"));
        Assert.Null(snapshot.ResolveEvent("binary_sensor.unbound"));
    }

    [Fact]
    public void PublicationActivatesCommittedRevisionAndInvalidatesOnlyChangedBindings()
    {
        var runtime = new EffectiveCameraRuntime(LegacyWorld);
        Assert.Equal(0, runtime.ActiveRevision);
        Assert.Empty(runtime.Current.EnabledCameraIds);

        var first = runtime.Publish(new(4, new DashboardConfiguration(["sample-camera-01", "sample-camera-02"], [])));
        Assert.True(first.Applied);
        Assert.True(first.SavedAndActive);
        Assert.Equal(4, runtime.ActiveRevision);
        Assert.Empty(first.InvalidatedCameraIds);
        Assert.Equal(["sample-camera-01", "sample-camera-02"], runtime.Current.EnabledCameraIds);
        var generation = runtime.Current.BindingGeneration;

        // An enablement-only change keeps every media binding, so nothing is invalidated.
        var second = runtime.Publish(new(5, new DashboardConfiguration(["sample-camera-01"], [])));
        Assert.True(second.Applied);
        Assert.Empty(second.InvalidatedCameraIds);
        Assert.Equal(generation + 1, runtime.Current.BindingGeneration);

        // Switching to an inventory world rebinds sample-camera-01, removes the others, keeps nothing unchanged.
        var inventory = new CameraInventory([Camera("sample-camera-01", 0, live: "camera.sample_camera_01_new_live")]);
        var third = runtime.Publish(new(6, InventoryConfiguration(inventory)));
        Assert.True(third.Applied);
        Assert.Equal(["sample-camera-01", "sample-camera-02", "sample-camera-05"], third.InvalidatedCameraIds.Order(StringComparer.Ordinal));

        // Re-publishing the identical inventory keeps the binding and invalidates nothing.
        var fourth = runtime.Publish(new(7, InventoryConfiguration(inventory)));
        Assert.True(fourth.Applied);
        Assert.Empty(fourth.InvalidatedCameraIds);
    }

    [Fact]
    public void FailedActivationKeepsLastGoodWorldVisibleUntilALaterPublicationSucceeds()
    {
        // A structurally broken compiled world is a composition fault and fails fast at construction.
        Assert.ThrowsAny<ArgumentException>(() =>
            new EffectiveCameraRuntime([LegacyCamera("dup", 0), LegacyCamera("dup", 1)]));

        var runtime = new EffectiveCameraRuntime(LegacyWorld);
        Assert.True(runtime.Publish(new(1, new DashboardConfiguration(["sample-camera-01"], []))).Applied);
        Assert.Null(runtime.LastFailure);

        // A committed revision whose durable row cannot be read or resolved stays saved-but-not-active: the
        // last-good world keeps serving and the failure is visible instead of being masked as success.
        runtime.RecordPublicationFailure(2, "configuration-unreadable");
        Assert.Equal((2L, "configuration-unreadable"), runtime.LastFailure);
        Assert.Equal(1, runtime.ActiveRevision);
        Assert.Equal(["sample-camera-01"], runtime.Current.EnabledCameraIds);

        // Restart convergence is modeled by the next successful publication of the committed state.
        var recovered = runtime.Publish(new(3, new DashboardConfiguration(["sample-camera-05"], [])));
        Assert.True(recovered.Applied);
        Assert.True(recovered.SavedAndActive);
        Assert.Null(runtime.LastFailure);
        Assert.Equal(3, runtime.ActiveRevision);
    }

    [Fact]
    public void LegacyWriteContractPassesThroughInLegacyModeAndGuardsInventoryEnablement()
    {
        var legacyStored = new DashboardConfiguration(["sample-camera-01"], ["sample-camera-04"]);
        var candidate = new DashboardConfiguration(["sample-camera-05"], ["sample-camera-04", "sample-camera-08"]);
        var passthrough = LegacyConfigurationWriteContract.Resolve(legacyStored, candidate);
        Assert.Equal(LegacyWriteDisposition.Accepted, passthrough.Disposition);
        Assert.Same(candidate, passthrough.Resolved);

        var inventory = new CameraInventory([
            Camera("porch", 0, live: "camera.porch_live"),
            Camera("gate", 1, enabled: false, snapshot: "camera.gate_snapshot"),
        ]);
        var stored = new DashboardConfiguration(
            ["sample-camera-01"], ["sample-camera-04"], DashboardConfigurationSchema.CurrentVersion, inventory, CameraMonitoringMode.Inventory);

        // Changing camera enablement through the legacy list is a named rejection, never a silent no-op success.
        var cameraChange = LegacyConfigurationWriteContract.Resolve(
            stored, new DashboardConfiguration(["porch", "gate"], ["sample-camera-04"]));
        Assert.Equal(LegacyWriteDisposition.CameraEnablementManagedByInventory, cameraChange.Disposition);
        Assert.Null(cameraChange.Resolved);

        // A siren-only write echoes the effective camera set and updates sirens while preserving everything else.
        var sirenOnly = LegacyConfigurationWriteContract.Resolve(
            stored, new DashboardConfiguration(["porch"], ["sample-camera-04", "sample-camera-08"]));
        Assert.Equal(LegacyWriteDisposition.Accepted, sirenOnly.Disposition);
        Assert.Equal(["sample-camera-04", "sample-camera-08"], sirenOnly.Resolved!.EnabledSirens);
        Assert.Equal(["sample-camera-01"], sirenOnly.Resolved.EnabledCameras);
        Assert.Same(stored.CameraInventory, sirenOnly.Resolved.CameraInventory);
        Assert.Equal(CameraMonitoringMode.Inventory, sirenOnly.Resolved.MonitoringMode);

        Assert.ThrowsAny<ArgumentException>(() => LegacyConfigurationWriteContract.Resolve(
            stored, new DashboardConfiguration([], [], DashboardConfigurationSchema.CurrentVersion, inventory)));
    }

    [Fact]
    public void SnapshotCollectionsAreDefensiveAndEventOwnershipIsGuarded()
    {
        var source = new List<EffectiveCamera> { LegacyCamera("sample-camera-01", 0) };
        var snapshot = new EffectiveCameraSnapshot(1, 1, CameraMonitoringMode.Legacy, source);
        source.Add(LegacyCamera("smuggled", 1));
        Assert.Single(snapshot.Cameras);

        Assert.ThrowsAny<ArgumentException>(() => new EffectiveCameraSnapshot(
            1, 1, CameraMonitoringMode.Legacy, [LegacyCamera("same", 0), LegacyCamera("same", 1)]));

        var claimA = LegacyCamera("one", 0);
        var claimB = LegacyCamera("two", 1) with
        {
            EventBindings = new Dictionary<string, SecurityActivity>(StringComparer.Ordinal)
            {
                ["binary_sensor.one_motion"] = SecurityActivity.Person,
            },
        };
        Assert.ThrowsAny<ArgumentException>(() => new EffectiveCameraSnapshot(
            1, 1, CameraMonitoringMode.Legacy, [claimA, claimB]));
    }
}
