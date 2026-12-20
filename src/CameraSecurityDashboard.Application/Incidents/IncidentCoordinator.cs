using CameraSecurityDashboard.Application.Events;
using CameraSecurityDashboard.Domain.Incidents;

namespace CameraSecurityDashboard.Application.Incidents;

public sealed class IncidentCoordinator
{
    private IncidentAggregate? _current;

    public IncidentAggregate Apply(NormalizedCameraEvent @event)
    {
        if (_current is not null &&
            _current.TryAdd(@event.CameraId, @event.Activity, @event.OccurredAt))
        {
            return _current;
        }

        _current = IncidentAggregate.Start(
            Guid.NewGuid(), @event.CameraId, @event.Activity, @event.OccurredAt);
        return _current;
    }

    public IncidentAggregate Prepare(NormalizedCameraEvent @event)
    {
        if (_current is not null &&
            _current.TryStage(@event.CameraId, @event.Activity, @event.OccurredAt, out var staged))
        {
            return staged!;
        }

        return IncidentAggregate.Start(Guid.NewGuid(), @event.CameraId, @event.Activity, @event.OccurredAt);
    }

    public void Commit(IncidentAggregate candidate) => _current = candidate;
}
