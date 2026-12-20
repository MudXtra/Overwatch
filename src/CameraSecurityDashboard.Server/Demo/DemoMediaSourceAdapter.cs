using CameraSecurityDashboard.Domain.Media;
using CameraSecurityDashboard.Server.Media;
using CameraSecurityDashboard.Server.Shell;

namespace CameraSecurityDashboard.Server.Demo;

/// <summary>
/// The media source a demo- or setup-started server uses: generated snapshots for cameras in the current catalog,
/// nothing for anything else. After a demo exit the catalog is empty, so sessions created in demo stop resolving
/// media instead of continuing to serve sample frames.
/// </summary>
public sealed class DemoMediaSourceAdapter(DashboardModeState mode, DemoMediaTransport transport) : IMediaSourceAdapter
{
    public async ValueTask<MediaPayload?> FetchAsync(string cameraId, CancellationToken cancellationToken)
    {
        if (mode.FindCamera(cameraId) is null)
        {
            return null;
        }

        var payload = await transport.FetchSnapshotAsync(cameraId, cancellationToken);
        return payload is null
            ? null
            : new(payload.Content, payload.ContentType, MediaDeliveryKind.Snapshot,
                HeartbeatAt: null, SnapshotAt: payload.ObservedAt, SourceKnown: true);
    }
}
