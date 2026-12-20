using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CameraSecurityDashboard.Infrastructure.Files;

public interface ISnapshotDirectorySync
{
    void Sync(SafeFileHandle directory, string operation);
}

public sealed class SnapshotStorageOwnership : IDisposable
{
    private const int AtFdcwd = -100;
    private const int AtEmptyPath = 0x1000;
    private const int AtSymlinkNoFollow = 0x100;
    private const int OpenReadOnly = 0;
    private const int OpenReadWrite = 2;
    private const int OpenDirectory = 0x10000;
    private const int OpenNoFollow = 0x20000;
    private const int OpenCloseOnExec = 0x80000;
    private const int OpenTemporaryFile = 0x410000;
    private const uint StatxType = 0x0001;
    private const uint StatxMode = 0x0002;
    private const uint StatxNlink = 0x0004;
    private const uint StatxUid = 0x0008;
    private const ushort DirectoryType = 0x4000;
    private const ushort FileTypeMask = 0xf000;
    private const ushort GroupOtherWrite = 0x0012;
    private const uint PrivateDirectoryMode = 448;
    private const uint PrivateFileMode = 384;
    private readonly SafeFileHandle _rootHandle;
    private readonly ISnapshotDirectorySync _directorySync;

    public SnapshotStorageOwnership(string root) : this(root, LinuxSnapshotDirectorySync.Instance)
    {
    }

