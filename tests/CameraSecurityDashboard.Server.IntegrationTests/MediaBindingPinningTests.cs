using System.Net;
using System.Text;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Domain.Incidents;
using CameraSecurityDashboard.Server.Media;

namespace CameraSecurityDashboard.Server.IntegrationTests;

/// <summary>
/// Pass 2 correction 1: the production transport pins its live stream-root cache to the binding each root was
/// admitted under, and the snapshot cache carries its admitted binding through the production transport's fetch.
/// A rebound camera can never be served the previous binding's stream or image — not through a root surviving a
/// publication, not through the cache token and the transport resolving different snapshots, and not through an
/// A→B→A rebind landing the other binding's bytes under a reused token. Every test here drives the real
/// <see cref="HomeAssistantMediaTransport"/> against fake commands and fake HTTP; nothing real is contacted.
/// </summary>
public sealed class MediaBindingPinningTests
{
    private sealed class MutableSource(EffectiveCameraSnapshot initial) : IEffectiveCameraSnapshotSource
    {
        public EffectiveCameraSnapshot Current { get; set; } = initial;
    }

    /// <summary>Serves queued snapshots first (one per read), then the fixed one: a publication landing between two reads.</summary>
    private sealed class SequencedSource(EffectiveCameraSnapshot fixedSnapshot) : IEffectiveCameraSnapshotSource
    {
        public Queue<EffectiveCameraSnapshot> Next { get; } = new();

        public EffectiveCameraSnapshot Fixed { get; set; } = fixedSnapshot;

        public EffectiveCameraSnapshot Current => Next.Count > 0 ? Next.Dequeue() : Fixed;
    }

    private sealed class Commands : IHomeAssistantMediaCommands
    {
        public List<string> Streams { get; } = [];

        public List<string> Switches { get; } = [];

        public Task<string?> GetStreamAsync(string entityId, CancellationToken cancellationToken)
        {
            Streams.Add(entityId);
            return Task.FromResult<string?>($"/api/hls/{Root(entityId)}/master_playlist.m3u8");
        }

        public Task<bool?> GetSwitchAsync(string entityId, CancellationToken cancellationToken) =>
            Task.FromResult<bool?>(false);

        public Task<bool> SetSwitchAsync(string entityId, bool enabled, CancellationToken cancellationToken)
        {
            Switches.Add(entityId + (enabled ? ":on" : ":off"));
            return Task.FromResult(true);
        }

