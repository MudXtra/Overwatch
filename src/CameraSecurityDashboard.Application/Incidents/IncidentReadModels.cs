using CameraSecurityDashboard.Domain.Incidents;

namespace CameraSecurityDashboard.Application.Incidents;

public sealed record IncidentEventProjection(
    string CameraId,
    SecurityActivity Activity,
    DateTimeOffset OccurredAt);

public sealed record IncidentProjection(
    Guid Id,
    DateTimeOffset StartedAt,
    DateTimeOffset LastEventAt,
    SecurityActivity HighestPriority,
    IReadOnlyList<string> CameraIds,
    IReadOnlyList<IncidentEventProjection> Events,
    int DroppedEventCount = 0,
    IReadOnlyList<string>? SnapshotIds = null)
{
    public static IncidentProjection FromAggregate(IncidentAggregate incident)
    {
        var events = incident.Events
            .Select(@event => new IncidentEventProjection(@event.CameraId, @event.Activity, @event.OccurredAt))
            .ToArray();
        return new(
            incident.Id,
            incident.StartedAt,
            incident.LastEventAt,
            incident.HighestPriority,
            incident.CameraIds.Order(StringComparer.Ordinal).ToArray(),
            events,
            incident.DroppedEventCount);
    }
}

public sealed record IncidentQuery(
    DateTimeOffset Now,
    int Page,
    int PageSize,
    string? CameraId = null,
    SecurityActivity? Activity = null);

public interface IIncidentReadStore
{
    ValueTask SaveAsync(IncidentProjection incident, CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<IncidentProjection>> QueryAsync(
        IncidentQuery query,
        CancellationToken cancellationToken = default);

    ValueTask<IncidentProjection?> GetAsync(Guid id, CancellationToken cancellationToken = default);
}

public sealed class InMemoryIncidentReadStore(int capacity) : IIncidentReadStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, IncidentProjection> _incidents = [];

    public ValueTask SaveAsync(IncidentProjection incident, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _incidents[incident.Id] = incident;
            foreach (var stale in _incidents.Values
                         .OrderByDescending(candidate => candidate.LastEventAt)
                         .Skip(capacity)
                         .Select(candidate => candidate.Id)
                         .ToArray())
            {
                _incidents.Remove(stale);
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<IncidentProjection>> QueryAsync(
        IncidentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Page, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.PageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.PageSize, 100);
        lock (_gate)
        {
            IReadOnlyList<IncidentProjection> result = _incidents.Values
                .Where(incident => incident.LastEventAt >= query.Now.AddDays(-7))
                .Where(incident => query.CameraId is null || incident.CameraIds.Contains(query.CameraId, StringComparer.Ordinal))
                .Where(incident => query.Activity is null || incident.Events.Any(@event => @event.Activity == query.Activity))
                .OrderByDescending(incident => incident.LastEventAt)
                .Skip(checked(query.Page * query.PageSize))
                .Take(query.PageSize)
                .ToArray();
            return ValueTask.FromResult(result);
        }
    }

    public ValueTask<IncidentProjection?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_incidents.GetValueOrDefault(id));
        }
    }
}
