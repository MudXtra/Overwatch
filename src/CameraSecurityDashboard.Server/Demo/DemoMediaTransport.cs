using CameraSecurityDashboard.Server.Media;
using SkiaSharp;

namespace CameraSecurityDashboard.Server.Demo;

/// <summary>
/// Serves the demo cameras from frames drawn locally with SkiaSharp: licence-clean by construction, no network
/// and no Home Assistant involvement. Each camera gets a stable synthetic scene plus the current time, so tiles
/// visibly refresh. HLS is never offered (<see cref="FetchHlsAsync"/> is null), which keeps every demo payload on
/// the plain snapshot path.
/// </summary>
public sealed class DemoMediaTransport(TimeProvider timeProvider) : IAllowlistedMediaTransport
{
    private const int FrameWidth = 1280;
    private const int FrameHeight = 720;
    private const int JpegQuality = 80;

    public ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken) =>
        FetchSnapshotAsync(cameraId, cancellationToken);

    public ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<MediaTransportPayload?>(null);

    public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken)
    {
        var camera = DemoCameraCatalog.Cameras.FirstOrDefault(item => item.Id == cameraId);
        if (camera is null)
        {
            return ValueTask.FromResult<MediaTransportPayload?>(null);
        }

        var observedAt = timeProvider.GetUtcNow();
        return ValueTask.FromResult<MediaTransportPayload?>(new(
            RenderFrame(camera.Name ?? camera.Id, cameraId, observedAt), "image/jpeg", observedAt));
    }

    public ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    private static byte[] RenderFrame(string cameraName, string cameraId, DateTimeOffset observedAt)
    {
        // A stable per-camera hue keeps each demo camera recognizable across frames and screenshots.
        var hue = Math.Abs(StableHash(cameraId)) % 360;
        using var bitmap = new SKBitmap(new SKImageInfo(FrameWidth, FrameHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColor.FromHsl(hue, 35, 16));

            using var paint = new SKPaint();
            paint.IsAntialias = true;

            // Sky band and ground band give the frame a scene-like horizon.
            paint.Color = SKColor.FromHsl(hue, 30, 24);
            canvas.DrawRect(0, 0, FrameWidth, FrameHeight * 0.55f, paint);
            paint.Color = SKColor.FromHsl(hue, 25, 12);
            canvas.DrawRect(0, FrameHeight * 0.55f, FrameWidth, FrameHeight * 0.45f, paint);

            // Simple building silhouettes, deterministic per camera.
            paint.Color = SKColor.FromHsl(hue, 20, 8);
            for (var index = 0; index < 5; index++)
            {
                var seed = Math.Abs(StableHash($"{cameraId}:{index}"));
                var width = 120 + seed % 140;
                var height = 120 + seed / 7 % 220;
                var left = index * (FrameWidth / 5f) + seed % 40;
                canvas.DrawRect(left, FrameHeight * 0.55f - height, width, height, paint);
            }

            // A soft "spotlight" circle adds depth without any external asset.
            paint.Color = SKColor.FromHsl(hue, 45, 38).WithAlpha(70);
            canvas.DrawCircle(FrameWidth * 0.72f, FrameHeight * 0.3f, 130, paint);

            using var labelFont = new SKFont(SKTypeface.Default, 44);
            using var clockFont = new SKFont(SKTypeface.Default, 36);
            using var tagFont = new SKFont(SKTypeface.Default, 30);
            paint.Color = SKColors.White;
            canvas.DrawText(cameraName, 32, 64, SKTextAlign.Left, labelFont, paint);
            canvas.DrawText(
                observedAt.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture),
                32, FrameHeight - 36, SKTextAlign.Left, clockFont, paint);
            paint.Color = SKColors.White.WithAlpha(200);
            canvas.DrawText("DEMO", FrameWidth - 32, 56, SKTextAlign.Right, tagFont, paint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, JpegQuality)
            ?? throw new InvalidOperationException("The demo frame could not be encoded.");
        return encoded.ToArray();
    }

    /// <summary>A process-independent hash: string.GetHashCode is randomized per run and would move the scenes around.</summary>
    private static int StableHash(string value)
    {
        unchecked
        {
            var hash = 23;
            foreach (var character in value)
            {
                hash = hash * 31 + character;
            }

            return hash;
        }
    }
}