        /// <summary>The HLS root segment is <c>[a-zA-Z0-9]+</c>, so the fake derives one root per entity.</summary>
        public static string Root(string entityId) =>
            entityId.Replace("camera.", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            if (path.Contains("camera_proxy/", StringComparison.Ordinal))
            {
                var entity = path[(path.IndexOf("camera_proxy/", StringComparison.Ordinal) + "camera_proxy/".Length)..];
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("IMG:" + entity))
                    {
                        Headers = { ContentType = new("image/jpeg") },
                    },
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("#EXTM3U\n#FROM " + path + "\n", Encoding.UTF8, "application/vnd.apple.mpegurl"),
            });
        }
    }

    private static HttpClient Client(Handler handler) => new(handler) { BaseAddress = new Uri("http://supervisor/core/api/") };

    private static EffectiveCamera Camera(
        string id, string? live, string? snapshot, CameraLiveAccess? access = null, string? ringSwitch = null) => new(
        id, "Camera " + id, 0, Enabled: true,
        PrimaryEligible: live is not null, IsDefaultPrimary: live is not null, PersistentLive: live is not null,
        access ?? (live is null ? CameraLiveAccess.None : CameraLiveAccess.Continuous),
        snapshot, live, ringSwitch, snapshot,
        new Dictionary<string, SecurityActivity>(StringComparer.Ordinal));

    private static EffectiveCameraSnapshot World(long generation, params EffectiveCamera[] cameras) =>
        new(generation, generation, CameraMonitoringMode.Inventory, cameras);

    [Fact]
    public async Task ReboundCameraNeverReusesThePreviousBindingsStreamRoot()
    {
        var handler = new Handler();
        using var http = Client(handler);
        var commands = new Commands();
        var source = new MutableSource(World(1, Camera("porch", "camera.live_a", null)));
        using var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, commands, cameraSnapshots: source);

        Assert.NotNull(await transport.FetchHlsAsync("porch", CancellationToken.None));

        // Publication rebinds the live entity; a viewer reconnected at once, so cleanup sees an active session
        // and retains the root entry. The next fetch must still resolve the new binding, never the old root.
        source.Current = World(2, Camera("porch", "camera.live_b", null));
        await transport.CleanupAsync(_ => true, CancellationToken.None);
        Assert.NotNull(await transport.FetchHlsAsync("porch", CancellationToken.None));

        Assert.Equal(["camera.live_a", "camera.live_b"], commands.Streams);
        Assert.Equal(
            ["/core/api/hls/livea/master_playlist.m3u8", "/core/api/hls/liveb/master_playlist.m3u8"],
            handler.Requests);
    }

    [Fact]
    public async Task RemovedAndReaddedCameraGetsAFreshStreamRootForItsNewBinding()
    {
        var handler = new Handler();
        using var http = Client(handler);
        var commands = new Commands();
        var source = new MutableSource(World(1, Camera("porch", "camera.live_a", null)));
        using var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, commands, cameraSnapshots: source);

        Assert.NotNull(await transport.FetchHlsAsync("porch", CancellationToken.None));
        source.Current = World(2);
        Assert.Null(await transport.FetchHlsAsync("porch", CancellationToken.None));
        source.Current = World(3, Camera("porch", "camera.live_b", null));
        Assert.NotNull(await transport.FetchHlsAsync("porch", CancellationToken.None));

        Assert.Equal(["camera.live_a", "camera.live_b"], commands.Streams);
    }

    [Fact]
    public async Task LegacyRingCameraMovedToInventoryContinuousNeverReusesTheRingRootAndKeepsItsRetainedStop()
    {
        var handler = new Handler();
        using var http = Client(handler);
        var commands = new Commands();
        var options = new HomeAssistantMediaOptions { AllowRingCommands = true };
        var source = new MutableSource(World(1, Camera(
            "sample-camera-02", "camera.ring_live", null, CameraLiveAccess.SessionLimited, "switch.sample_camera_02_live")));
        using var transport = new HomeAssistantMediaTransport(
            http, TimeProvider.System, commands, options, cameraSnapshots: source);

        Assert.True(await transport.ActivateRingAsync("sample-camera-02", CancellationToken.None));
        Assert.NotNull(await transport.FetchHlsAsync("sample-camera-02", CancellationToken.None));

        // The install transitions the camera from legacy session-limited Ring to an inventory continuous entity.
        source.Current = World(2, Camera("sample-camera-02", "camera.inventory_live", null));
        Assert.NotNull(await transport.FetchHlsAsync("sample-camera-02", CancellationToken.None));
        Assert.Equal(["camera.ring_live", "camera.inventory_live"], commands.Streams);

        // Reads across the transition issued no new switch-on, and cleanup still stops exactly the retained switch.
        Assert.Equal(["switch.sample_camera_02_live:on"], commands.Switches);
        await transport.CleanupAsync(_ => false, CancellationToken.None);
        Assert.Equal(["switch.sample_camera_02_live:on", "switch.sample_camera_02_live:off"], commands.Switches);
    }

    [Fact]
    public async Task UnchangedCameraKeepsItsStreamRootAcrossPublications()
    {
        // Born-green guard: a publication that leaves this camera's binding alone must not cost it its root.
        var handler = new Handler();
        using var http = Client(handler);
        var commands = new Commands();
        var source = new MutableSource(World(1,
            Camera("porch", "camera.live_a", null), Camera("yard", "camera.yard_a", null)));
        using var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, commands, cameraSnapshots: source);

        Assert.NotNull(await transport.FetchHlsAsync("porch", CancellationToken.None));
        source.Current = World(2,
            Camera("porch", "camera.live_a", null), Camera("yard", "camera.yard_b", null));
        Assert.NotNull(await transport.FetchHlsAsync("porch", CancellationToken.None));

        Assert.Equal(["camera.live_a"], commands.Streams);
    }

    [Fact]
    public async Task SnapshotCacheTokenAndTransportFetchResolveFromTheSameAdmittedBinding()
    {
        var handler = new Handler();
        using var http = Client(handler);
        var worldA = World(1, Camera("porch", null, "camera.snap_a"));
        var worldB = World(2, Camera("porch", null, "camera.snap_b"));
        var source = new SequencedSource(worldB);
        using var transport = new HomeAssistantMediaTransport(
            http, TimeProvider.System, new Commands(), cameraSnapshots: source);
        var cache = new SnapshotCache(transport, TimeProvider.System, cameraSnapshots: source);

        // The cache admits this request under binding A; the publication to B lands before any further read.
        source.Next.Enqueue(worldA);
        var admitted = await cache.GetAsync("porch", null, CancellationToken.None);

        Assert.Equal("IMG:camera.snap_a", Encoding.UTF8.GetString(admitted!.Content));
        Assert.Equal(["/core/api/camera_proxy/camera.snap_a"], handler.Requests);
    }

    [Fact]
    public async Task AbaRebindNeverServesTheOtherBindingsBytesUnderAReusedToken()
    {
        var handler = new Handler();
        using var http = Client(handler);
        var worldA = World(1, Camera("porch", null, "camera.snap_a"));
        var worldB = World(2, Camera("porch", null, "camera.snap_b"));
        var source = new SequencedSource(worldB);
        using var transport = new HomeAssistantMediaTransport(
            http, TimeProvider.System, new Commands(), cameraSnapshots: source);
        var cache = new SnapshotCache(transport, TimeProvider.System, cameraSnapshots: source);

        source.Next.Enqueue(worldA);
        _ = await cache.GetAsync("porch", null, CancellationToken.None);

        // Rebinding back to A within the freshness window reuses A's token: whatever the cache serves for that
        // token must be A's image, never bytes the split fetch stored from B.
        source.Fixed = worldA;
        var aba = await cache.GetAsync("porch", null, CancellationToken.None);
        Assert.Equal("IMG:camera.snap_a", Encoding.UTF8.GetString(aba!.Content));
    }
}
