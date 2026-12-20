namespace CameraSecurityDashboard.Domain.Incidents;

public enum SecurityActivity
{
    Doorbell,
    Person,
    Vehicle,
    GenericMotion,
}

public enum IncidentLifecycle
{
    Active,
    Continuation,
    Closed,
}

public sealed record IncidentEvent(string CameraId, SecurityActivity Activity, DateTimeOffset OccurredAt);

public sealed class IncidentAggregate
{
    private const int EventCapacity = 256;
    private readonly List<IncidentEvent> _events = [];
    private readonly HashSet<string> _cameraIds = new(StringComparer.Ordinal);

    private IncidentAggregate(Guid id, IncidentEvent first)
    {
        Id = id;
        _events.Add(first);
        _cameraIds.Add(first.CameraId);
        StartedAt = first.OccurredAt;
        LastEventAt = first.OccurredAt;
        HighestPriority = first.Activity;
    }

    private IncidentAggregate(IncidentAggregate source)
    {
        Id = source.Id;
        _events.AddRange(source._events);
        _cameraIds.UnionWith(source._cameraIds);
        StartedAt = source.StartedAt;
        LastEventAt = source.LastEventAt;
        HighestPriority = source.HighestPriority;
        DroppedEventCount = source.DroppedEventCount;
    }

    public Guid Id { get; }

    public IReadOnlyList<IncidentEvent> Events => _events;

    public DateTimeOffset StartedAt { get; }

    public DateTimeOffset LastEventAt { get; private set; }

    public SecurityActivity HighestPriority { get; private set; }

    public IReadOnlyCollection<string> CameraIds => _cameraIds;

    public int DroppedEventCount { get; private set; }

    public static IncidentAggregate Start(Guid id, string cameraId, SecurityActivity activity, DateTimeOffset occurredAt)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        EnsureUtc(occurredAt);
        return new(id, new(cameraId, activity, occurredAt));
    }

    public bool TryAdd(string cameraId, SecurityActivity activity, DateTimeOffset occurredAt)
    {
        EnsureUtc(occurredAt);
        if (!IncidentRelationPolicy.IsRelated(LastEventAt, occurredAt))
        {
            return false;
        }

        _events.Add(new(cameraId, activity, occurredAt));
        _cameraIds.Add(cameraId);
        LastEventAt = occurredAt;
        HighestPriority = (SecurityActivity)Math.Min((int)HighestPriority, (int)activity);
        if (_events.Count > EventCapacity)
        {
            _events.RemoveAt(0);
            DroppedEventCount++;
        }
        return true;
    }

    public bool TryStage(
        string cameraId,
        SecurityActivity activity,
        DateTimeOffset occurredAt,
        out IncidentAggregate? staged)
    {
        var candidate = new IncidentAggregate(this);
        if (!candidate.TryAdd(cameraId, activity, occurredAt))
        {
            staged = null;
            return false;
        }

        staged = candidate;
        return true;
    }

    public IncidentLifecycle GetLifecycle(DateTimeOffset now)
    {
        EnsureUtc(now);
        var quiet = now - LastEventAt;
        return quiet < TimeSpan.FromSeconds(60)
            ? IncidentLifecycle.Active
            : quiet <= TimeSpan.FromMinutes(2)
                ? IncidentLifecycle.Continuation
                : IncidentLifecycle.Closed;
    }

    private static void EnsureUtc(DateTimeOffset value)
    {
        if (value.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Incident timestamps must be UTC.");
        }
    }
}

public static class IncidentRelationPolicy
{
    public static bool IsRelated(DateTimeOffset previous, DateTimeOffset current) =>
        current >= previous && current - previous <= TimeSpan.FromMinutes(2);
}
