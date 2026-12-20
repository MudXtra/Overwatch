using System.Net;
using System.Text;
using CameraSecurityDashboard.Server.Media;
using Microsoft.AspNetCore.Http;

namespace CameraSecurityDashboard.Server.IntegrationTests;

public sealed class LiveMediaTransportTests
{
    [Fact]
    public async Task ProductionHlsUsesAllowlistedCameraCommandAndReturnsPlayableManifest()
    {
        var requests = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-PART-INF:PART-TARGET=1\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXT-X-PART:DURATION=1,URI=\"./segment/1.0.m4s\"\n", Encoding.UTF8, "application/vnd.apple.mpegurl"),
            };
        }))
        { BaseAddress = new Uri("http://supervisor/core/api/") };
        var commands = new Commands();
        var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, commands);

        var payload = await transport.FetchLowLatencyAsync("sample-camera-01", CancellationToken.None);

        Assert.NotNull(payload);
        Assert.Equal("application/vnd.apple.mpegurl", payload.ContentType);
        Assert.Equal(["camera.sample_camera_01_fluent"], commands.Entities);
        Assert.Equal(["/core/api/hls/abc123/playlist.m3u8"], requests);
        Assert.Null(await transport.FetchHlsAsync("https://other.invalid", CancellationToken.None));
    }

    [Fact]
    public async Task AStalledSnapshotIsReportedUnavailableWithinTheSnapshotBound()
    {
        using var http = new HttpClient(new StallingHandler()) { BaseAddress = new Uri("http://supervisor/core/api/") };
        var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, new Commands());
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var payload = await transport.FetchSnapshotAsync("sample-camera-01", CancellationToken.None);

        Assert.Null(payload);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ACallerCancellationIsStillACancellationNotAnUnavailableSource()
    {
        using var http = new HttpClient(new StallingHandler()) { BaseAddress = new Uri("http://supervisor/core/api/") };
        var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, new Commands());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await transport.FetchSnapshotAsync("sample-camera-01", cancellation.Token));
    }

    [Fact]
    public void HlsBrokerRewritesEveryResourceWithoutLeakingCapabilityToken()
    {
        var broker = new HlsManifestBroker();
        var manifest = "#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXT-X-PART:DURATION=1,URI=\"./segment/1.0.m4s\"\n./segment/1.m4s\nplaylist.m3u8\n";
        var rewritten = broker.Rewrite("session1", "/api/hls/abc123/playlist.m3u8", manifest, PathString.Empty);

        Assert.DoesNotContain("abc123", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("init.mp4", rewritten, StringComparison.Ordinal);
        Assert.Equal(4, broker.ResourceCount("session1"));
        Assert.Contains("/api/v1/media/sessions/session1/assets/", rewritten, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => broker.Rewrite("session2", "/api/hls/abc123/playlist.m3u8", "#EXTM3U\nhttps://attacker.invalid/asset.m4s\n", PathString.Empty));
        Assert.Throws<InvalidDataException>(() => broker.Rewrite("session2", "/api/hls/abc123/playlist.m3u8", "#EXTM3U\n../other/playlist.m3u8\n", PathString.Empty));
        broker.Release("session1");
        Assert.Equal(0, broker.ResourceCount("session1"));
    }

    [Fact]
    public void HlsBrokerRewritesEveryResourceUnderTheIngressPathBaseWithoutLeakingCapabilityToken()
    {
        const string prefix = "/api/hassio_ingress/testtoken";
        const string resource = "/api/v1/media/sessions/session1/assets/";
        var broker = new HlsManifestBroker();
        var manifest = "#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXT-X-PART:DURATION=1,URI=\"./segment/1.0.m4s\"\n./segment/1.m4s\nplaylist.m3u8\n";

        var rewritten = broker.Rewrite("session1", "/api/hls/abc123/playlist.m3u8", manifest, new PathString(prefix));

        Assert.DoesNotContain("abc123", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("init.mp4", rewritten, StringComparison.Ordinal);
        Assert.Equal(4, rewritten.Split(resource).Length - 1);
        Assert.Equal(4, rewritten.Split(prefix + resource).Length - 1);
        Assert.Equal(4, broker.ResourceCount("session1"));
        var key = rewritten.Split('\n').First(line => line.StartsWith(prefix, StringComparison.Ordinal)).Split('/').Last();
        Assert.True(broker.TryResolve("session1", key, out var path));
        Assert.StartsWith("/api/hls/abc123/", path, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => broker.Rewrite(
            "session2", "/api/hls/abc123/playlist.m3u8", "#EXTM3U\nhttps://attacker.invalid/asset.m4s\n", new PathString(prefix)));
    }

    [Fact]
    public async Task RingRestartTargetsOnlyApprovedSwitchAndRequiresAcknowledgedOffThenOn()
    {
        var paths = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n#EXT-X-VERSION:7\nplaylist.m3u8\n") };
        }))
        { BaseAddress = new Uri("http://supervisor/core/api/") };
        var commands = new Commands();
        var options = new HomeAssistantMediaOptions { AllowRingCommands = true };
        options.RingStreamEntities["sample-camera-02"] = "camera.sample_camera_02_stream";
        var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, commands, options, (_, _) => Task.FromResult(true));

        Assert.True(await transport.ActivateRingAsync("sample-camera-02", CancellationToken.None));
        Assert.NotNull(await transport.FetchHlsAsync("sample-camera-02", CancellationToken.None));
        Assert.True(await transport.RestartRingAsync("sample-camera-02", CancellationToken.None));
        Assert.False(await transport.RestartRingAsync("sample-camera-02", CancellationToken.None));
        Assert.Equal(["switch.sample_camera_02_live_stream:on", "switch.sample_camera_02_live_stream:off", "switch.sample_camera_02_live_stream:on"], commands.Switches);
        await transport.ReleaseCameraAsync("sample-camera-02", CancellationToken.None);
        Assert.Equal("switch.sample_camera_02_live_stream:off", commands.Switches.Last());
        Assert.False(await transport.RestartRingAsync("sample-camera-01", CancellationToken.None));
    }

    [Fact]
    public async Task CleanupWaitsForInFlightOwnershipBeforeDisposal()
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK)
        { Content = new StringContent("#EXTM3U\nplaylist.m3u8\n") }))
        { BaseAddress = new Uri("http://supervisor/core/api/") };
        var commands = new BlockingCommands();
        var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, commands);
        var fetch = transport.FetchHlsAsync("sample-camera-01", CancellationToken.None).AsTask();
        await commands.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var cleanup = transport.CleanupAsync(_ => false, CancellationToken.None);
        transport.Dispose();
        commands.Continue.TrySetResult();
        await fetch;
        await cleanup;
        await transport.CleanupAsync(_ => false, CancellationToken.None);
        transport.Dispose();
    }

    [Fact]
    public async Task OptedInRingReadDoesNotActivateAnUnownedCamera()
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK)
        { Content = new StringContent("#EXTM3U\nplaylist.m3u8\n") }))
        { BaseAddress = new Uri("http://supervisor/core/api/") };
        var commands = new Commands();
        var options = new HomeAssistantMediaOptions { AllowRingCommands = true };
        options.RingStreamEntities["sample-camera-02"] = "camera.sample_camera_02_stream";
        using var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, commands, options);
        Assert.Null(await transport.FetchHlsAsync("sample-camera-02", CancellationToken.None));
        Assert.Empty(commands.Switches);
    }

    private sealed class BlockingCommands : IHomeAssistantMediaCommands
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<string?> GetStreamAsync(string entityId, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Continue.Task.WaitAsync(cancellationToken);
            return "/api/hls/abc123/master_playlist.m3u8";
        }
        public Task<bool?> GetSwitchAsync(string entityId, CancellationToken cancellationToken) => Task.FromResult<bool?>(false);
        public Task<bool> SetSwitchAsync(string entityId, bool enabled, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    [Fact]
    public async Task ConcurrentCleanupAndRingOwnershipReleaseStopExactlyOnce()
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK)))
        { BaseAddress = new Uri("http://supervisor/core/api/") };
        var commands = new Commands();
        var options = new HomeAssistantMediaOptions { AllowRingCommands = true };
        options.RingStreamEntities["sample-camera-02"] = "camera.sample_camera_02_stream";
        using var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, commands, options);
        Assert.True(await transport.ActivateRingAsync("sample-camera-02", CancellationToken.None));
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => transport.CleanupAsync(_ => false, CancellationToken.None)));
        Assert.Equal(["switch.sample_camera_02_live_stream:on", "switch.sample_camera_02_live_stream:off"], commands.Switches);
    }

    [Fact]
    public async Task InFlightCleanupRetainsOwnedStopAcrossConcurrentDispose()
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.OK)))
        { BaseAddress = new Uri("http://supervisor/core/api/") };
        var commands = new Commands();
        var options = new HomeAssistantMediaOptions { AllowRingCommands = true };
        options.RingStreamEntities["sample-camera-02"] = "camera.sample_camera_02_stream";
        var transport = new HomeAssistantMediaTransport(http, TimeProvider.System, commands, options);
        Assert.True(await transport.ActivateRingAsync("sample-camera-02", CancellationToken.None));
        await transport.CleanupAsync(_ => { transport.Dispose(); return false; }, CancellationToken.None);
        Assert.Equal(["switch.sample_camera_02_live_stream:on", "switch.sample_camera_02_live_stream:off"], commands.Switches);
    }

    [Fact]
    public void PersistentHlsRetainsCurrentWindowWithoutExhaustingResourceCapacity()
    {
        var broker = new HlsManifestBroker();
        string? latest = null;
        for (var sequence = 0; sequence < 600; sequence++)
        {
            latest = broker.Rewrite("persistent", "/api/hls/abc123/playlist.m3u8",
                $"#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\nsegment/{sequence}.m4s\n", PathString.Empty);
            Assert.InRange(broker.ResourceCount("persistent"), 1, 256);
        }
        var key = latest!.Split('\n').Single(line => line.StartsWith("/api/", StringComparison.Ordinal)).Split('/').Last();
        Assert.True(broker.TryResolve("persistent", key, out var path));
        Assert.Equal("/api/hls/abc123/segment/599.m4s", path);
    }

    private sealed class Commands : IHomeAssistantMediaCommands
    {
        public List<string> Entities { get; } = [];
        public List<string> Switches { get; } = [];
        public Task<string?> GetStreamAsync(string entityId, CancellationToken cancellationToken)
        {
            Entities.Add(entityId);
            return Task.FromResult<string?>("/api/hls/abc123/master_playlist.m3u8");
        }
        public Task<bool?> GetSwitchAsync(string entityId, CancellationToken cancellationToken) => Task.FromResult<bool?>(false);
        public Task<bool> SetSwitchAsync(string entityId, bool enabled, CancellationToken cancellationToken)
        {
            Switches.Add(entityId + (enabled ? ":on" : ":off"));
            return Task.FromResult(true);
        }
    }

    private sealed class StallingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(handle(request));
    }
}
