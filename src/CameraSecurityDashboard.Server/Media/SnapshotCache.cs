using System.Collections.Concurrent;
using System.Security.Cryptography;
using CameraSecurityDashboard.Application.Configuration;

namespace CameraSecurityDashboard.Server.Media;

/// <summary>One cached snapshot: the image Home Assistant last returned for a camera at one size, and when.</summary>
public sealed record CachedSnapshot(byte[] Content, string ContentType, DateTimeOffset ObservedAt, string ETag);

/// <summary>
/// The last good snapshot per camera and size, shared by every viewer. A request is answered from the cache when the entry
/// is fresh; a stale or missing entry is fetched once (concurrent requests share that fetch), and a failed fetch keeps the last
/// good image, which is served with its true age rather than presented as current. A background refresh keeps entries that
/// were requested recently fresh, so a returning viewer is answered at once; cameras nobody is watching are not polled.
/// A sized entry is fitted to its width once per fetch (cameras that ignore Home Assistant's width return full frames), so
/// every viewer and revalidation shares the small image; an image that cannot be fitted counts as a failed fetch.
/// Entries are keyed by the camera's snapshot binding, so a re-bound camera starts a fresh entry: an image cached
/// from the old binding, or a late fetch completion started under it, is never served as the new binding's image.
/// One snapshot resolve admits each request: the same resolved camera chooses the entry token and travels through
/// the transport fetch, so a publication landing between reads can never store the other binding's bytes under
/// this entry's token. An unchanged camera keeps its cache hits across publications.
/// </summary>
public sealed class SnapshotCache(
    IAllowlistedMediaTransport transport,
    TimeProvider timeProvider,
    ISnapshotScaler? scaler = null,
    IEffectiveCameraSnapshotSource? cameraSnapshots = null)
{
    public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan WatchedFor = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<(string CameraId, int? Width, string BindingToken), Entry> _entries = new();

    private (EffectiveCamera? Camera, string? BindingToken) ResolveBinding(string cameraId)
    {
        if (cameraSnapshots is null) return (null, cameraId);
        var camera = cameraSnapshots.Current.FindCamera(cameraId);
        return (camera, camera?.SnapshotBindingToken);
    }

    public async ValueTask<CachedSnapshot?> GetAsync(string cameraId, int? width, CancellationToken cancellationToken)
    {
        var (camera, bindingToken) = ResolveBinding(cameraId);
        if (bindingToken is null) return null;
        var entry = _entries.GetOrAdd((cameraId, width, bindingToken), _ => new Entry());
        entry.RequestedAt = timeProvider.GetUtcNow();
        if (entry.Snapshot is { } current && timeProvider.GetUtcNow() - current.ObservedAt < FreshFor) return current;
        await RefreshAsync(cameraId, camera, width, entry).WaitAsync(cancellationToken);
        return entry.Snapshot;
    }

    /// <summary>Refreshes every current-binding entry requested within <see cref="WatchedFor"/> that is no longer fresh; orphaned bindings are dropped.</summary>
    public Task RefreshWatchedAsync()
    {
        var now = timeProvider.GetUtcNow();
        var refreshes = new List<Task>();
        foreach (var pair in _entries)
        {
            var (camera, bindingToken) = ResolveBinding(pair.Key.CameraId);
            if (bindingToken != pair.Key.BindingToken)
            {
                _entries.TryRemove(pair.Key, out _);
                continue;
            }

            if (now - pair.Value.RequestedAt < WatchedFor &&
                (pair.Value.Snapshot is null || now - pair.Value.Snapshot.ObservedAt >= FreshFor))
            {
                refreshes.Add(RefreshAsync(pair.Key.CameraId, camera, pair.Key.Width, pair.Value));
            }
        }

        return Task.WhenAll(refreshes);
    }

    private Task RefreshAsync(string cameraId, EffectiveCamera? camera, int? width, Entry entry)
    {
        lock (entry)
        {
            if (entry.Pending is { IsCompleted: false } pending) return pending;
            entry.Pending = FetchAsync(cameraId, camera, width, entry);
            return entry.Pending;
        }
    }

    private async Task FetchAsync(string cameraId, EffectiveCamera? camera, int? width, Entry entry)
    {
        try
        {
            // The resolve that admitted this entry's token also pins the fetch; only a cache without a snapshot
            // source (whose token is the camera id itself) leaves resolution to the transport.
            var payload = camera is null
                ? await transport.FetchSnapshotAsync(cameraId, width, CancellationToken.None)
                : await transport.FetchSnapshotAsync(camera, width, CancellationToken.None);
            if (payload is null) return;
            if (width is { } requested && scaler is not null)
                payload = await scaler.FitAsync(payload, requested, CancellationToken.None);
            var hash = Convert.ToHexStringLower(SHA256.HashData(payload.Content))[..16];
            entry.Snapshot = new(payload.Content, payload.ContentType, payload.ObservedAt,
                $"\"{hash}-{payload.ObservedAt.ToUnixTimeMilliseconds()}\"");
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            // The last good image stays, with its own age.
        }
    }

    private sealed class Entry
    {
        public volatile CachedSnapshot? Snapshot;
        public DateTimeOffset RequestedAt;
        public Task? Pending;
    }
}

/// <summary>Drives <see cref="SnapshotCache.RefreshWatchedAsync"/> on a fixed period.</summary>
public sealed class SnapshotCacheRefresher(SnapshotCache cache) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await cache.RefreshWatchedAsync();
        }
    }
}
