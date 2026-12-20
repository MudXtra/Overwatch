namespace CameraSecurityDashboard.Server.Setup;

/// <summary>
/// One submitted camera row, untrusted: every field is validated into an
/// <see cref="CameraSecurityDashboard.Application.Configuration.InventoryCamera"/> before anything is stored.
/// A null id is a new camera whose identity the server assigns; a supplied id must already exist.
/// </summary>
public sealed record InventorySaveCandidate(
    string? Id,
    string? DisplayName,
    int DisplayOrder,
    bool Enabled,
    string? SnapshotEntityId,
    string? LiveEntityId,
    string? MotionEntityId,
    string? PersonEntityId,
    string? VehicleEntityId,
    string? DoorbellEntityId);

/// <summary>The admin inventory save body; Inventory monitoring mode is the explicit opt-in.</summary>
public sealed record InventorySaveRequest(string? MonitoringMode, IReadOnlyList<InventorySaveCandidate?>? Cameras);
