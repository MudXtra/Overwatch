using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Domain.Cameras;

namespace CameraSecurityDashboard.Server.Shell;

/// <summary>
/// The server's current mode and the camera catalog that mode exposes. Startup decides the initial mode from
/// durable evidence (<see cref="DashboardModeDecision"/>); the only runtime transition is the explicit demo exit,
/// which records a durable marker first so the choice survives restarts. Live is permanent for the process:
/// nothing can demote a configured install at runtime.
/// </summary>
public sealed class DashboardModeState(
    DashboardMode initialMode,
    IReadOnlyList<CameraDefinition> liveCatalog,
    IReadOnlyList<CameraDefinition> demoCatalog,
    string demoExitMarkerPath,
    Func<EffectiveCameraSnapshot?, IReadOnlyList<CameraDefinition>>? liveCatalogSource = null)
{
    private readonly object _gate = new();
    private DashboardMode _mode = initialMode;

    public DashboardMode Mode
    {
        get
        {
            lock (_gate)
            {
                return _mode;
            }
        }
    }

    /// <summary>
    /// The cameras the current mode exposes; setup exposes none until something real is configured. A live
    /// catalog source lets live mode follow the published effective snapshot without a restart; without one the
    /// startup catalog stays frozen, which is the legacy behavior.
    /// </summary>
    public IReadOnlyList<CameraDefinition> Catalog => CatalogFor(null);

    /// <summary>
    /// The catalog derived from one already-captured effective snapshot, so a response's catalog identity and
    /// its enablement fields cannot mix two revisions; null lets the live source take its own single read.
    /// </summary>
    public IReadOnlyList<CameraDefinition> CatalogFor(EffectiveCameraSnapshot? world) => Mode switch
    {
        DashboardMode.Demo => demoCatalog,
        DashboardMode.Setup => [],
        _ => liveCatalogSource?.Invoke(world) ?? liveCatalog,
    };

    public CameraDefinition? FindCamera(string cameraId) => Catalog.FirstOrDefault(camera => camera.Id == cameraId);

    /// <summary>
    /// Records the durable demo-exit marker, then moves this process to setup. The marker is written first: if it
    /// cannot be recorded the server stays in demo and reports the failure instead of pretending to have left.
    /// </summary>
    public bool TryExitDemo(DateTimeOffset occurredAt)
    {
        lock (_gate)
        {
            if (_mode != DashboardMode.Demo)
            {
                return false;
            }

            File.WriteAllText(demoExitMarkerPath, occurredAt.ToString("O") + "\n");
            _mode = DashboardMode.Setup;
            return true;
        }
    }
}

/// <summary>
/// Routes configuration reads to the store the current mode owns, so a demo exit immediately stops advertising the
/// demo cameras and demo siren. Only a demo-started process uses this type; a live process reads the durable store
/// directly and never routes.
/// </summary>
public sealed class ModeAwareConfigurationStore(
    DashboardModeState mode,
    IDashboardConfigurationStore demo,
    IDashboardConfigurationStore setup) : IDashboardConfigurationStore
{
    private IDashboardConfigurationStore Current => mode.Mode == DashboardMode.Setup ? setup : demo;

    public ValueTask<RevisionedConfiguration> ReadAsync(CancellationToken cancellationToken = default) =>
        Current.ReadAsync(cancellationToken);

    public ValueTask<ConfigurationUpdateResult> TryUpdateAsync(
        long expectedRevision,
        DashboardConfiguration configuration,
        CancellationToken cancellationToken = default) =>
        Current.TryUpdateAsync(expectedRevision, configuration, cancellationToken);

    public ValueTask<ConfigurationUpdateResult> TryCreateAsync(
        DashboardConfiguration configuration,
        CancellationToken cancellationToken = default) =>
        Current.TryCreateAsync(configuration, cancellationToken);
}