    public SnapshotStorageOwnership(string root, ISnapshotDirectorySync directorySync)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException(
                "Snapshot storage requires the Linux handle-relative ownership implementation.");
        }

        _directorySync = directorySync ?? throw new ArgumentNullException(nameof(directorySync));
        RootPath = Path.GetFullPath(root);
        _rootHandle = EstablishRootHandle(RootPath);
    }

    public string RootPath { get; }

    public string Resolve(string relativePath)
    {
        if (Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException("Snapshot paths must be relative to the opaque storage root.");
        }

        var path = Path.GetFullPath(Path.Combine(RootPath, relativePath));
        _ = GetRelativeComponents(path);
        return path;
    }

    public void EnsureOwnedPath(string path)
    {
        var components = GetRelativeComponents(path);
        if (components.Length == 0)
        {
            ValidatePrivateDirectoryHandle(_rootHandle, requireCurrentOwner: true);
            return;
        }

        using var parent = OpenParent(components, createDirectories: false, allowMissing: true);
        if (parent is null)
        {
            return;
        }
        using var entry = TryOpenEntry(parent, components[^1]);
        if (entry is not null)
        {
            EnsureSingleLink(entry);
        }
    }

    public void EnsureDirectory(string path)
    {
        var components = GetRelativeComponents(path);
        using var directory = OpenDirectoryPath(components, createDirectories: true);
        ValidatePrivateDirectoryHandle(directory, requireCurrentOwner: true);
    }

    public async ValueTask WriteNewFileAsync(
        string path,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var components = GetRelativeComponents(path);
        if (components.Length == 0)
        {
            throw new InvalidDataException("A snapshot file name is required.");
        }
        using var parent = OpenParent(components, createDirectories: true, allowMissing: false)!;
        await WriteAnonymousAndLinkAsync(parent, components[^1], content, cancellationToken);
    }

    public async ValueTask<byte[]> ReadOwnedFileAsync(
        string path,
        CancellationToken cancellationToken,
        int maximumBytes = 5 * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 1);
        var components = GetRelativeComponents(path);
        using var parent = OpenParent(components, createDirectories: false, allowMissing: false)!;
        using var handle = OpenEntry(parent, components[^1], OpenReadOnly);
        EnsureSingleLink(handle);
        await using var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        if (stream.Length > maximumBytes)
        {
            throw new InvalidDataException("The snapshot exceeds the bounded browser read limit.");
        }
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    public async ValueTask PersistAtomicallyAsync(
        string destinationPath,
        string temporaryPath,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var destination = GetRelativeComponents(destinationPath);
        var temporary = GetRelativeComponents(temporaryPath);
        if (!destination.AsSpan(0, destination.Length - 1)
                .SequenceEqual(temporary.AsSpan(0, temporary.Length - 1)))
        {
            throw new InvalidDataException("Atomic snapshot state files must share one owned parent.");
        }

        using var parent = OpenParent(destination, createDirectories: true, allowMissing: false)!;
        var temporaryExists = false;
        using (var existingTemporary = TryOpenEntry(parent, temporary[^1]))
        {
            if (existingTemporary is not null)
            {
                temporaryExists = true;
                EnsureSingleLink(existingTemporary);
                var existingContent = await ReadHandleAsync(existingTemporary, cancellationToken);
                if (!existingContent.AsSpan().SequenceEqual(content.Span))
                {
                    throw new InvalidDataException("Snapshot storage refused mismatched temporary evidence.");
                }
                _directorySync.Sync(parent, $"publish:{temporary[^1]}");
            }
        }
        if (!temporaryExists)
        {
            await WriteAnonymousAndLinkAsync(parent, temporary[^1], content, cancellationToken);
        }
        using (var destinationEntry = TryOpenEntry(parent, destination[^1]))
        {
            if (destinationEntry is not null)
            {
                EnsureSingleLink(destinationEntry);
            }
        }
        if (NativeMethods.RenameAt2(parent, Utf8(temporary[^1]), parent, Utf8(destination[^1]), 0) != 0)
        {
            throw NativeFailure("Snapshot state replacement failed.");
        }
        _directorySync.Sync(parent, $"replace:{destination[^1]}");
    }

    public void MoveOwnedFile(string sourcePath, string targetPath)
    {
        var source = GetRelativeComponents(sourcePath);
        var target = GetRelativeComponents(targetPath);
        using var sourceParent = OpenParent(source, createDirectories: false, allowMissing: false)!;
        using var targetParent = OpenParent(target, createDirectories: true, allowMissing: false)!;
        using (var sourceEntry = OpenEntry(sourceParent, source[^1], OpenReadOnly))
        {
            EnsureSingleLink(sourceEntry);
        }
        using (var targetEntry = TryOpenEntry(targetParent, target[^1]))
        {
            if (targetEntry is not null)
            {
                EnsureSingleLink(targetEntry);
                throw new InvalidDataException("Snapshot move target already exists.");
            }
        }
        if (NativeMethods.RenameAt2(sourceParent, Utf8(source[^1]), targetParent, Utf8(target[^1]), 1) != 0)
        {
            throw NativeFailure("Snapshot move failed.");
        }
        SyncMoveParents(sourceParent, source, targetParent, target);
    }

    public void DeleteOwnedFile(string path)
    {
        var components = GetRelativeComponents(path);
        using var parent = OpenParent(components, createDirectories: false, allowMissing: true);
        if (parent is null)
        {
            return;
        }
        using var entry = TryOpenEntry(parent, components[^1]);
        if (entry is null)
        {
            _directorySync.Sync(parent, $"delete-recovery:{components[^1]}");
            return;
        }
        EnsureSingleLink(entry);
        if (NativeMethods.UnlinkAt(parent, Utf8(components[^1]), 0) != 0)
        {
            throw NativeFailure("Snapshot deletion failed.");
        }
        _directorySync.Sync(parent, $"delete:{components[^1]}");
    }

    private void SyncMoveParents(
        SafeFileHandle sourceParent,
        string[] source,
        SafeFileHandle targetParent,
        string[] target)
    {
        Exception? failure = null;
        try
        {
            _directorySync.Sync(sourceParent, $"move-source:{source[^1]}");
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        if (!source.AsSpan(0, source.Length - 1).SequenceEqual(target.AsSpan(0, target.Length - 1)))
        {
            try
            {
                _directorySync.Sync(targetParent, $"move-target:{target[^1]}");
            }
            catch (Exception exception) when (failure is not null)
            {
                throw new AggregateException("Snapshot move directory synchronization failed.", failure, exception);
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    public void Dispose() => _rootHandle.Dispose();

    private SafeFileHandle EstablishRootHandle(string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(path);
        var parentPath = Path.GetDirectoryName(normalized);
        var name = Path.GetFileName(normalized);
        if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(name))
        {
            throw new InvalidDataException("Snapshot storage cannot use a filesystem root.");
        }
        if (!Directory.Exists(parentPath))
        {
            throw new DirectoryNotFoundException(
                "The snapshot storage parent must exist before the owned root is established.");
        }

        ValidateAncestors(parentPath);
        using var parent = OpenAbsoluteDirectoryHandle(parentPath);
        var descriptor = NativeMethods.OpenAt(
            parent, Utf8(name), OpenReadOnly | OpenDirectory | OpenNoFollow | OpenCloseOnExec, 0);
        if (descriptor < 0 && Marshal.GetLastPInvokeError() == 2)
        {
            if (NativeMethods.MakeDirectoryAt(parent, Utf8(name), PrivateDirectoryMode) != 0)
            {
                throw NativeFailure("Snapshot root creation failed.");
            }
            _directorySync.Sync(parent, $"root-parent:{name}");
            descriptor = NativeMethods.OpenAt(
                parent, Utf8(name), OpenReadOnly | OpenDirectory | OpenNoFollow | OpenCloseOnExec, 0);
        }
        else if (descriptor >= 0)
        {
            _directorySync.Sync(parent, $"root-parent:{name}");
        }
        if (descriptor < 0)
        {
            throw NativeFailure("Snapshot root handle-relative opening failed.");
        }

        var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        try
        {
            ValidatePrivateDirectoryHandle(handle, requireCurrentOwner: true);
            SecurePrivateDirectoryHandle(handle);
            _directorySync.Sync(handle, $"root-mode:{name}");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private async ValueTask WriteAnonymousAndLinkAsync(
        SafeFileHandle parent,
        string name,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var descriptor = NativeMethods.OpenAt(
            parent, Utf8("."), OpenTemporaryFile | OpenReadWrite | OpenCloseOnExec, PrivateFileMode);
        if (descriptor < 0)
        {
            throw NativeFailure("Anonymous snapshot file creation failed.");
        }
        using var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        await using (var stream = new FileStream(handle, FileAccess.Write, 4096, isAsync: false))
        {
            await stream.WriteAsync(content, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            stream.Flush(flushToDisk: true);
            EnsureSingleLink(handle, expectedLinks: 0);
            if (NativeMethods.LinkAt(handle, [0], parent, Utf8(name), AtEmptyPath) != 0)
            {
                throw NativeFailure("Snapshot publication failed.");
            }
            EnsureSingleLink(handle);
            _directorySync.Sync(parent, $"publish:{name}");
        }
    }

    private static async ValueTask<byte[]> ReadHandleAsync(
        SafeFileHandle handle,
        CancellationToken cancellationToken)
    {
        var duplicate = NativeMethods.Dup(handle);
        if (duplicate < 0)
        {
            throw NativeFailure("Snapshot evidence handle duplication failed.");
        }
        await using var stream = new FileStream(
            new SafeFileHandle(duplicate, ownsHandle: true), FileAccess.Read, 4096, isAsync: false);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    private SafeFileHandle? OpenParent(
        string[] components,
        bool createDirectories,
        bool allowMissing)
    {
        if (components.Length == 0)
        {
            throw new InvalidDataException("A snapshot entry name is required.");
        }
        try
        {
            return OpenDirectoryPath(components[..^1], createDirectories);
        }
        catch (DirectoryNotFoundException) when (allowMissing)
        {
            return null;
        }
    }

    private SafeFileHandle OpenDirectoryPath(string[] components, bool createDirectories)
    {
        var duplicate = NativeMethods.Dup(_rootHandle);
        if (duplicate < 0)
        {
            throw NativeFailure("Snapshot root handle duplication failed.");
        }
        var current = new SafeFileHandle(duplicate, ownsHandle: true);
        try
        {
            foreach (var component in components)
            {
                var next = NativeMethods.OpenAt(
                    current, Utf8(component), OpenReadOnly | OpenDirectory | OpenNoFollow | OpenCloseOnExec, 0);
                if (next < 0 && Marshal.GetLastPInvokeError() == 2 && createDirectories)
                {
                    if (NativeMethods.MakeDirectoryAt(current, Utf8(component), PrivateDirectoryMode) != 0 &&
                        Marshal.GetLastPInvokeError() != 17)
                    {
                        throw NativeFailure("Snapshot directory creation failed.");
                    }
                    _directorySync.Sync(current, $"mkdir:{component}");
                    next = NativeMethods.OpenAt(
                        current, Utf8(component), OpenReadOnly | OpenDirectory | OpenNoFollow | OpenCloseOnExec, 0);
                }
                else if (next >= 0 && createDirectories)
                {
                    _directorySync.Sync(current, $"directory-recovery:{component}");
                }
                if (next < 0)
                {
                    if (Marshal.GetLastPInvokeError() == 2)
                    {
                        throw new DirectoryNotFoundException("An owned snapshot directory does not exist.");
                    }
                    throw NativeFailure("Snapshot directory traversal failed.");
                }
                var nextHandle = new SafeFileHandle(next, ownsHandle: true);
                SecurePrivateDirectoryHandle(nextHandle);
                current.Dispose();
                current = nextHandle;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenAbsoluteDirectoryHandle(string path)
    {
        var root = Path.GetPathRoot(path)!;
        var descriptor = NativeMethods.OpenAt(
            AtFdcwd, Utf8(root), OpenReadOnly | OpenDirectory | OpenNoFollow | OpenCloseOnExec, 0);
        if (descriptor < 0)
        {
            throw NativeFailure("Snapshot root opening failed.");
        }
        var current = new SafeFileHandle(descriptor, ownsHandle: true);
        try
        {
            foreach (var component in path[root.Length..].Split(
                         Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                var next = NativeMethods.OpenAt(
                    current, Utf8(component), OpenReadOnly | OpenDirectory | OpenNoFollow | OpenCloseOnExec, 0);
                if (next < 0)
                {
                    throw NativeFailure("Snapshot root handle-relative opening failed.");
                }
                current.Dispose();
                current = new SafeFileHandle(next, ownsHandle: true);
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenEntry(SafeFileHandle parent, string name, int access)
    {
        var descriptor = NativeMethods.OpenAt(parent, Utf8(name), access | OpenNoFollow | OpenCloseOnExec, 0);
        if (descriptor < 0)
        {
            throw NativeFailure("Owned snapshot entry opening failed.");
        }
        return new SafeFileHandle(descriptor, ownsHandle: true);
    }

    private static SafeFileHandle? TryOpenEntry(SafeFileHandle parent, string name)
    {
        var descriptor = NativeMethods.OpenAt(parent, Utf8(name), OpenReadOnly | OpenNoFollow | OpenCloseOnExec, 0);
        if (descriptor >= 0)
        {
            return new SafeFileHandle(descriptor, ownsHandle: true);
        }
        if (Marshal.GetLastPInvokeError() == 2)
        {
            return null;
        }
        throw NativeFailure("Snapshot entry ownership could not be proven.");
    }

    private string[] GetRelativeComponents(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(fullPath, RootPath, StringComparison.Ordinal) &&
            !fullPath.StartsWith(RootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The snapshot path escaped the opaque storage root.");
        }
        var relative = Path.GetRelativePath(RootPath, fullPath);
        if (relative == ".")
        {
            return [];
        }
        var components = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (components.Any(component => component is "." or ".." || component.Contains(Path.AltDirectorySeparatorChar)))
        {
            throw new InvalidDataException("Snapshot paths must remain beneath the owned root.");
        }
        return components;
    }

    private static void ValidateAncestors(string path)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        ValidateAncestor(current);
        foreach (var component in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            if (!Directory.Exists(current))
            {
                break;
            }
            ValidateAncestor(current);
        }
    }

    private static void ValidateAncestor(string path)
    {
        var status = StatPath(path, StatxType | StatxMode | StatxUid);
        if ((status.Mode & FileTypeMask) != DirectoryType)
        {
            throw new InvalidDataException("Snapshot ancestors must be real directories.");
        }
        var currentUser = NativeMethods.GetEffectiveUserId();
        if (status.UserId != currentUser && status.UserId != 0)
        {
            throw new InvalidDataException("Snapshot ancestors must be owned by the service identity or root.");
        }
    }

    private static void ValidatePrivateDirectoryHandle(SafeFileHandle handle, bool requireCurrentOwner)
    {
        var status = StatHandle(handle, StatxType | StatxMode | StatxUid);
        if ((status.Mode & FileTypeMask) != DirectoryType ||
            requireCurrentOwner && status.UserId != NativeMethods.GetEffectiveUserId() ||
            (status.Mode & GroupOtherWrite) != 0)
        {
            throw new InvalidDataException("Snapshot directory handle is not privately service-owned.");
        }
    }

    private static void SecurePrivateDirectoryHandle(SafeFileHandle handle)
    {
        var status = StatHandle(handle, StatxType | StatxMode | StatxUid);
        if ((status.Mode & FileTypeMask) != DirectoryType ||
            status.UserId != NativeMethods.GetEffectiveUserId())
        {
            throw new InvalidDataException("Snapshot directories must be owned by the service identity.");
        }
        if (NativeMethods.ChangeMode(handle, PrivateDirectoryMode) != 0)
        {
            throw NativeFailure("Snapshot directory permissions could not be secured.");
        }
        ValidatePrivateDirectoryHandle(handle, requireCurrentOwner: true);
    }

    private static void EnsureSingleLink(SafeFileHandle handle, uint expectedLinks = 1)
    {
        var status = StatHandle(handle, StatxNlink);
        if (status.LinkCount != expectedLinks)
        {
            throw new InvalidDataException("Snapshot file link ownership is invalid.");
        }
    }

    private static StatxBuffer StatPath(string path, uint mask)
    {
        var status = default(StatxBuffer);
        if (NativeMethods.Statx(AtFdcwd, Utf8(path), AtSymlinkNoFollow, mask, ref status) != 0 ||
            (status.Mask & mask) != mask)
        {
            throw NativeFailure("Snapshot path metadata could not be proven.");
        }
        return status;
    }

    private static StatxBuffer StatHandle(SafeFileHandle handle, uint mask)
    {
        var status = default(StatxBuffer);
        if (NativeMethods.Statx(handle, [0], AtEmptyPath | AtSymlinkNoFollow, mask, ref status) != 0 ||
            (status.Mask & mask) != mask)
        {
            throw NativeFailure("Snapshot handle metadata could not be proven.");
        }
        return status;
    }

    private static InvalidDataException NativeFailure(string message) =>
        new(message, new Win32Exception(Marshal.GetLastPInvokeError()));

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value + '\0');

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxBuffer
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(20)] public uint UserId;
        [FieldOffset(28)] public ushort Mode;
    }

    private static class NativeMethods
    {
        [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
        internal static extern int OpenAt(int directory, byte[] path, int flags, uint mode);

        [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
        internal static extern int OpenAt(SafeFileHandle directory, byte[] path, int flags, uint mode);

        [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
        internal static extern int MakeDirectoryAt(SafeFileHandle directory, byte[] path, uint mode);

        [DllImport("libc", EntryPoint = "linkat", SetLastError = true)]
        internal static extern int LinkAt(
            SafeFileHandle oldDirectory, byte[] oldPath, SafeFileHandle newDirectory, byte[] newPath, int flags);

        [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
        internal static extern int RenameAt2(
            SafeFileHandle oldDirectory, byte[] oldPath, SafeFileHandle newDirectory, byte[] newPath, uint flags);

        [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
        internal static extern int UnlinkAt(SafeFileHandle directory, byte[] path, int flags);

        [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
        internal static extern int Dup(SafeFileHandle handle);

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        internal static extern int Statx(int directory, byte[] path, int flags, uint mask, ref StatxBuffer status);

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        internal static extern int Statx(
            SafeFileHandle directory, byte[] path, int flags, uint mask, ref StatxBuffer status);

        [DllImport("libc", EntryPoint = "geteuid")]
        internal static extern uint GetEffectiveUserId();

        [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
        internal static extern int ChangeMode(SafeFileHandle handle, uint mode);

        [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
        internal static extern int Sync(SafeFileHandle handle);
    }

    private sealed class LinuxSnapshotDirectorySync : ISnapshotDirectorySync
    {
        internal static LinuxSnapshotDirectorySync Instance { get; } = new();

        public void Sync(SafeFileHandle directory, string operation)
        {
            if (NativeMethods.Sync(directory) != 0)
            {
                throw NativeFailure($"Snapshot directory sync failed after {operation}.");
            }
        }
    }
}
