using SkiaSharp;

namespace CameraSecurityDashboard.Server.Media;

/// <summary>Fits a fetched snapshot to the width a tile asked for.</summary>
public interface ISnapshotScaler
{
    /// <summary>
    /// Returns the payload unchanged when it is already tile-sized (no wider than <paramref name="width"/>, or within the
    /// pass-through byte budget) or its header cannot be read (served as before), a smaller JPEG with the same aspect ratio when it is wider, and throws
    /// <see cref="InvalidDataException"/> when a wider image is too large to decode safely or cannot be decoded in full.
    /// </summary>
    ValueTask<MediaTransportPayload> FitAsync(MediaTransportPayload payload, int width, CancellationToken cancellationToken);
}

/// <summary>
/// Server-side downscale for cameras that ignore Home Assistant's <c>camera_proxy?width=</c> (Reolink returns 3840 x 2160
/// frames of 0.6-2 MB). An image already tile-sized is passed through byte for byte: no wider than the request, or within
/// <see cref="PassThroughBytes"/> (Ring answers with a 640 x 360 frame of 17-32 KB, which is left alone). A larger, wider
/// JPEG is decoded at the smallest libjpeg DCT scale that still covers the target, then resampled to the exact width and
/// re-encoded. Decoded pixels are capped and at most two scales run at once, so a huge or hostile image cannot exhaust
/// memory or starve the request threads.
/// </summary>
public sealed class SkiaSnapshotScaler : ISnapshotScaler, IDisposable
{
    /// <summary>An image this small is already a tile, whatever its width, and is served unchanged.</summary>
    public const int PassThroughBytes = 60 * 1024;

    /// <summary>The largest source the scaler will decode: 8K UHD is 33.2 MP.</summary>
    public const long MaximumSourcePixels = 40_000_000;

    /// <summary>The tallest output allowed, so a very narrow, very tall source cannot produce a huge tile.</summary>
    public const int MaximumOutputHeight = 4096;

    public const int JpegQuality = 80;

    private readonly SemaphoreSlim _concurrency = new(2, 2);

    public async ValueTask<MediaTransportPayload> FitAsync(MediaTransportPayload payload, int width, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        if (payload.Content.Length <= PassThroughBytes) return payload;
        await _concurrency.WaitAsync(cancellationToken);
        try
        {
            return Fit(payload, width);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    public void Dispose() => _concurrency.Dispose();

    private static MediaTransportPayload Fit(MediaTransportPayload payload, int width)
    {
        using var data = SKData.CreateCopy(payload.Content);
        using var codec = SKCodec.Create(data);
        if (codec is null) return payload;
        var source = codec.Info;
        if (source.Width <= width) return payload;
        if (source.Width <= 0 || source.Height <= 0 || (long)source.Width * source.Height > MaximumSourcePixels)
            throw new InvalidDataException("The snapshot is too large to scale.");

        var height = (int)Math.Max(1, Math.Round((double)source.Height * width / source.Width, MidpointRounding.AwayFromZero));
        if (height > MaximumOutputHeight) throw new InvalidDataException("The scaled snapshot would be too tall.");

        var decodeSize = DecodeSize(codec, width);
        var decodeInfo = new SKImageInfo(decodeSize.Width, decodeSize.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var decoded = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, decoded.GetPixels());
        if (result is not SKCodecResult.Success) throw new InvalidDataException($"The snapshot could not be decoded ({result}).");

        using var scaled = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (!decoded.ScalePixels(scaled, new SKSamplingOptions(SKCubicResampler.Mitchell)))
            throw new InvalidDataException("The snapshot could not be scaled.");
        using var image = SKImage.FromBitmap(scaled);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, JpegQuality)
            ?? throw new InvalidDataException("The scaled snapshot could not be encoded.");
        return payload with { Content = encoded.ToArray(), ContentType = "image/jpeg" };
    }

    /// <summary>The smallest size the codec can decode natively (1/2, 1/4, 1/8 for JPEG) that is still at least as wide as the target.</summary>
    private static SKSizeI DecodeSize(SKCodec codec, int width)
    {
        var best = codec.Info.Size;
        foreach (var scale in new[] { 0.5f, 0.25f, 0.125f })
        {
            var candidate = codec.GetScaledDimensions(scale);
            if (candidate.Width >= width && candidate.Width < best.Width) best = candidate;
        }
        return best;
    }
}
