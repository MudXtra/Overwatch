using CameraSecurityDashboard.Domain.Cameras;

namespace CameraSecurityDashboard.Server.Demo;

/// <summary>
/// The sample cameras a fresh, unconfigured install shows. Their media is generated locally
/// (<see cref="DemoMediaTransport"/>), so no Home Assistant entity, network source or bundled third-party
/// footage is involved.
/// </summary>
public static class DemoCameraCatalog
{
    public static IReadOnlyList<CameraDefinition> Cameras { get; } =
    [
        new("demo-entrance", CameraProvider.Demo, PrimaryEligible: true, IsDefaultPrimary: true, PersistentLive: false, Name: "Demo Entrance"),
        new("demo-camera-02", CameraProvider.Demo, PrimaryEligible: true, IsDefaultPrimary: false, PersistentLive: false, Name: "Demo Camera 02"),
        new("demo-garden", CameraProvider.Demo, PrimaryEligible: true, IsDefaultPrimary: false, PersistentLive: false, Name: "Demo Garden"),
        new("demo-camera-04", CameraProvider.Demo, PrimaryEligible: true, IsDefaultPrimary: false, PersistentLive: false, Name: "Demo Camera 04"),
    ];
}
