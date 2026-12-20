using System.Collections.ObjectModel;
using System.Text;
using System.Text.RegularExpressions;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Domain.Media;
using CameraSecurityDashboard.Server.Cameras;

namespace CameraSecurityDashboard.Server.Media;

public sealed record MediaPayload(
    byte[] Content,
    string ContentType,
    MediaDeliveryKind Delivery,
    DateTimeOffset? HeartbeatAt,
    DateTimeOffset? SnapshotAt,
    bool SourceKnown,
    string? ResourceBasePath = null);

public interface IMediaSourceAdapter
{
    ValueTask<MediaPayload?> FetchAsync(string cameraId, CancellationToken cancellationToken);
}

public sealed record MediaTransportPayload(
    byte[] Content,
    string ContentType,
    DateTimeOffset ObservedAt,
    string? ResourceBasePath = null);

public interface IAllowlistedMediaTransport
{
    ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken);

    ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken);

    ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken);

    /// <summary>A snapshot scaled by Home Assistant to <paramref name="width"/> pixels wide; null is full size.</summary>
    ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, int? width, CancellationToken cancellationToken) =>
        FetchSnapshotAsync(cameraId, cancellationToken);

    /// <summary>
    /// A snapshot for an already-resolved effective camera: the caller's admitted binding travels with the
    /// fetch, so the entity fetched here can never come from a different snapshot than the caller's cache key.
    /// Transports that resolve internally (demo, fail-closed, scripted fakes) keep the camera-id path.
    /// </summary>
    ValueTask<MediaTransportPayload?> FetchSnapshotAsync(EffectiveCamera camera, int? width, CancellationToken cancellationToken) =>
        FetchSnapshotAsync(camera.Id, width, cancellationToken);

    ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken);
}

