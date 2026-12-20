using System.Security.Cryptography;
using System.Text;

namespace CameraSecurityDashboard.Infrastructure.Files;

public static class SnapshotStorageLayout
{
    public static bool IsCanonicalOpaqueIdentity(string mediaId, string fileName) =>
        Guid.TryParseExact(mediaId, "N", out var parsed) &&
        string.Equals(mediaId, parsed.ToString("N"), StringComparison.Ordinal) &&
        string.Equals(fileName, $"{mediaId}.jpg", StringComparison.Ordinal);

    public static string ManagedRelativePath(string fileName)
    {
        if (!string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal))
        {
            throw new ArgumentException("Snapshot names must be opaque file names.", nameof(fileName));
        }

        var shard = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fileName)))[..2];
        return Path.Combine(".managed", shard, fileName);
    }
}
