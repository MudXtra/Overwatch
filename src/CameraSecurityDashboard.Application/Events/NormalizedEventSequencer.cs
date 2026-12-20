using CameraSecurityDashboard.Domain.Incidents;

namespace CameraSecurityDashboard.Application.Events;

public sealed record NormalizedCameraEvent(
    long Sequence,
    string CameraId,
    SecurityActivity Activity,
    DateTimeOffset OccurredAt);

public enum SequenceResult
{
    Accepted,
    Duplicate,
    Gap,
}

public sealed class NormalizedEventSequencer
{
    private readonly int _capacity;
    private readonly List<NormalizedCameraEvent> _events = [];
    private readonly HashSet<long> _seen = [];
    private long _highestContiguous;
    private bool _requiresResync;

    public NormalizedEventSequencer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    public IReadOnlyList<NormalizedCameraEvent> Events => _events;

    public long HighestSequence => _highestContiguous;

    public bool RequiresResync => _requiresResync;

    public SequenceResult Evaluate(NormalizedCameraEvent @event)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(@event.Sequence, 1);
        if (@event.Sequence <= _highestContiguous || _seen.Contains(@event.Sequence))
        {
            return SequenceResult.Duplicate;
        }

        if (_requiresResync || @event.Sequence != _highestContiguous + 1)
        {
            return SequenceResult.Gap;
        }

        return SequenceResult.Accepted;
    }

    public SequenceResult Accept(NormalizedCameraEvent @event)
    {
        var result = Evaluate(@event);
        if (result is SequenceResult.Gap)
        {
            _requiresResync = true;
            return result;
        }
        if (result is not SequenceResult.Accepted)
        {
            return result;
        }

        _seen.Add(@event.Sequence);
        _events.Add(@event);
        _highestContiguous = @event.Sequence;
        while (_events.Count > _capacity)
        {
            _seen.Remove(_events[0].Sequence);
            _events.RemoveAt(0);
        }

        return result;
    }

    public void Resync(IEnumerable<NormalizedCameraEvent> authoritativeEvents, long currentSequence)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(currentSequence, 0);
        _events.Clear();
        _seen.Clear();
        foreach (var @event in authoritativeEvents.OrderBy(@event => @event.Sequence).TakeLast(_capacity))
        {
            if (@event.Sequence <= currentSequence)
            {
                _events.Add(@event);
                _seen.Add(@event.Sequence);
            }
        }

        _highestContiguous = currentSequence;
        _requiresResync = false;
    }
}
