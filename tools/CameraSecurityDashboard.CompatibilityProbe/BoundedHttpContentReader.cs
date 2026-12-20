using System.Text;

namespace CameraSecurityDashboard.CompatibilityProbe;

internal static class BoundedHttpContentReader
{
    internal const int MaximumBytes = 256 * 1024;
    internal const int MaximumMetadataBytes = 1024 * 1024;

    internal static async Task<byte[]> ReadBytesAsync(
        HttpContent content,
        CancellationToken cancellationToken,
        int maximumBytes = MaximumBytes)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Headers.ContentLength > maximumBytes)
        {
            throw new InvalidOperationException("Home Assistant returned an oversized response; response details were not retained.");
        }

        await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var destination = new MemoryStream(Math.Min((int)(content.Headers.ContentLength ?? 0), maximumBytes));
        var buffer = new byte[8192];
        while (destination.Length <= maximumBytes)
        {
            var remaining = maximumBytes + 1 - (int)destination.Length;
            var read = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return destination.ToArray();
            }

            destination.Write(buffer, 0, read);
        }

        throw new InvalidOperationException("Home Assistant returned an oversized response; response details were not retained.");
    }

    internal static async Task<string> ReadStringAsync(
        HttpContent content,
        CancellationToken cancellationToken,
        int maximumBytes = MaximumBytes) =>
        Encoding.UTF8.GetString(await ReadBytesAsync(content, cancellationToken, maximumBytes).ConfigureAwait(false));
}
