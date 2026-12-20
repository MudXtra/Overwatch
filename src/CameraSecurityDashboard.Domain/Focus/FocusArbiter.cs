namespace CameraSecurityDashboard.Domain.Focus;

public enum FocusReason
{
    Preferred = 0,
    GenericMotion = 1,
    Vehicle = 2,
    Person = 3,
    Doorbell = 4,
    ManualPin = 5,
}

public sealed record FocusSelection(string CameraId, FocusReason Reason, DateTimeOffset SelectedAt);

public sealed class FocusArbiter(TimeProvider timeProvider)
{
    private static readonly TimeSpan MinimumHold = TimeSpan.FromSeconds(10);

    public FocusSelection Current { get; private set; } = new("sample-camera-01", FocusReason.Preferred, timeProvider.GetUtcNow());

    public bool TryFocus(string cameraId, FocusReason reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cameraId);
        if (Current.Reason is FocusReason.ManualPin)
        {
            return false;
        }

        var now = timeProvider.GetUtcNow();
        if (reason < Current.Reason)
        {
            return false;
        }

        var holdActive = now - Current.SelectedAt < MinimumHold;
        if (holdActive && reason <= Current.Reason)
        {
            return false;
        }

        Current = new(cameraId, reason, now);
        return true;
    }

    public void Pin(string cameraId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cameraId);
        Current = new(cameraId, FocusReason.ManualPin, timeProvider.GetUtcNow());
    }

    public void Unpin() => Current = Current with { Reason = FocusReason.Preferred, SelectedAt = timeProvider.GetUtcNow() };
}