public sealed partial class HomeAssistantMediaTransport(
    HttpClient client,
    TimeProvider timeProvider,
    IHomeAssistantMediaCommands? commands = null,
    HomeAssistantMediaOptions? configuredOptions = null,
    Func<string, CancellationToken, Task<bool>>? recentActivity = null,
    IEffectiveCameraSnapshotSource? cameraSnapshots = null) : IAllowlistedMediaTransport, IDisposable
{
    private const int MaximumMediaBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan SnapshotTimeout = TimeSpan.FromSeconds(4);
    private readonly HomeAssistantMediaOptions _options = configuredOptions ?? new();

    // A directly constructed transport (tests, tools) resolves against the compiled legacy world built from the
    // same accepted maps below, so the snapshot path is the only resolution path.
    private readonly IEffectiveCameraSnapshotSource _cameraSnapshots = cameraSnapshots
        ?? new FixedEffectiveCameraSnapshotSource(LegacyCameraWorld.BuildFallbackSnapshot(
            (configuredOptions ?? new()).RingStreamEntities));
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lifetime = new();
    private bool _disposed;
    private int _operations;

    private bool EnterOperation()
    {
        lock (_lifetime)
        {
            if (_disposed) return false;
            _operations++;
            return true;
        }
    }

    private void ExitOperation()
    {
        lock (_lifetime)
        {
            if (--_operations == 0 && _disposed) _gate.Dispose();
        }
    }

    private async Task<bool> EnterGateAsync(CancellationToken cancellationToken)
    {
        if (!EnterOperation()) return false;
        try { await _gate.WaitAsync(cancellationToken); return true; }
        catch { ExitOperation(); throw; }
    }

    private void ExitGate()
    {
        _gate.Release();
        ExitOperation();
    }
    // Each root is pinned to the media binding it was admitted under: after a publication rebinds a camera, the
    // old root is dead however recently it was fetched, while an unchanged camera keeps its root.
    private readonly Dictionary<string, (string Binding, string Root, DateTimeOffset ExpiresAt)> _streams = new(StringComparer.Ordinal);

    // Ownership retains the exact switch it turned on: releasing must stop that switch even if the camera's
    // bindings were edited or the camera removed while the stream was owned.
    private readonly Dictionary<string, (DateTimeOffset ExpiresAt, string SwitchEntityId)> _ownedRing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _stopAttempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _restartedRing = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> LiveSources = new(StringComparer.Ordinal)
    {
        ["sample-camera-01"] = "camera.sample_camera_01_fluent",
        ["sample-camera-03"] = "camera.sample_camera_03_fluent",
        ["sample-camera-05"] = "camera.sample_camera_05_camera",
        ["sample-camera-07"] = "camera.sample_camera_07_fluent",
    };
    private static readonly Dictionary<string, string> RingSwitches = new(StringComparer.Ordinal)
    {
        ["sample-camera-02"] = "switch.sample_camera_02_live_stream",
        ["sample-camera-04"] = "switch.sample_camera_04_live_stream",
        ["sample-camera-06"] = "switch.sample_camera_06_live_stream",
        ["sample-camera-08"] = "switch.sample_camera_08_live_stream",
    };
    private static readonly Dictionary<string, string> SnapshotSources = new(StringComparer.Ordinal)
    {
        ["sample-camera-01"] = "camera.sample_camera_01_snapshots",
        ["sample-camera-02"] = "camera.sample_camera_02_snapshot",
        ["sample-camera-03"] = "camera.sample_camera_03_snapshots",
        ["sample-camera-04"] = "camera.sample_camera_04_snapshot",
        ["sample-camera-05"] = "camera.sample_camera_05_camera",
        ["sample-camera-06"] = "camera.sample_camera_06_snapshot",
        ["sample-camera-07"] = "camera.sample_camera_07_snapshots",
        ["sample-camera-08"] = "camera.sample_camera_08_snapshot",
    };
    private static readonly HashSet<string> AllowedSnapshotMediaTypes =
        new(StringComparer.OrdinalIgnoreCase) { "image/jpeg", "image/png", "image/webp" };

    /// <summary>The accepted legacy continuous live entities per camera; the legacy world is built from these.</summary>
    public static IReadOnlyDictionary<string, string> AcceptedLiveSources { get; } = new ReadOnlyDictionary<string, string>(LiveSources);

    /// <summary>The accepted legacy Ring stream switches per camera.</summary>
    public static IReadOnlyDictionary<string, string> AcceptedRingSwitches { get; } = new ReadOnlyDictionary<string, string>(RingSwitches);

    /// <summary>The accepted legacy snapshot entities per camera.</summary>
    public static IReadOnlyDictionary<string, string> AcceptedSnapshotSources { get; } = new ReadOnlyDictionary<string, string>(SnapshotSources);

    [GeneratedRegex("^camera\\.[a-z0-9_]+$")]
    private static partial Regex CameraPattern();

    public async ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken)
    {
        var root = await GetRootAsync(cameraId, cancellationToken);
        if (root is null) return null;
        var payload = await FetchResourceAsync(root + "playlist.m3u8", cancellationToken);
        if (payload is null) return null;
        var manifest = Encoding.UTF8.GetString(payload.Content);
        // This is the verified Core LL-HLS path, not same-origin signaling for direct/private WebRTC.
        return manifest.Contains("#EXT-X-PART-INF:", StringComparison.Ordinal) ? payload : null;
    }

    public async ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken)
    {
        var root = await GetRootAsync(cameraId, cancellationToken);
        return root is null ? null : await FetchResourceAsync(root + "master_playlist.m3u8", cancellationToken);
    }

    public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken) =>
        FetchSnapshotAsync(cameraId, null, cancellationToken);

    public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, int? width, CancellationToken cancellationToken) =>
        _cameraSnapshots.Current.FindCamera(cameraId) is { } camera
            ? FetchSnapshotAsync(camera, width, cancellationToken)
            : ValueTask.FromResult<MediaTransportPayload?>(null);

    public async ValueTask<MediaTransportPayload?> FetchSnapshotAsync(EffectiveCamera camera, int? width, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(camera);
        if (camera.SnapshotEntityId is not { } entityId) return null;
        if (width is < 16 or > 4096) return null;
        // A camera that Home Assistant cannot reach must not hold its tile for the 70 s client timeout: past the snapshot
        // bound the source is reported unavailable and the tile says so.
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(SnapshotTimeout);
        try
        {
            var query = width is null ? "" : $"?width={width}";
            using var response = await client.GetAsync("camera_proxy/" + entityId + query, HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || type is null || !AllowedSnapshotMediaTypes.Contains(type)) return null;
            var bytes = await HomeAssistantMediaCommands.ReadBoundedAsync(response.Content, MaximumMediaBytes, bounded.Token);
            return new(bytes, type, timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public async ValueTask<MediaTransportPayload?> FetchResourceAsync(string path, CancellationToken cancellationToken, string blockingQuery = "")
    {
        if (!HlsManifestBroker.ResourcePattern().IsMatch(path)) return null;
        using var response = await client.GetAsync(path["/api/".Length..] + blockingQuery, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        var manifest = path.EndsWith(".m3u8", StringComparison.Ordinal);
        var bytes = await HomeAssistantMediaCommands.ReadBoundedAsync(response.Content, manifest ? 256 * 1024 : MaximumMediaBytes, cancellationToken);
        var type = manifest ? "application/vnd.apple.mpegurl" : path.EndsWith(".mp4", StringComparison.Ordinal) ? "video/mp4" : "video/iso.segment";
        if (manifest && !Encoding.UTF8.GetString(bytes).StartsWith("#EXTM3U", StringComparison.Ordinal)) return null;
        return new(bytes, type, timeProvider.GetUtcNow(), path);
    }

    public static string ValidateBlockingQuery(IQueryCollection query)
    {
        if (query.Count == 0) return "";
        if (query.Keys.Any(key => key is not ("_HLS_msn" or "_HLS_part")) ||
            !query.TryGetValue("_HLS_msn", out var msn) || msn.Count != 1 ||
            !long.TryParse(msn, out var sequence) || sequence < 0 || sequence > 999999999999)
            throw new InvalidDataException("Invalid HLS blocking reload query.");
        var result = "?_HLS_msn=" + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (query.TryGetValue("_HLS_part", out var part))
        {
            if (part.Count != 1 || !int.TryParse(part, out var index) || index < 0 || index > 999999)
                throw new InvalidDataException("Invalid HLS part query.");
            result += "&_HLS_part=" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return result;
    }

    private async Task<string?> GetRootAsync(string cameraId, CancellationToken cancellationToken)
    {
        // One coherent snapshot read resolves the whole request; a publication mid-call never mixes bindings.
        if (commands is null || _cameraSnapshots.Current.FindCamera(cameraId) is not { } camera) return null;
        if (!await EnterGateAsync(cancellationToken)) return null;
        try
        {
            if (_streams.TryGetValue(cameraId, out var cached))
            {
                if (cached.Binding == camera.MediaBindingKey && cached.ExpiresAt > timeProvider.GetUtcNow()) return cached.Root;
                // A rebound camera must never reuse the previous binding's root. The stale entry is dropped now so
                // a blocked fresh fetch below (no live path, no Ring ownership yet) cannot leave it behind either.
                if (cached.Binding != camera.MediaBindingKey) _streams.Remove(cameraId);
            }

            string? entity;
            if (camera.LiveAccess is CameraLiveAccess.SessionLimited)
            {
                entity = camera.LiveEntityId;
                if (!_options.AllowRingCommands || entity is null || !CameraPattern().IsMatch(entity)) return null;
                // Reads never wake a camera. Initial ownership is acquired only by protected POST.
                if (!_ownedRing.TryGetValue(cameraId, out var owned) || owned.ExpiresAt <= timeProvider.GetUtcNow()) return null;
            }
            else if (camera.LiveAccess is not CameraLiveAccess.Continuous || (entity = camera.LiveEntityId) is null) return null;
            var path = await commands.GetStreamAsync(entity, cancellationToken);
            if (path is null || !HlsManifestBroker.ResourcePattern().IsMatch(path) ||
                !path.EndsWith("/master_playlist.m3u8", StringComparison.Ordinal)) return null;
            var root = path[..(path.LastIndexOf('/') + 1)];
            _streams[cameraId] = (camera.MediaBindingKey, root, timeProvider.GetUtcNow().AddMinutes(2));
            return root;
        }
        finally { ExitGate(); }
    }

    public async Task<bool> ActivateRingAsync(string cameraId, CancellationToken cancellationToken)
    {
        if (commands is null || !_options.AllowRingCommands ||
            _cameraSnapshots.Current.FindCamera(cameraId) is not
            {
                LiveAccess: CameraLiveAccess.SessionLimited,
                LiveControlSwitchEntityId: { } ringSwitch,
                LiveEntityId: { } entity,
            } || !CameraPattern().IsMatch(entity)) return false;
        if (!await EnterGateAsync(cancellationToken)) return false;
        try
        {
            if (_ownedRing.TryGetValue(cameraId, out var owned)) return owned.ExpiresAt > timeProvider.GetUtcNow();
            var state = await commands.GetSwitchAsync(ringSwitch, cancellationToken);
            if (state is null || state.Value || !await commands.SetSwitchAsync(ringSwitch, true, cancellationToken)) return false;
            _ownedRing[cameraId] = (timeProvider.GetUtcNow().AddMinutes(2), ringSwitch);
            _stopAttempts.Remove(cameraId);
            return true;
        }
        finally { ExitGate(); }
    }

    public async ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken)
    {
        if (commands is null || !_options.AllowRingCommands ||
            _cameraSnapshots.Current.FindCamera(cameraId) is not
            { LiveAccess: CameraLiveAccess.SessionLimited, LiveEntityId: not null }) return false;
        if (recentActivity is null || !await recentActivity(cameraId, cancellationToken)) return false;
        if (!await EnterGateAsync(cancellationToken)) return false;
        try
        {
            // The retained owned switch is restarted, not whatever the current configuration points at.
            if (!_ownedRing.TryGetValue(cameraId, out var owned) || !_restartedRing.Add(cameraId)) return false;
            if (!await commands.SetSwitchAsync(owned.SwitchEntityId, false, cancellationToken) ||
                !await commands.SetSwitchAsync(owned.SwitchEntityId, true, cancellationToken)) return false;
            _streams.Remove(cameraId);
            _ownedRing[cameraId] = (timeProvider.GetUtcNow().AddMinutes(2), owned.SwitchEntityId);
            return true;
        }
        finally { ExitGate(); }
    }

    private async Task ReleaseCameraUnderGateAsync(string cameraId, CancellationToken cancellationToken)
    {
        _streams.Remove(cameraId);
        if (!_ownedRing.TryGetValue(cameraId, out var owned) || commands is null || _stopAttempts.GetValueOrDefault(cameraId) >= 3) return;
        _stopAttempts[cameraId] = _stopAttempts.GetValueOrDefault(cameraId) + 1;
        // The retained switch outlives any configuration edit: a rebound or removed camera still gets its stop.
        if (await commands.SetSwitchAsync(owned.SwitchEntityId, false, cancellationToken))
        {
            _ownedRing.Remove(cameraId);
            _restartedRing.Remove(cameraId);
            _stopAttempts.Remove(cameraId);
        }
    }

    public async Task ReleaseCameraAsync(string cameraId, CancellationToken cancellationToken)
    {
        if (!await EnterGateAsync(cancellationToken)) return;
        try { await ReleaseCameraUnderGateAsync(cameraId, cancellationToken); }
        finally { ExitGate(); }
    }

    public async Task CleanupAsync(Func<string, bool> active, CancellationToken cancellationToken)
    {
        if (!await EnterGateAsync(cancellationToken)) return;
        try
        {
            var cameras = _streams.Keys.Concat(_ownedRing.Keys).Distinct(StringComparer.Ordinal).Where(id => !active(id) ||
                _ownedRing.TryGetValue(id, out var owned) && owned.ExpiresAt <= timeProvider.GetUtcNow()).ToArray();
            // Selection and teardown retain one lifetime/ownership operation. Disposal cannot
            // interrupt an admitted cleanup or let another start race its stop decision.
            foreach (var camera in cameras) await ReleaseCameraUnderGateAsync(camera, cancellationToken);
        }
        finally { ExitGate(); }
    }

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed) return;
            _disposed = true;
            if (_operations == 0) _gate.Dispose();
        }
    }
}

