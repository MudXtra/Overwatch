using CameraSecurityDashboard.Application.Maintenance;
using CameraSecurityDashboard.Infrastructure.Files;
using CameraSecurityDashboard.Infrastructure.Media;
using CameraSecurityDashboard.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Text.Json;

namespace CameraSecurityDashboard.Server.Maintenance;

public sealed class SqliteBackendMaintenanceTask : IBackendMaintenanceTask, IDisposable
{
    private const int ReconciliationBatchSize = 500;
    private const string ReconciliationCheckpointId = "snapshot-reconciliation";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _databasePath;
    private readonly SnapshotStorageOwnership _ownership;
    private readonly BoundedMediaSessionBroker _mediaSessions;
    private readonly string _moveJournalPath;
    private readonly ISnapshotFileDiscovery _fileDiscovery;
    private readonly IReconciliationTransactionCommitter _reconciliationCommitter;

    public SqliteBackendMaintenanceTask(
        string databasePath,
        string snapshotDirectory,
        BoundedMediaSessionBroker mediaSessions,
        ISnapshotFileDiscovery? fileDiscovery = null,
        IReconciliationTransactionCommitter? reconciliationCommitter = null)
        : this(databasePath, new SnapshotStorageOwnership(snapshotDirectory), mediaSessions, fileDiscovery, reconciliationCommitter)
    {
    }

    public SqliteBackendMaintenanceTask(
        string databasePath,
        SnapshotStorageOwnership ownership,
        BoundedMediaSessionBroker mediaSessions,
        ISnapshotFileDiscovery? fileDiscovery = null,
        IReconciliationTransactionCommitter? reconciliationCommitter = null)
    {
        _databasePath = databasePath;
        _ownership = ownership;
        _mediaSessions = mediaSessions;
        _moveJournalPath = ownership.Resolve(".snapshot-move.json");
        _fileDiscovery = fileDiscovery ?? new BoundedSnapshotFileDiscovery();
        _reconciliationCommitter = reconciliationCommitter ?? SqliteReconciliationTransactionCommitter.Instance;
    }

    public async ValueTask RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _ownership.EnsureOwnedPath(_ownership.RootPath);
            await using (var recovery = DashboardDbContext.Create(_databasePath))
            {
                await RecoverPendingMoveAsync(recovery, cancellationToken);
                await new RetentionService(recovery, DeleteSnapshotFile).RunAsync(now, cancellationToken);
            }
            _mediaSessions.CleanupExpired();

            await ReconcileMissingSnapshotRowsAsync(cancellationToken);

