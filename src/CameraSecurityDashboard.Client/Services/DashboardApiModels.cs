using CameraSecurityDashboard.Client.State;

namespace CameraSecurityDashboard.Client.Services;

public sealed record DashboardBootstrap(
    long StateSequence,
    long ConfigurationRevision,
    IReadOnlyList<CameraDescriptor> Cameras,
    DashboardHealth Health,
    AlarmPresentationState Alarm,
    DashboardIdentity Identity,
    DashboardCapabilities Capabilities,
    IReadOnlyList<IncidentSummary> RecentIncidents,
    DashboardDisplay Display)
{
    public bool HasEnabledSirens { get; init; }

    /// <summary>The server's mode: <c>live</c>, <c>demo</c> (sample cameras) or <c>setup</c> (nothing configured yet).</summary>
    public string Mode { get; init; } = "live";

    public bool IsDemo => Mode.Equals("demo", StringComparison.OrdinalIgnoreCase);

    public bool IsSetup => Mode.Equals("setup", StringComparison.OrdinalIgnoreCase);

    public bool IsAdministrator => Identity.Role.Equals("administrator", StringComparison.OrdinalIgnoreCase);

    public static DashboardBootstrap CreateFixture(long sequence = 1) => new(
        sequence,
        1,
        CameraCatalog.Default,
        new("healthy", "connected", "healthy", "healthy", "healthy"),
        new(AlarmState.Off, []),
        new("administrator-1", "administrator"),
        DashboardCapabilities.Administrator,
        [],
        DashboardDisplay.Default)
    { HasEnabledSirens = true };
}

/// <summary>The configured display name and icon id (<c>display</c> in the bootstrap).</summary>
public sealed record DashboardDisplay(string Name, string Icon)
{
    public static DashboardDisplay Default { get; } = new("Overwatch", "mdi:eye-circle");
}

public sealed record DashboardIdentity(string UserId, string Role);

public sealed record DashboardCapabilities(
    bool Monitor,
    bool ManageThisInstallation,
    bool ManageOwnPushSubscription,
    bool OperateAlarm,
    bool ManageGlobalConfiguration,
    bool ManageOtherInstallations,
    bool ViewSensitiveDiagnostics,
    bool ViewFullAudit)
{
    public static DashboardCapabilities Administrator { get; } = new(true, true, true, true, true, true, true, true);
}

public sealed record DashboardHealth(
    string Process,
    string HomeAssistant,
    string CameraSources,
    string MediaDelivery,
    string Storage);

public sealed record AlarmPresentationState(AlarmState State, IReadOnlyList<string> FailedDevices);

public sealed record AlarmIntent(
    Guid Id,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> EnabledSirens);

public enum AlarmState
{
    Off,
    Confirming,
    Active,
    Stopping,
    Unknown,
}

public enum SecurityActivityKind
{
    Motion = 1,
    Vehicle = 2,
    Person = 3,
    Doorbell = 4,
}

public sealed record DashboardLiveEvent(
    long Sequence,
    string CameraId,
    SecurityActivityKind Activity,
    DateTimeOffset OccurredAt);

public sealed record IncidentSummary(
    Guid Id,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string HighestPriority,
    IReadOnlyList<string> CameraIds,
    int EventCount,
    string? SnapshotId = null,
    IReadOnlyList<IncidentEventSummary>? Events = null);

public sealed record IncidentEventSummary(
    string CameraId,
    string Activity,
    DateTimeOffset OccurredAt);

public sealed record HistoryFilter(string? CameraId, string? Activity, DateTimeOffset? Since);

public sealed record GlobalConfiguration(
    long Revision,
    IReadOnlyList<string> EnabledCameras,
    IReadOnlyList<string> EnabledSirens);

public sealed record PushInstallation(
    Guid Id,
    string InstallationId,
    string InstallationName,
    DateTimeOffset? LastDeliveryAt,
    string? LastDeliveryResult,
    bool Expired,
    string? OwnerId = null);

public sealed record PushTestResult(string Result, DateTimeOffset LastDeliveryAt);

/// <summary>One camera row of the saved inventory; a null id marks a new camera the server has not named yet.</summary>
public sealed record InventoryCameraView(
    string? Id,
    string DisplayName,
    int DisplayOrder,
    bool Enabled,
    string? SnapshotEntityId,
    string? LiveEntityId,
    string? MotionEntityId,
    string? PersonEntityId,
    string? VehicleEntityId,
    string? DoorbellEntityId);

/// <summary>The admin camera inventory surface: saved cameras, monitoring mode and the revision guarding edits.</summary>
public sealed record CameraInventoryState(
    long Revision,
    long ActiveRevision,
    string MonitoringMode,
    bool HasInventory,
    IReadOnlyList<InventoryCameraView> Cameras)
{
    public bool InventoryModeActive => MonitoringMode.Equals("Inventory", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Server-derived legacy camera ids whose live view is a session-limited Ring stream: an imported draft
    /// camera with one of these ids and no live binding loses live view when the inventory activates.
    /// </summary>
    public IReadOnlyList<string> SessionLimitedLiveCameraIds { get; init; } = [];
}

public sealed record InventorySaveResult(
    long Revision,
    long ActiveRevision,
    bool Applied,
    string MonitoringMode,
    bool HasInventory,
    IReadOnlyList<InventoryCameraView> Cameras)
{
    /// <inheritdoc cref="CameraInventoryState.SessionLimitedLiveCameraIds"/>
    public IReadOnlyList<string> SessionLimitedLiveCameraIds { get; init; } = [];
}

public sealed record InventoryImportResult(long Revision, bool Imported, IReadOnlyList<InventoryCameraView> Cameras)
{
    /// <summary>The revision the runtime is actually serving after the import's publication.</summary>
    public long ActiveRevision { get; init; }
}

/// <summary>Bounded read-only Home Assistant entity metadata an administrator may pick references from.</summary>
public sealed record DiscoveredEntity(string EntityId, string Name, string Domain, bool Available, string? DeviceClass);

public sealed record EntityDiscoveryResult(IReadOnlyList<DiscoveredEntity> Entities, bool Truncated);
