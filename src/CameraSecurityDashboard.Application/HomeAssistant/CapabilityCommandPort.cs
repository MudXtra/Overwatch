using CameraSecurityDashboard.Domain.Cameras;

namespace CameraSecurityDashboard.Application.HomeAssistant;

public enum CameraCommand
{
    Snapshot,
    StartLive,
    StopLive,
    SirenOn,
    SirenOff,
}

public interface IHomeAssistantCommandTransport
{
    ValueTask<bool> SendAsync(string entityId, CameraCommand command, CancellationToken cancellationToken);
}

public sealed class CapabilityCommandPort
{
    private readonly IReadOnlyDictionary<(string CameraId, string EntityId), CameraCommand[]> _allowlist;
    private readonly IHomeAssistantCommandTransport _transport;

    public CapabilityCommandPort(
        IHomeAssistantCommandTransport transport,
        IReadOnlyDictionary<(string CameraId, string EntityId), CameraCommand[]> allowlist)
    {
        _transport = transport;
        _allowlist = allowlist;
    }

    public ValueTask<bool> SendAsync(string cameraId, string entityId, CameraCommand command, CancellationToken cancellationToken = default)
    {
        if (!CameraRegistry.Contains(cameraId) ||
            !_allowlist.TryGetValue((cameraId, entityId), out var commands) ||
            !commands.Contains(command))
        {
            throw new InvalidOperationException("The requested Home Assistant command is not capability-allowlisted.");
        }

        return _transport.SendAsync(entityId, command, cancellationToken);
    }
}