public sealed class FailClosedMediaTransport : IAllowlistedMediaTransport
{
    public ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<MediaTransportPayload?>(null);

    public ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<MediaTransportPayload?>(null);

    public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<MediaTransportPayload?>(null);

    public ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);
}

public sealed class AllowlistedMediaSourceAdapter(
    IAllowlistedMediaTransport transport,
    TimeProvider timeProvider,
    IEffectiveCameraSnapshotSource? cameraSnapshots = null) : IMediaSourceAdapter, IDisposable
{
    private readonly IEffectiveCameraSnapshotSource _cameraSnapshots = cameraSnapshots
        ?? new FixedEffectiveCameraSnapshotSource(LegacyCameraWorld.BuildFallbackSnapshot(
            new Dictionary<string, string>(StringComparer.Ordinal)));

    private readonly Dictionary<string, RingSessionStateMachine> _ringSessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async ValueTask<MediaPayload?> FetchAsync(string cameraId, CancellationToken cancellationToken)
    {
        if (_cameraSnapshots.Current.FindCamera(cameraId) is not { } camera)
        {
            return null;
        }

        var payload = await FetchWithFallbackAsync(cameraId, cancellationToken);
        if (payload is not null || camera.LiveAccess is not CameraLiveAccess.SessionLimited || transport is HomeAssistantMediaTransport)
        {
            return payload;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_ringSessions.TryGetValue(cameraId, out var lifecycle))
            {
                lifecycle = new(timeProvider);
                _ringSessions[cameraId] = lifecycle;
            }

            if (!lifecycle.ObserveFailure() || !await transport.RestartRingAsync(cameraId, cancellationToken))
            {
                return null;
            }

            lifecycle.Restarted(TimeSpan.FromMinutes(2));
        }
        finally
        {
            _gate.Release();
        }

        return await FetchWithFallbackAsync(cameraId, cancellationToken);
    }

    private async ValueTask<MediaPayload?> FetchWithFallbackAsync(
        string cameraId,
        CancellationToken cancellationToken)
    {
        var lowLatency = await AttemptAsync(() => transport.FetchLowLatencyAsync(cameraId, cancellationToken), cancellationToken);
        if (lowLatency is not null && lowLatency.ObservedAt <= timeProvider.GetUtcNow())
        {
            return ToPayload(lowLatency, MediaDeliveryKind.LowLatency);
        }

        var hls = await AttemptAsync(() => transport.FetchHlsAsync(cameraId, cancellationToken), cancellationToken);
        if (hls is not null && hls.ObservedAt <= timeProvider.GetUtcNow())
        {
            return ToPayload(hls, MediaDeliveryKind.Hls);
        }

        var snapshot = await AttemptAsync(() => transport.FetchSnapshotAsync(cameraId, cancellationToken), cancellationToken);
        return snapshot is null || snapshot.ObservedAt > timeProvider.GetUtcNow() ? null : new(
            snapshot.Content, snapshot.ContentType, MediaDeliveryKind.Snapshot,
            null, snapshot.ObservedAt, true);
    }

    private static async ValueTask<MediaTransportPayload?> AttemptAsync(
        Func<ValueTask<MediaTransportPayload?>> fetch, CancellationToken cancellationToken)
    {
        try { return await fetch(); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or
            InvalidOperationException or System.Net.WebSockets.WebSocketException or System.Text.Json.JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    private static MediaPayload ToPayload(MediaTransportPayload payload, MediaDeliveryKind delivery) => new(
        payload.Content, payload.ContentType, delivery, payload.ResourceBasePath is null ? payload.ObservedAt : null, null, true, payload.ResourceBasePath);

    public void Dispose() => _gate.Dispose();
}
