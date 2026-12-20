namespace CameraSecurityDashboard.Domain.Media;

public enum MediaState
{
    Live,
    Snapshot,
    Reconnecting,
    Offline,
    Unknown,
}

public static class MediaTruth
{
    private static readonly TimeSpan LiveHeartbeatAge = TimeSpan.FromSeconds(10);

    public static MediaState Evaluate(
        DateTimeOffset now,
        DateTimeOffset? lastHeartbeat,
        DateTimeOffset? snapshotAt,
        bool sourceKnown)
    {
        if (!sourceKnown)
        {
            return MediaState.Unknown;
        }

        if (lastHeartbeat > now || snapshotAt > now)
        {
            return MediaState.Unknown;
        }

        if (lastHeartbeat is not null && now - lastHeartbeat.Value <= LiveHeartbeatAge)
        {
            return MediaState.Live;
        }

        if (lastHeartbeat is not null)
        {
            return MediaState.Reconnecting;
        }

        return snapshotAt is not null ? MediaState.Snapshot : MediaState.Offline;
    }
}
