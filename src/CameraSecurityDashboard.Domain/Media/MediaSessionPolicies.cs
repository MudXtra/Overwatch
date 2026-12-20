namespace CameraSecurityDashboard.Domain.Media;

public enum MediaDeliveryKind
{
    LowLatency,
    Hls,
    Snapshot,
}

public static class MediaDeliveryPolicy
{
    public static MediaDeliveryKind Select(bool lowLatencyAvailable, bool hlsAvailable) =>
        lowLatencyAvailable ? MediaDeliveryKind.LowLatency : hlsAvailable ? MediaDeliveryKind.Hls : MediaDeliveryKind.Snapshot;
}

public enum RingSessionPhase
{
    Idle,
    Live,
    Reconnecting,
    Exhausted,
}

public sealed class RingSessionStateMachine(TimeProvider timeProvider)
{
    private DateTimeOffset? _expiresAt;

    public RingSessionPhase Phase { get; private set; } = RingSessionPhase.Idle;

    public int RestartAttempts { get; private set; }

    public void Start(TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        Phase = RingSessionPhase.Live;
        _expiresAt = timeProvider.GetUtcNow().Add(lifetime);
        RestartAttempts = 0;
    }

    public bool ObserveActivity()
    {
        if (Phase is RingSessionPhase.Live && _expiresAt > timeProvider.GetUtcNow())
        {
            return false;
        }

        if (RestartAttempts >= 1)
        {
            Phase = RingSessionPhase.Exhausted;
            return false;
        }

        RestartAttempts++;
        Phase = RingSessionPhase.Reconnecting;
        return true;
    }

    public bool ObserveFailure()
    {
        if (RestartAttempts >= 1)
        {
            Phase = RingSessionPhase.Exhausted;
            return false;
        }

        RestartAttempts++;
        Phase = RingSessionPhase.Reconnecting;
        return true;
    }

    public void Restarted(TimeSpan lifetime)
    {
        if (Phase is not RingSessionPhase.Reconnecting)
        {
            throw new InvalidOperationException("A Ring session can restart only after controlled reconnect begins.");
        }

        Phase = RingSessionPhase.Live;
        _expiresAt = timeProvider.GetUtcNow().Add(lifetime);
    }

    public void End()
    {
        Phase = RingSessionPhase.Idle;
        _expiresAt = null;
    }
}
