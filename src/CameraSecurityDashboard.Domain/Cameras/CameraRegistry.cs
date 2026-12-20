namespace CameraSecurityDashboard.Domain.Cameras;

public enum CameraProvider
{
    Reolink,
    Ring,
    Demo,

    /// <summary>An inventory-configured camera addressed purely by Home Assistant entity references.</summary>
    Generic,
}

public sealed record CameraDefinition(
    string Id,
    CameraProvider Provider,
    bool PrimaryEligible,
    bool IsDefaultPrimary,
    bool PersistentLive,
    string? Name = null);

public static class CameraRegistry
{
    private static readonly CameraDefinition[] Defaults =
    [
        new("sample-camera-01", CameraProvider.Reolink, true, true, true),
        new("sample-camera-02", CameraProvider.Ring, false, false, false),
        new("sample-camera-03", CameraProvider.Reolink, true, false, true),
        new("sample-camera-04", CameraProvider.Ring, false, false, false),
        new("sample-camera-05", CameraProvider.Reolink, true, false, true),
        new("sample-camera-06", CameraProvider.Ring, false, false, false),
        new("sample-camera-07", CameraProvider.Reolink, true, false, true),
        new("sample-camera-08", CameraProvider.Ring, false, false, false),
    ];

    private static IReadOnlyList<CameraDefinition> _configured = Defaults;

    /// <summary>Startup-only: seed from configuration data; falls back to the shipped default set.</summary>
    public static void ConfigureFromData(IReadOnlyList<CameraDefinition>? cameras)
    {
        if (cameras is { Count: > 0 }) _configured = cameras;
    }

    public static IReadOnlyList<CameraDefinition> CreateDefault() => [.. _configured];

    public static bool Contains(string cameraId) => _configured.Any(camera => camera.Id == cameraId);
}
