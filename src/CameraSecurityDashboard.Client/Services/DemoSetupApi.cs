using CameraSecurityDashboard.Client.State;

namespace CameraSecurityDashboard.Client.Services;

/// <summary>
/// The demo's camera manager: an in-browser sandbox of sample cameras and sample Home Assistant entities. It
/// implements only the four calls the camera manager makes and never reaches the server or Home Assistant, so a
/// demo user can add, edit and activate cameras to learn the screen without anything real being read or written.
/// Edits live in this browser tab and are gone on reload.
/// </summary>
public sealed class DemoSetupApi : IDashboardApi
{
    private static readonly DiscoveredEntity[] SampleEntities =
    [
        new("camera.demo_entrance", "Demo Entrance", "camera", true, null),
        new("camera.demo_entrance_live", "Demo Entrance (live)", "camera", true, null),
        new("camera.demo_camera_02", "Demo Camera 02", "camera", true, null),
        new("camera.demo_camera_02_live", "Demo Camera 02 (live)", "camera", true, null),
        new("camera.demo_garden", "Demo Garden", "camera", true, null),
        new("camera.demo_camera_04", "Demo Camera 04", "camera", true, null),
        new("camera.demo_side_gate", "Demo Side Gate", "camera", true, null),
        new("camera.demo_garage", "Demo Garage", "camera", false, null),
        new("binary_sensor.demo_entrance_motion", "Demo Entrance Motion", "binary_sensor", true, "motion"),
        new("binary_sensor.demo_entrance_person", "Demo Entrance Person", "binary_sensor", true, "occupancy"),
        new("binary_sensor.demo_entrance_doorbell", "Demo Entrance Doorbell", "binary_sensor", true, "occupancy"),
        new("binary_sensor.demo_camera_02_motion", "Demo Camera 02 Motion", "binary_sensor", true, "motion"),
        new("binary_sensor.demo_camera_02_vehicle", "Demo Camera 02 Vehicle", "binary_sensor", true, "occupancy"),
        new("binary_sensor.demo_garden_motion", "Demo Garden Motion", "binary_sensor", true, "motion"),
        new("binary_sensor.demo_camera_04_motion", "Demo Camera 04 Motion", "binary_sensor", true, "motion"),
    ];

    private readonly object _gate = new();
    private List<InventoryCameraView>? _cameras;
    private long _revision = 1;
    private int _nextId = 1;

    /// <summary>Seeds the sandbox from the sample cameras once; later calls keep the user's edits.</summary>
    public void EnsureSeeded(IReadOnlyList<CameraDescriptor> sampleCameras)
    {
        lock (_gate)
        {
            if (_cameras is not null)
            {
                return;
            }

            _cameras =
            [
                .. sampleCameras.Select((camera, index) => new InventoryCameraView(
                    camera.Id, camera.Name, index, camera.Enabled,
                    SnapshotFor(camera.Id), LiveFor(camera.Id), null, null, null, null)),
            ];
        }
    }

    public Task<DashboardBootstrap> GetBootstrapAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IAsyncDisposable> ConnectLiveAsync(
        Func<DashboardLiveEvent, Task> onEvent, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IDashboardMediaLease> OpenMediaAsync(string cameraId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<CameraInventoryState> GetCameraInventoryAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(State());
        }
    }

    public Task<InventorySaveResult> SaveCameraInventoryAsync(
        long revision,
        string monitoringMode,
        IReadOnlyList<InventoryCameraView> cameras,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (revision != _revision)
            {
                throw new ConfigurationRevisionConflictException();
            }

            _cameras =
            [
                .. cameras.Select(camera => camera with { Id = camera.Id ?? $"demo-camera-{_nextId++}" }),
            ];
            _revision++;
            return Task.FromResult(new InventorySaveResult(_revision, _revision, true, "Inventory", true, [.. _cameras]));
        }
    }

    public Task<InventoryImportResult> ImportLegacyCamerasAsync(long revision, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<EntityDiscoveryResult> DiscoverEntitiesAsync(
        string? role = null, string? search = null, CancellationToken cancellationToken = default)
    {
        IEnumerable<DiscoveredEntity> entities = SampleEntities;
        entities = role switch
        {
            "snapshot" or "live" => entities.Where(entity => entity.Domain == "camera"),
            "motion" or "person" or "vehicle" or "doorbell" => entities.Where(entity => entity.Domain == "binary_sensor"),
            _ => entities,
        };
        if (!string.IsNullOrWhiteSpace(search))
        {
            entities = entities.Where(entity =>
                entity.EntityId.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entity.Name.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        return Task.FromResult(new EntityDiscoveryResult([.. entities], false));
    }

    private CameraInventoryState State() =>
        new(_revision, _revision, "Inventory", true, [.. _cameras ?? []]);

    private static string SnapshotFor(string cameraId) => "camera." + cameraId.Replace('-', '_');

    private static string LiveFor(string cameraId) => cameraId is "demo-entrance" or "demo-camera-02"
        ? "camera." + cameraId.Replace('-', '_') + "_live"
        : "";
}

/// <summary>Sample incidents for the demo History page: the same shapes a live archive holds, with invented times.</summary>
public static class DemoIncidents
{
    /// <summary>Prefix of a demo snapshot id; the rest is the sample camera whose generated frame stands in.</summary>
    public const string SnapshotPrefix = "demo-camera:";

    public static IReadOnlyList<IncidentSummary> Build(DateTimeOffset now, IReadOnlyList<CameraDescriptor> cameras)
    {
        if (cameras.Count == 0)
        {
            return [];
        }

        string Camera(int index) => cameras[index % cameras.Count].Id;
        IncidentSummary Make(int seed, int minutesAgo, int minutes, string priority, string activity, int cameraIndex, int events)
        {
            var started = now.AddMinutes(-minutesAgo);
            var camera = Camera(cameraIndex);
            return new IncidentSummary(
                new Guid(seed, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1),
                started,
                minutes == 0 ? null : started.AddMinutes(minutes),
                priority,
                [camera],
                events,
                SnapshotPrefix + camera,
                [.. Enumerable.Range(0, events).Select(step => new IncidentEventSummary(camera, activity, started.AddSeconds(step * 20)))]);
        }

        return
        [
            Make(1, 12, 1, "Person", "Person", 0, 3),
            Make(2, 95, 2, "Doorbell", "Doorbell", 0, 2),
            Make(3, 190, 1, "Vehicle", "Vehicle", 1, 2),
            Make(4, 420, 3, "GenericMotion", "Motion", 2, 4),
            Make(5, 1300, 1, "Person", "Person", 3, 2),
            Make(6, 2700, 2, "GenericMotion", "Motion", 1, 3),
        ];
    }
}
