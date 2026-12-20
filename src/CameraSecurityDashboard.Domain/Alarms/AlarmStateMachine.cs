namespace CameraSecurityDashboard.Domain.Alarms;

public enum AlarmPhase
{
    Stopped,
    On,
    Break,
    Stopping,
    Unknown,
}

public readonly record struct AlarmIntent(Guid Id, DateTimeOffset ExpiresAt);

public sealed class AlarmStateMachine(TimeProvider timeProvider)
{
    private AlarmIntent? _pendingIntent;
    private DateTimeOffset? _nextTransition;

    public AlarmPhase Phase { get; private set; } = AlarmPhase.Stopped;

    public bool StopRequested { get; private set; }

    public int StopGeneration { get; private set; }

    public bool CanActivate => Phase is AlarmPhase.Stopped;

    public AlarmIntent CreateIntent()
    {
        if (!CanActivate)
        {
            throw new InvalidOperationException("Activation is unavailable while alarm state is not stopped.");
        }

        _pendingIntent = new(Guid.NewGuid(), timeProvider.GetUtcNow().AddSeconds(30));
        return _pendingIntent.Value;
    }

    public bool Confirm(AlarmIntent intent)
    {
        if (_pendingIntent is null || _pendingIntent.Value != intent || timeProvider.GetUtcNow() >= _pendingIntent.Value.ExpiresAt || !CanActivate)
        {
            return false;
        }

        _pendingIntent = null;
        Phase = AlarmPhase.On;
        StopRequested = false;
        _nextTransition = timeProvider.GetUtcNow().AddSeconds(30);
        return true;
    }

    public void Advance()
    {
        if (_nextTransition is null || timeProvider.GetUtcNow() < _nextTransition || Phase is AlarmPhase.Unknown or AlarmPhase.Stopped or AlarmPhase.Stopping)
        {
            return;
        }

        Phase = Phase is AlarmPhase.On ? AlarmPhase.Break : AlarmPhase.On;
        _nextTransition = timeProvider.GetUtcNow().AddSeconds(Phase is AlarmPhase.On ? 30 : 10);
    }

    public void CommandPathLost()
    {
        Phase = AlarmPhase.Unknown;
        _nextTransition = null;
        StopRequested = true;
    }

    public void RequestStop()
    {
        if (Phase is not AlarmPhase.Stopping)
        {
            StopGeneration++;
        }

        StopRequested = true;
        Phase = AlarmPhase.Stopping;
        _nextTransition = null;
    }

    public void ReconcileStopped()
    {
        Phase = AlarmPhase.Stopped;
        StopRequested = false;
        _pendingIntent = null;
        _nextTransition = null;
    }

    public void Restarted()
    {
        if (Phase is not AlarmPhase.Stopped)
        {
            CommandPathLost();
        }
    }

    public void RestoreInterrupted()
    {
        Phase = AlarmPhase.Unknown;
        _nextTransition = null;
        _pendingIntent = null;
        StopRequested = true;
    }
}
