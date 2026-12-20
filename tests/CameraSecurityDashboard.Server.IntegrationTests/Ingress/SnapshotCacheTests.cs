using System.Net;
using System.Net.Http.Json;
using CameraSecurityDashboard.Infrastructure.Media;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using CameraSecurityDashboard.Server.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>
/// The shared last-good snapshot cache behind snapshot-only tiles: one fetch per camera and size however many viewers ask,
/// a failed refresh keeps the last image with its true age, and the tile endpoint needs no media session.
/// </summary>
public sealed class SnapshotCacheTests
{
    [Fact]
    public async Task AFreshSnapshotIsSharedAndAStaleOneIsFetchedAgain()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var transport = new CountingTransport(clock);
        var cache = new SnapshotCache(transport, clock);

        var first = await cache.GetAsync("sample-camera-01", 320, CancellationToken.None);
        var second = await cache.GetAsync("sample-camera-01", 320, CancellationToken.None);
        Assert.Same(first, second);
        Assert.Equal(1, transport.Fetches);
        Assert.Equal([320], transport.Widths.Distinct());

        clock.Advance(SnapshotCache.FreshFor);
        var third = await cache.GetAsync("sample-camera-01", 320, CancellationToken.None);
        Assert.Equal(2, transport.Fetches);
        Assert.NotEqual(first!.ETag, third!.ETag);
    }

    [Fact]
    public async Task ConcurrentViewersShareOneFetch()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var transport = new CountingTransport(clock) { Gate = new TaskCompletionSource() };
        var cache = new SnapshotCache(transport, clock);

        var requests = Enumerable.Range(0, 5).Select(_ => cache.GetAsync("sample-camera-05", null, CancellationToken.None).AsTask()).ToArray();
        transport.Gate.SetResult();
        var results = await Task.WhenAll(requests);

        Assert.Equal(1, transport.Fetches);
        Assert.All(results, result => Assert.Same(results[0], result));
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheLastGoodImageWithItsTrueAge()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var transport = new CountingTransport(clock);
        var cache = new SnapshotCache(transport, clock);
        var good = await cache.GetAsync("sample-camera-07", 320, CancellationToken.None);

        transport.Fail = true;
        clock.Advance(TimeSpan.FromMinutes(5));
        var after = await cache.GetAsync("sample-camera-07", 320, CancellationToken.None);

        Assert.Same(good, after);
        Assert.Equal(MutableTimeProvider.Epoch, after!.ObservedAt);
        Assert.Equal(2, transport.Fetches);
    }

    [Fact]
    public async Task OnlyRecentlyWatchedStaleEntriesAreRefreshedInTheBackground()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var transport = new CountingTransport(clock);
        var cache = new SnapshotCache(transport, clock);
        _ = await cache.GetAsync("sample-camera-01", 320, CancellationToken.None);
        _ = await cache.GetAsync("sample-camera-05", 320, CancellationToken.None);

        clock.Advance(SnapshotCache.FreshFor);
        _ = await cache.GetAsync("sample-camera-01", 320, CancellationToken.None);
        clock.Advance(SnapshotCache.WatchedFor - TimeSpan.FromSeconds(1));
        await cache.RefreshWatchedAsync();
        Assert.Equal(4, transport.Fetches);

        clock.Advance(SnapshotCache.WatchedFor);
        await cache.RefreshWatchedAsync();
        Assert.Equal(4, transport.Fetches);
    }

    [Fact]
    public async Task TheTileEndpointServesTheCachedImageWithAgeAndETagAndRevalidates()
    {
        var transport = new CountingTransport(TimeProvider.System);
        await using var factory = new IngressFactory(configure: services =>
        {
            services.RemoveAll<IAllowlistedMediaTransport>();
            services.AddSingleton<IAllowlistedMediaTransport>(transport);
        });
        using var client = factory.CreateIngressClient(browser: false);

        using var response = await client.GetAsync("/api/v1/cameras/sample-camera-01/snapshot?width=320");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal([1, 2, 3], await response.Content.ReadAsByteArrayAsync());
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true });
        Assert.True(response.Headers.Contains("X-Snapshot-Age"));
        var etag = response.Headers.ETag!.Tag;

        using var revalidation = new HttpRequestMessage(HttpMethod.Get, "/api/v1/cameras/sample-camera-01/snapshot?width=320");
        revalidation.Headers.TryAddWithoutValidation("If-None-Match", etag);
        using var notModified = await client.SendAsync(revalidation);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Equal(1, transport.Fetches);
    }

    [Theory]
    [InlineData("/api/v1/cameras/not-a-camera/snapshot?width=320")]
    [InlineData("/api/v1/cameras/sample-camera-01/snapshot?width=999")]
    public async Task OnlyConfiguredCamerasAtTheTileOrFullSizeAreServed(string path)
    {
        var transport = new CountingTransport(TimeProvider.System);
        await using var factory = new IngressFactory(configure: services =>
        {
            services.RemoveAll<IAllowlistedMediaTransport>();
            services.AddSingleton<IAllowlistedMediaTransport>(transport);
        });
        using var client = factory.CreateIngressClient(browser: false);

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, transport.Fetches);
    }

    [Fact]
    public async Task ACameraWithNoSnapshotIsUnavailableNotAServerFault()
    {
        var transport = new CountingTransport(TimeProvider.System) { Fail = true };
        await using var factory = new IngressFactory(configure: services =>
        {
            services.RemoveAll<IAllowlistedMediaTransport>();
            services.AddSingleton<IAllowlistedMediaTransport>(transport);
        });
        using var client = factory.CreateIngressClient(browser: false);

        using var response = await client.GetAsync("/api/v1/cameras/sample-camera-05/snapshot?width=320");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task ExhaustedMediaCapacityIsA503WithAClearMessageNotAnUnhandledFault()
    {
        await using var factory = new IngressFactory(configure: services =>
        {
            services.RemoveAll<BoundedMediaSessionBroker>();
            services.AddSingleton(new BoundedMediaSessionBroker(["sample-camera-01", "sample-camera-05"], 1, TimeProvider.System));
        });
        using var client = factory.CreateIngressClient();

        using var first = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" });
        using var second = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-05" });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.Contains("in use by other viewers", await second.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private sealed class CountingTransport(TimeProvider clock) : IAllowlistedMediaTransport
    {
        private int _fetches;
        public int Fetches => Volatile.Read(ref _fetches);
        public List<int?> Widths { get; } = [];
        public bool Fail { get; set; }
        public TaskCompletionSource? Gate { get; init; }

        public async ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, int? width, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _fetches);
            lock (Widths) Widths.Add(width);
            if (Gate is not null) await Gate.Task;
            return Fail ? null : new MediaTransportPayload([1, 2, 3], "image/jpeg", clock.GetUtcNow());
        }

        public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken) =>
            FetchSnapshotAsync(cameraId, null, cancellationToken);

        public ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }
}
