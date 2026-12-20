namespace CameraSecurityDashboard.Client.State;

public sealed record CameraDescriptor(
    string Id,
    string Name,
    CameraProvider Provider,
    bool PersistentLive,
    bool PrimaryEligible,
    bool Enabled = true,
    bool Healthy = true);

public enum CameraProvider
{
    Reolink,
    Ring,
    Demo,

    /// <summary>An inventory-configured camera addressed purely by Home Assistant entity references.</summary>
    Generic,
}

public static class CameraCatalog
{
    public static IReadOnlyList<CameraDescriptor> Default { get; private set; } =
    [
        new("sample-camera-01", "Sample Camera 01", CameraProvider.Reolink, true, true),
        new("sample-camera-02", "Sample Camera 02", CameraProvider.Ring, false, false),
        new("sample-camera-03", "Sample Camera 03", CameraProvider.Reolink, true, true),
        new("sample-camera-04", "Sample Camera 04", CameraProvider.Ring, false, false),
        new("sample-camera-05", "Sample Camera 05", CameraProvider.Reolink, true, true),
        new("sample-camera-06", "Sample Camera 06", CameraProvider.Ring, false, false),
        new("sample-camera-07", "Sample Camera 07", CameraProvider.Reolink, true, true),
        new("sample-camera-08", "Sample Camera 08", CameraProvider.Ring, false, false),
    ];
}
