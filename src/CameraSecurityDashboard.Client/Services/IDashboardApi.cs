namespace CameraSecurityDashboard.Client.Services;

public interface IDashboardApi
{
    Task<DashboardBootstrap> GetBootstrapAsync(CancellationToken cancellationToken = default);

    Task<IAsyncDisposable> ConnectLiveAsync(
        Func<DashboardLiveEvent, Task> onEvent,
        CancellationToken cancellationToken = default);

    Task<IDashboardMediaLease> OpenMediaAsync(
        string cameraId,
        CancellationToken cancellationToken = default);

    Task<bool> ActivateMediaAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(false);

    Task<DateTimeOffset?> RenewMediaAsync(string path, CancellationToken cancellationToken = default) =>
        Task.FromResult<DateTimeOffset?>(null);

    Task<DateTimeOffset?> RestartMediaAsync(string path, CancellationToken cancellationToken = default) =>
        Task.FromResult<DateTimeOffset?>(null);

    Task<IReadOnlyList<IncidentSummary>> GetIncidentsAsync(
        int page,
        int pageSize,
        string? cameraId = null,
        string? activity = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<IncidentSummary>>([]);

    /// <summary>Leaves demo mode (administrators only); true when the server moved to setup.</summary>
    Task<bool> ExitDemoAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    Task<AlarmIntent> CreateAlarmIntentAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<AlarmState> ConfirmAlarmAsync(Guid intentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<AlarmState> StopAlarmAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<GlobalConfiguration> GetConfigurationAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<GlobalConfiguration> UpdateConfigurationAsync(
        GlobalConfiguration configuration,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<IReadOnlyList<PushInstallation>> GetPushInstallationsAsync(
        bool allInstallations,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<PushInstallation>>([]);

    Task<PushInstallation> EnrollPushAsync(
        string installationName,
        string endpoint,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<PushTestResult> TestPushAsync(Guid id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task RevokePushAsync(Guid id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>The saved camera inventory and monitoring mode (administrators only).</summary>
    Task<CameraInventoryState> GetCameraInventoryAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Saves the camera inventory at <paramref name="revision"/>; Inventory mode is the explicit opt-in.</summary>
    Task<InventorySaveResult> SaveCameraInventoryAsync(
        long revision,
        string monitoringMode,
        IReadOnlyList<InventoryCameraView> cameras,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Imports the current legacy cameras as an editable draft without activating monitoring.</summary>
    Task<InventoryImportResult> ImportLegacyCamerasAsync(long revision, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Explicit, read-only Home Assistant entity metadata refresh for the role pickers.</summary>
    Task<EntityDiscoveryResult> DiscoverEntitiesAsync(
        string? role = null,
        string? search = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public interface IDashboardMediaLease : IAsyncDisposable
{
    string Path { get; }

    DateTimeOffset ExpiresAt { get; }
}
