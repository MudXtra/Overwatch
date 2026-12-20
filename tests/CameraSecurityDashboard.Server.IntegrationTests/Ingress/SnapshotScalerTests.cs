using System.Buffers.Binary;
using CameraSecurityDashboard.Server.Media;
using SkiaSharp;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>
/// Server-side tile downscale: Reolink cameras ignore <c>camera_proxy?width=</c> and return full frames, so the app fits
/// wider images to the tile width itself. Images already within the width (Ring) pass through untouched; damaged or
/// oversized images fail safe instead of reaching the tile.
/// </summary>
public sealed class SnapshotScalerTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 11, 14, 23, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AReolinkSizedFrameIsScaledToTheTileWidthWithItsAspectRatio()
    {
        var source = Jpeg(3840, 2160);
        var fitted = await new SkiaSnapshotScaler().FitAsync(Payload(source), 320, CancellationToken.None);

        using var codec = SKCodec.Create(SKData.CreateCopy(fitted.Content));
        Assert.Equal(new SKSizeI(320, 180), codec.Info.Size);
        Assert.Equal("image/jpeg", fitted.ContentType);
        Assert.Equal(ObservedAt, fitted.ObservedAt);
        Assert.True(fitted.Content.Length <= 60 * 1024, $"tile is {fitted.Content.Length} bytes");
        Assert.True(fitted.Content.Length < source.Length / 10);
    }

    [Fact]
    public async Task ARingSizedImageIsPassedThroughByteForByte()
    {
        var payload = Payload(Jpeg(320, 180));
        var fitted = await new SkiaSnapshotScaler().FitAsync(payload, 320, CancellationToken.None);
        Assert.Same(payload, fitted);
    }

    [Fact]
    public async Task ARingFrameWiderThanTheTileButWithinTheByteBudgetIsPassedThroughByteForByte()
    {
        // Ring answers camera_proxy?width=320 with a 640 x 360 frame of 17-32 KB: already tile-sized, so it is left alone.
        var payload = Payload(Jpeg(640, 360, quality: 75, noise: 4));
        Assert.True(payload.Content.Length <= SkiaSnapshotScaler.PassThroughBytes);
        Assert.Same(payload, await new SkiaSnapshotScaler().FitAsync(payload, 320, CancellationToken.None));
    }

    [Fact]
    public async Task AWideFrameOverTheByteBudgetIsScaled()
    {
        var source = Jpeg(1280, 720);
        Assert.True(source.Length > SkiaSnapshotScaler.PassThroughBytes, $"fixture is {source.Length} bytes");
        var fitted = await new SkiaSnapshotScaler().FitAsync(Payload(source), 320, CancellationToken.None);
        using var codec = SKCodec.Create(SKData.CreateCopy(fitted.Content));
        Assert.Equal(new SKSizeI(320, 180), codec.Info.Size);
    }

    [Fact]
    public async Task ANarrowerImageIsNeverEnlarged()
    {
        var payload = Payload(Jpeg(200, 150, quality: 100, noise: 120));
        Assert.Same(payload, await new SkiaSnapshotScaler().FitAsync(payload, 320, CancellationToken.None));
    }

    [Fact]
    public async Task BytesWhoseHeaderCannotBeReadArePassedThroughAsBefore()
    {
        var payload = Payload([1, 2, 3]);
        Assert.Same(payload, await new SkiaSnapshotScaler().FitAsync(payload, 320, CancellationToken.None));
    }

    [Fact]
    public async Task ATruncatedWideImageFailsSafe()
    {
        var source = Jpeg(3840, 2160);
        var truncated = source[..(source.Length / 2)];
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new SkiaSnapshotScaler().FitAsync(Payload(truncated), 320, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task AnImageBeyondThePixelLimitIsRefusedBeforeDecoding()
    {
        // A PNG declaring 20000 x 20000 (400 MP) with almost no pixel data: refused from the header alone.
        var payload = Payload(PngHeader(20_000, 20_000), "image/png");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new SkiaSnapshotScaler().FitAsync(payload, 320, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task AVeryTallNarrowImageIsRefusedRatherThanProducingAHugeTile()
    {
        var payload = Payload(PngHeader(400, 60_000), "image/png");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new SkiaSnapshotScaler().FitAsync(payload, 320, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ManyConcurrentScalesAllComplete()
    {
        var scaler = new SkiaSnapshotScaler();
        var source = Jpeg(2560, 1440);
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => scaler.FitAsync(Payload(source), 320, CancellationToken.None).AsTask()));
        Assert.All(results, result => Assert.True(result.Content.Length < source.Length));
    }

    [Fact]
    public async Task TheSnapshotCacheServesTheScaledTileAndLeavesFullSizeAlone()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var source = Jpeg(3840, 2160);
        var cache = new SnapshotCache(new FixedTransport(() => Payload(source)), clock, new SkiaSnapshotScaler());

        var tile = await cache.GetAsync("sample-camera-01", 320, CancellationToken.None);
        var full = await cache.GetAsync("sample-camera-01", null, CancellationToken.None);

        using var codec = SKCodec.Create(SKData.CreateCopy(tile!.Content));
        Assert.Equal(320, codec.Info.Width);
        Assert.Equal(source, full!.Content);
    }

    [Fact]
    public async Task ADamagedRefreshKeepsTheLastGoodTileAndADamagedFirstFetchIsUnavailable()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var source = Jpeg(3840, 2160);
        var damaged = false;
        var cache = new SnapshotCache(
            new FixedTransport(() => Payload(damaged ? source[..(source.Length / 2)] : source)), clock, new SkiaSnapshotScaler());

        var good = await cache.GetAsync("sample-camera-01", 320, CancellationToken.None);
        damaged = true;
        clock.Advance(SnapshotCache.FreshFor);
        Assert.Same(good, await cache.GetAsync("sample-camera-01", 320, CancellationToken.None));

        var fresh = new SnapshotCache(new FixedTransport(() => Payload(source[..(source.Length / 2)])), clock, new SkiaSnapshotScaler());
        Assert.Null(await fresh.GetAsync("sample-camera-03", 320, CancellationToken.None));
    }

    private static MediaTransportPayload Payload(byte[] content, string type = "image/jpeg") => new(content, type, ObservedAt);

    /// <summary>A camera-like frame: smooth gradients with sensor-style noise, so its JPEG size is realistic.</summary>
    private static byte[] Jpeg(int width, int height, int quality = 92, int noise = 12)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var random = new Random(width * 31 + height);
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var grain = random.Next(-noise, noise + 1);
                pixels[i] = (byte)Math.Clamp(x * 255 / width + grain, 0, 255);
                pixels[i + 1] = (byte)Math.Clamp(y * 255 / height + grain, 0, 255);
                pixels[i + 2] = (byte)Math.Clamp(128 + (int)(60 * Math.Sin(x / 37.0) * Math.Cos(y / 23.0)) + grain, 0, 255);
                pixels[i + 3] = 255;
            }
        }
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

    /// <summary>
    /// A PNG that declares the given size: a valid IHDR, one tiny IDAT (far too little data), IEND, then trailing padding so
    /// the payload is over the pass-through byte budget and reaches the size checks.
    /// </summary>
    private static byte[] PngHeader(int width, int height)
    {
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // truecolour
        var bytes = new List<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        AddChunk(bytes, "IHDR", ihdr);
        AddChunk(bytes, "IDAT", [0x78, 0x9C, 0x63, 0x00, 0x00]);
        AddChunk(bytes, "IEND", []);
        bytes.AddRange(new byte[SkiaSnapshotScaler.PassThroughBytes]);
        return [.. bytes];
    }

    private static void AddChunk(List<byte> bytes, string type, byte[] data)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        bytes.AddRange(length);
        var crcInput = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        bytes.AddRange(crcInput);
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(crcInput));
        bytes.AddRange(crc);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private sealed class FixedTransport(Func<MediaTransportPayload> next) : IAllowlistedMediaTransport
    {
        public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, int? width, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(next());

        public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken) =>
            FetchSnapshotAsync(cameraId, null, cancellationToken);

        public ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }
}
