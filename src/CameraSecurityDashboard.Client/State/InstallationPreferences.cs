namespace CameraSecurityDashboard.Client.State;

public sealed record InstallationPreferences(
    int Version,
    string InstallationId,
    string InstallationName,
    IReadOnlyList<string> CameraOrder,
    string PreferredPrimaryCameraId,
    string? PinnedCameraId,
    IReadOnlyDictionary<string, CameraDisplayMode> DisplayModes,
    bool AudioEnabled,
    bool NotificationPreviewsEnabled,
    string LastOpenView)
{
    public const int CurrentVersion = 1;

    public static InstallationPreferences CreateDefault(string installationId) => new(
        CurrentVersion,
        installationId,
        "This App",
        CameraCatalog.Default.Select(camera => camera.Id).ToArray(),
        "sample-camera-01",
        null,
        CameraCatalog.Default.ToDictionary(
            camera => camera.Id,
            camera => camera.Id == "sample-camera-01" ? CameraDisplayMode.Live : CameraDisplayMode.Snapshot),
        false,
        false,
        "monitor");

    public InstallationPreferences WithPreferredPrimary(
        string cameraId,
        IReadOnlyList<CameraDescriptor> cameras)
    {
        var camera = cameras.SingleOrDefault(candidate => candidate.Id == cameraId);
        if (camera is null || !camera.PrimaryEligible || camera.Provider is CameraProvider.Ring)
        {
            throw new ArgumentException("Only a primary-eligible Reolink camera can be saved as primary.", nameof(cameraId));
        }

        return this with { PreferredPrimaryCameraId = cameraId };
    }

    public InstallationPreferences WithCameraOrder(IReadOnlyList<string> order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.Count != CameraOrder.Count || order.Distinct(StringComparer.Ordinal).Count() != order.Count ||
            !order.Order(StringComparer.Ordinal).SequenceEqual(CameraOrder.Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            throw new ArgumentException("Camera order must contain each known camera exactly once.", nameof(order));
        }

        return this with { CameraOrder = order.ToArray() };
    }

    public ReconciledPreferences Reconcile(IReadOnlyList<CameraDescriptor> cameras)
    {
        var byId = cameras.ToDictionary(camera => camera.Id, StringComparer.Ordinal);
        var active = CameraOrder
            .Where(id => byId.TryGetValue(id, out var camera) && camera.Enabled)
            .Concat(cameras.Where(camera => camera.Enabled && !CameraOrder.Contains(camera.Id, StringComparer.Ordinal)).Select(camera => camera.Id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Ring cameras cannot hold the primary surface; every other provider (Reolink, and the demo samples) can.
        var preferredAvailable = byId.TryGetValue(PreferredPrimaryCameraId, out var preferred) &&
            preferred.Enabled && preferred.Healthy && preferred.PrimaryEligible && preferred.Provider is not CameraProvider.Ring;
        var activePrimary = preferredAvailable
            ? PreferredPrimaryCameraId
            : active.Select(id => byId[id]).FirstOrDefault(camera => camera.Healthy && camera.PrimaryEligible && camera.Provider is not CameraProvider.Ring)?.Id;
        var pinAvailable = PinnedCameraId is not null && byId.TryGetValue(PinnedCameraId, out var pinned) && pinned.Enabled;

        return new(
            active,
            activePrimary,
            preferredAvailable ? null : PreferredPrimaryCameraId,
            pinAvailable ? PinnedCameraId : null,
            PinnedCameraId is not null && !pinAvailable ? PinnedCameraId : null);
    }
}

public sealed record ReconciledPreferences(
    IReadOnlyList<string> ActiveCameraOrder,
    string? ActivePrimaryCameraId,
    string? DormantPreferredPrimaryCameraId,
    string? ActivePinCameraId,
    string? SuspendedPinCameraId);

public enum CameraDisplayMode
{
    Live,
    Snapshot,
}
