namespace CameraSecurityDashboard.Infrastructure.Files;

public sealed record StoredSnapshot(string MediaId, string FileName);

public sealed class OpaqueSnapshotStore
{
    private readonly SnapshotStorageOwnership _ownership;

    public OpaqueSnapshotStore(string root) : this(new SnapshotStorageOwnership(root)) { }

    public OpaqueSnapshotStore(SnapshotStorageOwnership ownership) => _ownership = ownership;

    public string RootPath => _ownership.RootPath;

    public async ValueTask<StoredSnapshot> SaveAsync(
        string cameraId,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cameraId);
        var mediaId = Guid.NewGuid().ToString("N");
        var fileName = $"{mediaId}.jpg";
        await _ownership.WriteNewFileAsync(
            _ownership.Resolve(fileName), content, cancellationToken);
        return new(mediaId, fileName);
    }

    public ValueTask<byte[]> ReadAsync(
        string mediaId,
        CancellationToken cancellationToken = default) =>
        ReadAsync(mediaId, 5 * 1024 * 1024, cancellationToken);

    public async ValueTask<byte[]> ReadAsync(
        string mediaId,
        int maximumBytes,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParseExact(mediaId, "N", out _))
        {
            throw new ArgumentException("Media identifiers must be opaque GUID values.", nameof(mediaId));
        }

        var fileName = $"{mediaId}.jpg";
        var rootPath = _ownership.Resolve(fileName);
        _ownership.EnsureOwnedPath(rootPath);
        var path = File.Exists(rootPath)
            ? rootPath
            : _ownership.Resolve(SnapshotStorageLayout.ManagedRelativePath(fileName));
        return await _ownership.ReadOwnedFileAsync(path, cancellationToken, maximumBytes);
    }
}
