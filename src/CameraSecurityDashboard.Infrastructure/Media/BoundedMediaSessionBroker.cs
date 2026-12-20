namespace CameraSecurityDashboard.Infrastructure.Media;

public sealed record MediaSession(
    string SessionId,
    string Path,
    DateTimeOffset ExpiresAt,
    string CameraId = "",
    string OwnerId = "");

public sealed class BoundedMediaSessionBroker
{
    private HashSet<string> _allowedCameras;
    private int _capacity;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly Dictionary<string, MediaSession> _sessionsByKey = new(StringComparer.Ordinal);

    public BoundedMediaSessionBroker(
        IEnumerable<string> allowedCameras,
        int capacity,
        TimeProvider timeProvider)
    {
        _allowedCameras = new(allowedCameras, StringComparer.Ordinal);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _timeProvider = timeProvider;
    }

    public int Capacity
    {
        get
        {
            lock (_gate)
            {
                return _capacity;
            }
        }
    }

    /// <summary>
    /// Applies a newly published camera world: replaces the allowed camera set and capacity, and revokes the
    /// sessions of cameras that were removed or whose bindings were invalidated. Sessions of unchanged cameras
    /// keep running; sessions already admitted above a reduced capacity drain naturally through expiry.
    /// </summary>
    public IReadOnlyList<MediaSession> ApplyCameraTopology(
        IReadOnlyCollection<string> allowedCameras,
        int capacity,
        IReadOnlyCollection<string> invalidatedCameras)
    {
        ArgumentNullException.ThrowIfNull(allowedCameras);
        ArgumentNullException.ThrowIfNull(invalidatedCameras);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        lock (_gate)
        {
            RemoveExpired();
            _allowedCameras = new(allowedCameras, StringComparer.Ordinal);
            _capacity = capacity;
            var invalidated = invalidatedCameras.ToHashSet(StringComparer.Ordinal);
            var revoked = _sessionsByKey
                .Where(pair => !_allowedCameras.Contains(pair.Value.CameraId) || invalidated.Contains(pair.Value.CameraId))
                .ToArray();
            foreach (var pair in revoked)
            {
                _sessionsByKey.Remove(pair.Key);
            }

            return [.. revoked.Select(pair => pair.Value)];
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                RemoveExpired();
                return _sessionsByKey.Count;
            }
        }
    }

    public MediaSession Create(string cameraId) => Create(cameraId, "legacy-owner");

    public MediaSession Create(string cameraId, string ownerId)
    {
        if (!_allowedCameras.Contains(cameraId))
        {
            throw new ArgumentOutOfRangeException(nameof(cameraId));
        }

        lock (_gate)
        {
            RemoveExpired();
            ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
            var key = $"{ownerId}\u001f{cameraId}";
            if (_sessionsByKey.TryGetValue(key, out var existing))
            {
                return existing;
            }

            if (_sessionsByKey.Count >= _capacity)
            {
                throw new InvalidOperationException("The bounded media session capacity is exhausted.");
            }

            var sessionId = Guid.NewGuid().ToString("N");
            var session = new MediaSession(sessionId, $"/api/v1/media/sessions/{sessionId}",
                _timeProvider.GetUtcNow().AddMinutes(2), cameraId, ownerId);
            _sessionsByKey[key] = session;
            return session;
        }
    }

    public bool TryResolve(string sessionId, string ownerId, out MediaSession? session)
    {
        lock (_gate)
        {
            RemoveExpired();
            session = _sessionsByKey.Values.SingleOrDefault(candidate =>
                candidate.SessionId == sessionId && candidate.OwnerId == ownerId);
            return session is not null;
        }
    }

    public bool Release(string sessionId, string? ownerId = null)
    {
        lock (_gate)
        {
            var match = _sessionsByKey.SingleOrDefault(pair => pair.Value.SessionId == sessionId &&
                (ownerId is null || pair.Value.OwnerId == ownerId));
            return match.Key is not null && _sessionsByKey.Remove(match.Key);
        }
    }

    public bool IsActive(string sessionId)
    {
        lock (_gate)
        {
            RemoveExpired();
            return _sessionsByKey.Values.Any(session => session.SessionId == sessionId);
        }
    }

    public bool HasCamera(string cameraId)
    {
        lock (_gate)
        {
            RemoveExpired();
            return _sessionsByKey.Values.Any(session => session.CameraId == cameraId);
        }
    }

    public DateTimeOffset? Renew(string sessionId, string ownerId)
    {
        lock (_gate)
        {
            RemoveExpired();
            var match = _sessionsByKey.SingleOrDefault(pair => pair.Value.SessionId == sessionId && pair.Value.OwnerId == ownerId);
            if (match.Key is null) return null;
            var renewed = match.Value with { ExpiresAt = _timeProvider.GetUtcNow().AddMinutes(2) };
            _sessionsByKey[match.Key] = renewed;
            return renewed.ExpiresAt;
        }
    }

    public int CleanupExpired()
    {
        lock (_gate)
        {
            return RemoveExpired();
        }
    }

    private int RemoveExpired()
    {
        var expired = _sessionsByKey
            .Where(pair => pair.Value.ExpiresAt <= _timeProvider.GetUtcNow())
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var cameraId in expired)
        {
            _sessionsByKey.Remove(cameraId);
        }

        return expired.Length;
    }
}