            await using var db = DashboardDbContext.Create(_databasePath);
            var discovery = _fileDiscovery.Discover(_ownership.RootPath, ReconciliationBatchSize);
            foreach (var path in discovery.Files)
            {
                var fileName = Path.GetFileName(path);
                if (IsMaintenanceArtifact(fileName))
                {
                    continue;
                }

                var record = await db.Snapshots.SingleOrDefaultAsync(
                    snapshot => snapshot.FileName == fileName, cancellationToken);
                if (record is null)
                {
                    _ownership.DeleteOwnedFile(path);
                    continue;
                }

                await MoveToManagedStorageAsync(db, record, path, cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask ReconcileMissingSnapshotRowsAsync(CancellationToken cancellationToken)
    {
        await using var db = DashboardDbContext.Create(_databasePath);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var checkpoint = await db.MaintenanceCheckpoints.SingleAsync(
            item => item.Id == ReconciliationCheckpointId, cancellationToken);
        var previousCursor = checkpoint.SnapshotCursor;
        var afterSnapshotId = previousCursor ?? string.Empty;
        var records = await db.Snapshots.FromSql($$"""
                SELECT * FROM Snapshots
                WHERE Id > {{afterSnapshotId}} COLLATE BINARY
                ORDER BY Id COLLATE BINARY
                LIMIT {{ReconciliationBatchSize}}
                """)
            .ToArrayAsync(cancellationToken);
        var missingRecords = records.Where(record =>
                !File.Exists(_ownership.Resolve(record.FileName)))
            .ToArray();
        var nextCursor = records.Length == ReconciliationBatchSize ? records[^1].Id : null;
        checkpoint.SnapshotCursor = nextCursor;
        db.Snapshots.RemoveRange(missingRecords);
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            await _reconciliationCommitter.CommitAsync(transaction, cancellationToken);
        }
        catch
        {
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
            await VerifyAtomicReconciliationOutcomeAsync(
                previousCursor, nextCursor, missingRecords.Select(record => record.Id).ToArray());
            throw;
        }
    }

    private async ValueTask VerifyAtomicReconciliationOutcomeAsync(
        string? previousCursor,
        string? nextCursor,
        string[] missingIds)
    {
        await using var observed = DashboardDbContext.Create(_databasePath);
        var durableCursor = (await observed.MaintenanceCheckpoints.AsNoTracking().SingleAsync(
            item => item.Id == ReconciliationCheckpointId)).SnapshotCursor;
        var remainingMissing = missingIds.Length == 0
            ? 0
            : await observed.Snapshots.CountAsync(record => missingIds.Contains(record.Id));
        var allOld = durableCursor == previousCursor && remainingMissing == missingIds.Length;
        var allNew = durableCursor == nextCursor && remainingMissing == 0;
        if (!allOld && !allNew)
        {
            throw new InvalidDataException("The reconciliation checkpoint and row mutations are not atomic.");
        }
    }

    private async ValueTask MoveToManagedStorageAsync(
        DashboardDbContext db,
        SnapshotRecord record,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(sourcePath);
        var relativeTarget = SnapshotStorageLayout.ManagedRelativePath(fileName);
        var targetPath = _ownership.Resolve(relativeTarget);
        _ownership.EnsureOwnedPath(sourcePath);
        var targetDirectory = Path.GetDirectoryName(targetPath)!;
        _ownership.EnsureDirectory(targetDirectory);
        _ownership.EnsureOwnedPath(targetPath);
        var move = new SnapshotMove(record.Id, fileName, relativeTarget);
        await PersistMoveJournalAsync(move, cancellationToken);
        _ownership.MoveOwnedFile(sourcePath, targetPath);
        record.FileName = relativeTarget;
        await db.SaveChangesAsync(cancellationToken);
        DeleteMoveJournal();
    }

    private async ValueTask RecoverPendingMoveAsync(
        DashboardDbContext db,
        CancellationToken cancellationToken)
    {
        _ownership.EnsureOwnedPath(_moveJournalPath);
        if (!File.Exists(_moveJournalPath))
        {
            return;
        }

        var move = JsonSerializer.Deserialize<SnapshotMove>(
            await _ownership.ReadOwnedFileAsync(_moveJournalPath, cancellationToken))
            ?? throw new InvalidDataException("The snapshot move journal is invalid.");
        var (sourcePath, targetPath) = ValidateMovePaths(move);
        var record = await db.Snapshots.SingleOrDefaultAsync(
            snapshot => snapshot.Id == move.SnapshotId, cancellationToken);
        if (record is null)
        {
            DeleteOwnedFile(sourcePath);
            DeleteOwnedFile(targetPath);
            DeleteMoveJournal();
            return;
        }

        if (record.FileName != move.SourceFileName && record.FileName != move.TargetFileName)
        {
            throw new InvalidDataException("The snapshot move journal does not own the durable metadata row.");
        }

        if (File.Exists(targetPath))
        {
            DeleteOwnedFile(sourcePath);
            record.FileName = move.TargetFileName;
        }
        else if (File.Exists(sourcePath))
        {
            var targetDirectory = Path.GetDirectoryName(targetPath)!;
            _ownership.EnsureDirectory(targetDirectory);
            _ownership.MoveOwnedFile(sourcePath, targetPath);
            record.FileName = move.TargetFileName;
        }
        else
        {
            db.Snapshots.Remove(record);
        }
        await db.SaveChangesAsync(cancellationToken);
        DeleteMoveJournal();
    }

    private (string SourcePath, string TargetPath) ValidateMovePaths(SnapshotMove move)
    {
        if (!SnapshotStorageLayout.IsCanonicalOpaqueIdentity(move.SnapshotId, move.SourceFileName) ||
            string.IsNullOrWhiteSpace(move.TargetFileName))
        {
            throw new InvalidDataException("The snapshot move journal identity is invalid.");
        }

        var expectedTarget = SnapshotStorageLayout.ManagedRelativePath(move.SourceFileName);
        if (!string.Equals(move.TargetFileName, expectedTarget, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The snapshot move journal target is invalid.");
        }

        var sourcePath = _ownership.Resolve(move.SourceFileName);
        var targetPath = _ownership.Resolve(move.TargetFileName);
        _ownership.EnsureOwnedPath(sourcePath);
        _ownership.EnsureOwnedPath(targetPath);
        return (sourcePath, targetPath);
    }

    private void DeleteOwnedFile(string path)
    {
        _ownership.DeleteOwnedFile(path);
    }

    private void DeleteMoveJournal()
    {
        _ownership.DeleteOwnedFile(_moveJournalPath);
    }

    private async ValueTask PersistMoveJournalAsync(
        SnapshotMove move,
        CancellationToken cancellationToken)
    {
        var temporaryPath = _moveJournalPath + ".tmp";
        await _ownership.PersistAtomicallyAsync(
            _moveJournalPath,
            temporaryPath,
            JsonSerializer.SerializeToUtf8Bytes(move),
            cancellationToken);
    }

    private void DeleteSnapshotFile(SnapshotRecord snapshot)
    {
        DeleteOwnedFile(_ownership.Resolve(snapshot.FileName));
    }

    private static bool IsMaintenanceArtifact(string fileName) =>
        fileName.StartsWith(".reconciliation-cursor", StringComparison.Ordinal) ||
        fileName.StartsWith(".snapshot-move", StringComparison.Ordinal);

    public void Dispose() => _gate.Dispose();

    private sealed record SnapshotMove(string SnapshotId, string SourceFileName, string TargetFileName);
}

public interface IReconciliationTransactionCommitter
{
    ValueTask CommitAsync(IDbContextTransaction transaction, CancellationToken cancellationToken);
}

public enum ReconciliationFaultBoundary
{
    BeforeCommit,
    AfterCommit,
}

internal sealed class SqliteReconciliationTransactionCommitter : IReconciliationTransactionCommitter
{
    public static SqliteReconciliationTransactionCommitter Instance { get; } = new();

    public async ValueTask CommitAsync(
        IDbContextTransaction transaction,
        CancellationToken cancellationToken) =>
        await transaction.CommitAsync(cancellationToken);
}
