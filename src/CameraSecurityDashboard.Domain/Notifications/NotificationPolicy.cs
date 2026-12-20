using CameraSecurityDashboard.Domain.Incidents;

namespace CameraSecurityDashboard.Domain.Notifications;

public static class NotificationPolicy
{
    public static bool ShouldPush(SecurityActivity activity) => activity is not SecurityActivity.GenericMotion;
}

public sealed record IncidentNotificationDecision(string Tag, SecurityActivity Activity, bool ReplacesExisting);

public sealed class IncidentNotificationEpisode(Guid incidentId)
{
    private SecurityActivity? _highestSent;

    public IncidentNotificationDecision? Observe(SecurityActivity activity)
    {
        if (!NotificationPolicy.ShouldPush(activity))
        {
            return null;
        }

        var replaces = _highestSent is not null;
        if (_highestSent is not null && Priority(activity) <= Priority(_highestSent.Value))
        {
            return null;
        }

        _highestSent = activity;
        return new($"incident:{incidentId:N}", activity, replaces);
    }

    private static int Priority(SecurityActivity activity) => activity switch
    {
        SecurityActivity.Doorbell => 3,
        SecurityActivity.Person => 2,
        SecurityActivity.Vehicle => 1,
        _ => 0,
    };
}

public sealed class FailureEpisode(string key, DateTimeOffset startedAt, bool immediate)
{
    private DateTimeOffset? _lastNotifiedAt;
    private bool _recovered;

    public string Key { get; } = !string.IsNullOrWhiteSpace(key) ? key : throw new ArgumentException("A failure key is required.", nameof(key));

    public bool ShouldNotify(DateTimeOffset now)
    {
        if (_recovered || (!immediate && now - startedAt < TimeSpan.FromMinutes(2)))
        {
            return false;
        }

        return _lastNotifiedAt is null || now - _lastNotifiedAt.Value >= TimeSpan.FromMinutes(30);
    }

    public void MarkNotified(DateTimeOffset at) => _lastNotifiedAt = at;

    public bool TryRecover()
    {
        if (_recovered)
        {
            return false;
        }

        _recovered = true;
        return _lastNotifiedAt is not null;
    }
}
