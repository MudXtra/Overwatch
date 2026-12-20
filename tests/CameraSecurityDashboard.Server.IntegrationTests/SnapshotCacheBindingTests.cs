using System.Text;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Domain.Incidents;
using CameraSecurityDashboard.Server.Media;

namespace CameraSecurityDashboard.Server.IntegrationTests;

/// <summary>
/// The snapshot cache keys entries by the camera's snapshot binding: a re-bound camera can never be answered with
/// an image cached from its previous entity, a late fetch completion lands only under the binding it was started
/// for, and an unchanged camera keeps its cache hits across publications.
/// </summary>
public sealed class SnapshotCacheBindingTests
{
    private sealed class MutableSnapshotSource(EffectiveCameraSnapshot initial) : IEffectiveCameraSnapshotSource
    {
        public EffectiveCameraSnapshot Current { get; set; } = initial;
    }

    private sealed class ScriptedTransport : IAllowlistedMediaTransport
    {
        public Dictionary<string, string> ContentByCamera { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, int> FetchCounts { get; } = new(StringComparer.Ordinal);

        public TaskCompletionSource<string?>? PendingFetch { get; set; }

        public ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken) =>
            FetchSnapshotAsync(cameraId, null, cancellationToken);

        public async ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, int? width, CancellationToken cancellationToken)
        {
            FetchCounts[cameraId] = FetchCounts.GetValueOrDefault(cameraId) + 1;
            string? content;
            if (PendingFetch is { } pending)
            {
                PendingFetch = null;
                content = await pending.Task;
            }
            else
            {
                content = ContentByCamera.GetValueOrDefault(cameraId);
            }

            return content is null
                ? null
                : new(Encoding.UTF8.GetBytes(content), "image/jpeg", DateTimeOffset.UtcNow);
        }

        public ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);
    }

    private static EffectiveCameraSnapshot World(long generation, params (string Id, string? Binding)[] cameras) => new(
        generation, generation, CameraMonitoringMode.Inventory,
        [.. cameras.Select((camera, index) => new EffectiveCamera(
            camera.Id, "Camera " + camera.Id, index, Enabled: true,
            PrimaryEligible: false, IsDefaultPrimary: false, PersistentLive: false, CameraLiveAccess.None,
            camera.Binding, null, null, camera.Binding,
            new Dictionary<string, SecurityActivity>(StringComparer.Ordinal)))]);

    private static string Text(CachedSnapshot snapshot) => Encoding.UTF8.GetString(snapshot.Content);

    [Fact]
    public async Task ReboundCameraNeverServesTheOldBindingsImage()
    {
        var transport = new ScriptedTransport { ContentByCamera = { ["porch"] = "OLD" } };
        var source = new MutableSnapshotSource(World(1, ("porch", "camera.porch_old")));
        var cache = new SnapshotCache(transport, TimeProvider.System, cameraSnapshots: source);

        var before = await cache.GetAsync("porch", null, CancellationToken.None);
        Assert.Equal("OLD", Text(before!));

        source.Current = World(2, ("porch", "camera.porch_new"));
        transport.ContentByCamera["porch"] = "NEW";
        var after = await cache.GetAsync("porch", null, CancellationToken.None);
        Assert.Equal("NEW", Text(after!));
    }

    [Fact]
    public async Task UnchangedCameraKeepsItsCacheHitAcrossPublications()
    {
        var transport = new ScriptedTransport { ContentByCamera = { ["yard"] = "FIRST" } };
        var source = new MutableSnapshotSource(World(1, ("yard", "camera.yard"), ("porch", "camera.porch_old")));
        var cache = new SnapshotCache(transport, TimeProvider.System, cameraSnapshots: source);
        Assert.Equal("FIRST", Text((await cache.GetAsync("yard", null, CancellationToken.None))!));

        // A publication that leaves yard's binding alone must not cost it its fresh cache entry.
        source.Current = World(2, ("yard", "camera.yard"), ("porch", "camera.porch_new"));
        transport.ContentByCamera["yard"] = "SECOND";
        Assert.Equal("FIRST", Text((await cache.GetAsync("yard", null, CancellationToken.None))!));
        Assert.Equal(1, transport.FetchCounts["yard"]);
    }

    [Fact]
    public async Task LateFetchCompletionLandsOnlyUnderTheBindingItWasStartedFor()
    {
        var transport = new ScriptedTransport();
        var source = new MutableSnapshotSource(World(1, ("gate", "camera.gate_old")));
        var cache = new SnapshotCache(transport, TimeProvider.System, cameraSnapshots: source);

        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.PendingFetch = pending;
        var inFlight = cache.GetAsync("gate", null, CancellationToken.None).AsTask();

        // The binding changes while the old fetch is still in flight; its late completion must stay orphaned.
        source.Current = World(2, ("gate", "camera.gate_new"));
        transport.ContentByCamera["gate"] = "NEW";
        pending.SetResult("STALE");
        Assert.Equal("STALE", Text((await inFlight)!));

        var current = await cache.GetAsync("gate", null, CancellationToken.None);
        Assert.Equal("NEW", Text(current!));

        // The orphaned old-binding entry is dropped by the watcher, not refreshed forever.
        var fetchesBefore = transport.FetchCounts["gate"];
        await cache.RefreshWatchedAsync();
        Assert.Equal(fetchesBefore, transport.FetchCounts["gate"]);
    }

    [Fact]
    public async Task UnknownOrSnapshotlessCamerasYieldNothingWithoutTouchingTheTransport()
    {
        var transport = new ScriptedTransport();
        var source = new MutableSnapshotSource(World(1, ("bare", null)));
        var cache = new SnapshotCache(transport, TimeProvider.System, cameraSnapshots: source);
        Assert.Null(await cache.GetAsync("bare", null, CancellationToken.None));
        Assert.Null(await cache.GetAsync("missing", null, CancellationToken.None));
        Assert.Empty(transport.FetchCounts);
    }
}
