using CameraSecurityDashboard.Application.Audit;
using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Application.Incidents;
using CameraSecurityDashboard.Domain.Alarms;
using CameraSecurityDashboard.Domain.Incidents;
using CameraSecurityDashboard.Infrastructure.Files;
using CameraSecurityDashboard.Infrastructure.HomeAssistant;
using CameraSecurityDashboard.Infrastructure.Media;
using CameraSecurityDashboard.Infrastructure.Persistence;
using CameraSecurityDashboard.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace CameraSecurityDashboard.Infrastructure.Tests;

public sealed class BackendInfrastructureTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"camera-dashboard-{Guid.NewGuid():N}");

    [Fact]
    public async Task MaintenanceCheckpointMigratesFreshAndFromExactPreviousSchema()
    {
        var upgradePath = Path.Combine(_root, "upgrade.db");
        await using (var previous = DashboardDbContext.Create(upgradePath))
        {
            var migrator = previous.GetService<IMigrator>();
            Assert.Contains("202608290001_Initial", previous.Database.GetMigrations());
            // The inherited migration uses a twelve-digit prefix; EF's legacy name lookup
            // strips a fourteen-digit prefix, so target the exact derived migration name.
            await migrator.MigrateAsync("itial");
            Assert.DoesNotContain("20260831000100_MaintenanceCheckpoint",
                await previous.Database.GetAppliedMigrationsAsync());
            await migrator.MigrateAsync();
            var checkpoint = await previous.MaintenanceCheckpoints.SingleAsync();
            Assert.Equal("snapshot-reconciliation", checkpoint.Id);
            Assert.Null(checkpoint.SnapshotCursor);
        }

        var freshPath = Path.Combine(_root, "fresh.db");
        await using var fresh = DashboardDbContext.Create(freshPath);
        await fresh.Database.MigrateAsync();
        Assert.Equal("snapshot-reconciliation",
            (await fresh.MaintenanceCheckpoints.SingleAsync()).Id);
    }

    [Fact]
    public async Task BrowserContractCorrectionMigratesExactAcceptedSchemaWithoutLosingRows()
    {
        var databasePath = Path.Combine(_root, "browser-contract-upgrade.db");
        var incidentId = Guid.NewGuid();
        var subscriptionId = Guid.NewGuid();
        const string snapshotId = "0123456789abcdef0123456789abcdef";
        await using (var accepted = DashboardDbContext.Create(databasePath))
        {
            var migrator = accepted.GetService<IMigrator>();
            await migrator.MigrateAsync("20260831000100_MaintenanceCheckpoint");
            Assert.DoesNotContain("20260831000200_BrowserContractCorrection",
                await accepted.Database.GetAppliedMigrationsAsync());
            await accepted.Database.ExecuteSqlAsync($"""
                INSERT INTO Snapshots (Id, CameraId, CapturedAt, IsBaseline, FileName)
                VALUES ({snapshotId}, {"sample-camera-01"}, {DateTimeOffset.UtcNow}, {false}, {snapshotId + ".jpg"});
                """);
            await accepted.Database.ExecuteSqlAsync($"""
                INSERT INTO PushSubscriptions
                    (Id, OwnerId, InstallationId, InstallationName, EndpointFingerprint, ProtectedEndpoint, LastDeliveryAt, Expired)
                VALUES
                    ({subscriptionId}, {"user-1"}, {"installation-1"}, {"Sample Display"}, {"fingerprint"}, {"protected"}, {DateTimeOffset.UtcNow}, {false});
                """);

            await migrator.MigrateAsync();
        }

        await using var upgraded = DashboardDbContext.Create(databasePath);
        var snapshot = await upgraded.Snapshots.SingleAsync();
        var subscription = await upgraded.PushSubscriptions.SingleAsync();
        Assert.Equal(snapshotId, snapshot.Id);
        Assert.Null(snapshot.IncidentId);
        Assert.Equal(subscriptionId, subscription.Id);
        Assert.Null(subscription.LastDeliveryResult);
        Assert.Contains("20260831000200_BrowserContractCorrection",
            await upgraded.Database.GetAppliedMigrationsAsync());

        snapshot.IncidentId = incidentId;
        subscription.LastDeliveryResult = "Succeeded";
        await upgraded.SaveChangesAsync();
        Assert.Equal(incidentId, (await upgraded.Snapshots.SingleAsync()).IncidentId);
        Assert.Equal("Succeeded", (await upgraded.PushSubscriptions.SingleAsync()).LastDeliveryResult);
    }

    [Fact]
    public async Task SqliteMigrationRestartAndRevisionPersistenceAreReal()
    {
        var databasePath = Path.Combine(_root, "dashboard.db");
        await using (var first = DashboardDbContext.Create(databasePath))
        {
            await first.Database.MigrateAsync();
        }

        var store = new SqliteRevisionedConfigurationStore(databasePath);
        await store.InitializeAsync(new DashboardConfiguration(["sample-camera-01"], []));
        Assert.Equal(ConfigurationUpdateResult.Updated,
            await store.TryUpdateAsync(0, new DashboardConfiguration(["sample-camera-01", "sample-camera-05"], [])));
        Assert.Equal(ConfigurationUpdateResult.Conflict,
            await store.TryUpdateAsync(0, new DashboardConfiguration(["sample-camera-07"], [])));

        var restarted = new SqliteRevisionedConfigurationStore(databasePath);
        var configuration = await restarted.ReadAsync();
        Assert.Equal(1, configuration.Revision);
        Assert.Equal(["sample-camera-01", "sample-camera-05"], configuration.Configuration.EnabledCameras);
        await using var migrated = DashboardDbContext.Create(databasePath);
        Assert.NotEmpty(await migrated.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public async Task DurableAlarmSnapshotSurvivesStoreRestartWithoutInventingStoppedState()
    {
        var databasePath = Path.Combine(_root, "alarm.db");
        await using (var db = DashboardDbContext.Create(databasePath))
        {
            await db.Database.MigrateAsync();
        }

        var sessionId = Guid.NewGuid();
        await new SqliteAlarmStateStore(databasePath).SaveAsync(
            new AlarmCoordinatorSnapshot(sessionId, AlarmPhase.Unknown, DateTimeOffset.UtcNow), default);

        var recovered = await new SqliteAlarmStateStore(databasePath).LoadAsync(default);
        Assert.NotNull(recovered);
        Assert.Equal(sessionId, recovered.SessionId);
        Assert.Equal(AlarmPhase.Unknown, recovered.Phase);
    }

    [Fact]
    public async Task ProtectedActionAuditPersistsAcrossDatabaseRestart()
    {
        var databasePath = Path.Combine(_root, "audit.db");
        await using (var db = DashboardDbContext.Create(databasePath))
        {
            await db.Database.MigrateAsync();
        }

        await new SqliteAuditWriter(databasePath).WriteAsync(
            new AuditEnvelope(
                "user-1", false, "remote", "stop", "global-alarm", "attempted", DateTimeOffset.UtcNow,
                "access-user@example.test"));

        await using var restarted = DashboardDbContext.Create(databasePath);
        var audit = await restarted.AuditEntries.SingleAsync();
        Assert.Equal("stop", audit.Action);
        Assert.Equal("global-alarm", audit.Target);
        await restarted.Database.OpenConnectionAsync();
        await using var command = restarted.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT IsAdministrator, CloudflareIdentity FROM AuditEntries LIMIT 1";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0L, reader.GetInt64(0));
        Assert.Equal("access-user@example.test", reader.GetString(1));
    }

    [Fact]
    public async Task AlarmCommandResultsPersistPerDeviceAndAttempt()
    {
        var databasePath = Path.Combine(_root, "alarm-commands.db");
        await using (var db = DashboardDbContext.Create(databasePath))
        {
            await db.Database.MigrateAsync();
        }

        var sessionId = Guid.NewGuid();
        await new SqliteAlarmCommandJournal(databasePath).AppendAsync(
            new AlarmCommandResult(sessionId, "sample-camera-04", false, 2, false, DateTimeOffset.UtcNow), default);

        await using var restarted = DashboardDbContext.Create(databasePath);
        var result = await restarted.AlarmCommands.SingleAsync();
        Assert.Equal(sessionId, result.SessionId);
        Assert.Equal(2, result.Attempt);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task SafetyAuditGapPersistsIdempotentlyWithoutInventingOriginalActionFacts()
    {
        var databasePath = Path.Combine(_root, "safety-gap.db");
        await using (var db = DashboardDbContext.Create(databasePath))
        {
            await db.Database.MigrateAsync();
        }

        var gap = SafetyAuditGap.Create(Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(-30), DateTimeOffset.UtcNow);
        var writer = new SqliteSafetyAuditGapWriter(databasePath);
        await writer.WriteAsync(gap);
        await writer.WriteAsync(gap with { RecoveredAt = gap.RecoveredAt.AddSeconds(1) });

        await using var restarted = DashboardDbContext.Create(databasePath);
        var record = await restarted.SafetyAuditGaps.SingleAsync();
        Assert.Equal("system-recovery", record.RecoveryActorId);
        Assert.Null(record.OriginalActorId);
        Assert.Null(record.OriginalIngress);
        Assert.False(record.ClaimsOriginalDelivery);
    }

    [Fact]
    public async Task RetentionKeepsSevenDaysAndNewestBaselineOnly()
    {
        var now = new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero);
        await using var db = DashboardDbContext.Create(Path.Combine(_root, "retention.db"));
        await db.Database.MigrateAsync();
        db.Snapshots.AddRange(
            Snapshot("old-activity", now.AddDays(-8), false),
            Snapshot("new-activity", now.AddDays(-1), false),
            Snapshot("old-baseline", now.AddMinutes(-10), true),
            Snapshot("new-baseline", now.AddMinutes(-5), true));
        db.Incidents.AddRange(
            new IncidentRecord { Id = Guid.NewGuid(), StartedAt = now.AddDays(-9), LastEventAt = now.AddDays(-8), Json = "{}" },
            new IncidentRecord { Id = Guid.NewGuid(), StartedAt = now.AddDays(-2), LastEventAt = now.AddDays(-1), Json = "{}" });
        await db.SaveChangesAsync();

        await new RetentionService(db).RunAsync(now);

        Assert.Equal(["new-activity", "new-baseline"], await db.Snapshots.OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync());
        Assert.Single(await db.Incidents.ToArrayAsync());
    }

    [Fact]
    public async Task RetentionSelectsExpiredRowsBeforeApplyingItsBatchLimit()
    {
        var now = new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero);
        await using var db = DashboardDbContext.Create(Path.Combine(_root, "retention-starvation.db"));
        await db.Database.MigrateAsync();
        for (var index = 0; index < 501; index++)
        {
            db.Snapshots.Add(Snapshot($"a-fresh-{index:D4}", now.AddMinutes(-index), false));
            db.Incidents.Add(new IncidentRecord
            {
                Id = Guid.NewGuid(),
                StartedAt = now.AddMinutes(-index),
                LastEventAt = now.AddMinutes(-index),
                Json = "{}",
            });
        }

        db.Snapshots.Add(Snapshot("z-expired", now.AddDays(-8), false));
        var expiredIncidentId = Guid.NewGuid();
        db.Incidents.Add(new IncidentRecord
        {
            Id = expiredIncidentId,
            StartedAt = now.AddDays(-9),
            LastEventAt = now.AddDays(-8),
            Json = "{}",
        });
        await db.SaveChangesAsync();

        await new RetentionService(db).RunAsync(now);

        Assert.False(await db.Snapshots.AnyAsync(snapshot => snapshot.Id == "z-expired"));
        Assert.False(await db.Incidents.AnyAsync(incident => incident.Id == expiredIncidentId));
        Assert.Equal(501, await db.Snapshots.CountAsync());
        Assert.Equal(501, await db.Incidents.CountAsync());
    }

    [Fact]
    public async Task IncidentReadModelsAreDurablePagedFilteredAndSevenDayBounded()
    {
        var now = new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero);
        var databasePath = Path.Combine(_root, "incident-read.db");
        await using (var db = DashboardDbContext.Create(databasePath))
        {
            await db.Database.MigrateAsync();
        }

        var store = new SqliteIncidentReadStore(databasePath);
        var recent = IncidentAggregate.Start(Guid.NewGuid(), "sample-camera-01", SecurityActivity.Person, now.AddHours(-1));
        Assert.True(recent.TryAdd("sample-camera-05", SecurityActivity.Vehicle, now.AddMinutes(-59)));
        var old = IncidentAggregate.Start(Guid.NewGuid(), "sample-camera-07", SecurityActivity.GenericMotion, now.AddDays(-8));
        await store.SaveAsync(IncidentProjection.FromAggregate(recent));
        await store.SaveAsync(IncidentProjection.FromAggregate(old));

        var page = await new SqliteIncidentReadStore(databasePath).QueryAsync(
            new IncidentQuery(now, Page: 0, PageSize: 10, CameraId: "sample-camera-05", Activity: SecurityActivity.Vehicle));

        Assert.Single(page);
        Assert.Equal(recent.Id, page[0].Id);
        Assert.Equal(recent.Id, (await store.GetAsync(recent.Id))?.Id);
    }

    [Fact]
    public async Task SelectiveIncidentFilterIsAppliedBeforePagingBeyondOneThousandRows()
    {
        var now = new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero);
        var databasePath = Path.Combine(_root, "large-incident-read.db");
        await using (var db = DashboardDbContext.Create(databasePath))
        {
            await db.Database.MigrateAsync();
            for (var index = 0; index < 1005; index++)
            {
                var target = index == 0;
                var projection = new IncidentProjection(
                    Guid.NewGuid(), now.AddSeconds(index), now.AddSeconds(index),
                    target ? SecurityActivity.Doorbell : SecurityActivity.GenericMotion,
                    [target ? "sample-camera-01" : "sample-camera-05"],
                    [new(target ? "sample-camera-01" : "sample-camera-05",
                        target ? SecurityActivity.Doorbell : SecurityActivity.GenericMotion,
                        now.AddSeconds(index))]);
                db.Incidents.Add(new IncidentRecord
                {
                    Id = projection.Id,
                    StartedAt = projection.StartedAt,
                    LastEventAt = projection.LastEventAt,
                    Json = JsonSerializer.Serialize(projection),
                    SearchText = target
                        ? "|camera:sample-camera-01||activity:Doorbell|"
                        : "|camera:sample-camera-05||activity:GenericMotion|",
                });
            }
            await db.SaveChangesAsync();
        }

        var result = await new SqliteIncidentReadStore(databasePath).QueryAsync(
            new IncidentQuery(now.AddMinutes(30), 0, 10, "sample-camera-01", SecurityActivity.Doorbell));
        Assert.Single(result);
        Assert.Equal("sample-camera-01", Assert.Single(result[0].CameraIds));
    }

    [Fact]
    public async Task SnapshotStoreUsesOpaqueNamesAndRejectsTraversal()
    {
        var store = new OpaqueSnapshotStore(Path.Combine(_root, "snapshots"));
        var id = await store.SaveAsync("sample-camera-01", new byte[] { 1, 2, 3 });

        Assert.DoesNotContain("sample-camera-01", id.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1, 2, 3], await store.ReadAsync(id.MediaId));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(id.MediaId, 2).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync("../secret").AsTask());
    }

    [Fact]
    public async Task SnapshotStoreReadsDeterministicallyShardedManagedContent()
    {
        var root = Path.Combine(_root, "managed-snapshots");
        var store = new OpaqueSnapshotStore(root);
        var stored = await store.SaveAsync("sample-camera-01", new byte[] { 4, 5, 6 });
        var managedRelative = SnapshotStorageLayout.ManagedRelativePath(stored.FileName);
        var managedPath = Path.Combine(root, managedRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(managedPath)!);
        File.Move(Path.Combine(root, stored.FileName), managedPath);

        Assert.Equal([4, 5, 6], await store.ReadAsync(stored.MediaId));
    }

    [Fact]
    public void SnapshotStoreRejectsLinkedConfiguredRootBeforeUse()
    {
        var outside = Path.Combine(_root, "outside-root");
        var linkedRoot = Path.Combine(_root, "linked-snapshots");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(linkedRoot, outside);

        Assert.Throws<InvalidDataException>(() => new OpaqueSnapshotStore(linkedRoot));
        Assert.Empty(Directory.EnumerateFiles(outside));
    }

    [Fact]
    public void SnapshotStoreRejectsLinkedAncestorBeforeUse()
    {
        var outside = Path.Combine(_root, "outside-parent");
        var linkedParent = Path.Combine(_root, "linked-parent");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(linkedParent, outside);

        Assert.Throws<InvalidDataException>(() =>
            new OpaqueSnapshotStore(Path.Combine(linkedParent, "snapshots")));
        Assert.False(Directory.Exists(Path.Combine(outside, "snapshots")));
    }

    [Fact]
    public async Task SnapshotStoreRejectsLinkedRootFileBeforeRead()
    {
        var root = Path.Combine(_root, "linked-root-file");
        var outside = Path.Combine(_root, "outside-root-file.jpg");
        var store = new OpaqueSnapshotStore(root);
        var stored = await store.SaveAsync("sample-camera-01", new byte[] { 1 });
        File.Delete(Path.Combine(root, stored.FileName));
        await File.WriteAllBytesAsync(outside, [9]);
        File.CreateSymbolicLink(Path.Combine(root, stored.FileName), outside);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(stored.MediaId).AsTask());
        Assert.Equal([9], await File.ReadAllBytesAsync(outside));
    }

    [Fact]
    public async Task SnapshotStoreRejectsLinkedManagedPathBeforeRead()
    {
        var root = Path.Combine(_root, "linked-managed-file");
        var outside = Path.Combine(_root, "outside-managed");
        var store = new OpaqueSnapshotStore(root);
        var stored = await store.SaveAsync("sample-camera-01", new byte[] { 1 });
        File.Delete(Path.Combine(root, stored.FileName));
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(root, ".managed"), outside);
        var outsidePath = Path.Combine(outside, SnapshotStorageLayout.ManagedRelativePath(stored.FileName)[(".managed" + Path.DirectorySeparatorChar).Length..]);
        Directory.CreateDirectory(Path.GetDirectoryName(outsidePath)!);
        await File.WriteAllBytesAsync(outsidePath, [9]);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(stored.MediaId).AsTask());
        Assert.Equal([9], await File.ReadAllBytesAsync(outsidePath));
    }

    [Fact]
    public async Task SnapshotStoreRejectsHardLinkedFileBeforeRead()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(_root, "hard-linked-file");
        var outside = Path.Combine(_root, "outside-hard-link.jpg");
        var store = new OpaqueSnapshotStore(root);
        var stored = await store.SaveAsync("sample-camera-01", new byte[] { 1 });
        File.Delete(Path.Combine(root, stored.FileName));
        await File.WriteAllBytesAsync(outside, [9]);
        CreateHardLink(outside, Path.Combine(root, stored.FileName));

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(stored.MediaId).AsTask());
        Assert.Equal([9], await File.ReadAllBytesAsync(outside));
    }

    [Fact]
    public async Task NewSnapshotWritePublishesOnlyCompletePayload()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(_root, "anonymous-write");
        var outside = Path.Combine(_root, "outside-alias.jpg");
        var ownership = new SnapshotStorageOwnership(root);
        var target = ownership.Resolve("0123456789abcdef0123456789abcdef.jpg");
        var payload = new byte[128 * 1024 * 1024];
        payload.AsSpan().Fill(0x42);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var linked = false;
        long lengthWhenLinked = -1;

        var attacker = Task.Run(async () =>
        {
            while (!cancellation.IsCancellationRequested)
            {
                if (File.Exists(target) && NativeMethods.Link(Utf8Path(target), Utf8Path(outside)) == 0)
                {
                    linked = true;
                    lengthWhenLinked = new FileInfo(outside).Length;
                    return;
                }
                await Task.Yield();
            }
        });

        await ownership.WriteNewFileAsync(target, payload, cancellation.Token);
        cancellation.Cancel();
        await attacker;

        Assert.Equal(payload.Length, new FileInfo(target).Length);
        if (linked)
        {
            Assert.Equal(payload.Length, lengthWhenLinked);
            Assert.Equal(payload.Length, new FileInfo(outside).Length);
            Assert.Equal(0x42, (await File.ReadAllBytesAsync(outside))[0]);
        }
    }

    [Fact]
    public void SnapshotStorageRejectsLocallyWritableLinuxRoot()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var writable = Path.Combine(_root, "shared-writable");
        Directory.CreateDirectory(writable);
        File.SetUnixFileMode(writable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);

        Assert.Throws<InvalidDataException>(() => new SnapshotStorageOwnership(writable));
        Assert.True(File.GetUnixFileMode(writable).HasFlag(UnixFileMode.OtherWrite),
            "Reject shared directories without changing another owner's permissions.");
    }

    [Fact]
    public void SnapshotRootCreationSyncsPinnedParentAndPrivateRootBeforeConstructionReturns()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var parent = Path.Combine(_root, "root-durability");
        Directory.CreateDirectory(parent);
        var root = Path.Combine(parent, "snapshots");
        var sync = new RecordingSnapshotDirectorySync();

        using var ownership = new SnapshotStorageOwnership(root, sync);

        Assert.Equal(["root-parent:snapshots", "root-mode:snapshots"], sync.Operations);
        Assert.True(Directory.Exists(root));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(root));
    }

    [Theory]
    [InlineData("root-parent:snapshots")]
    [InlineData("root-mode:snapshots")]
    public async Task SnapshotRootSyncFailurePreventsConstructionAndImmediateRetryIsIdempotent(
        string failingOperation)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var parent = Path.Combine(_root, $"root-retry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(parent);
        var root = Path.Combine(parent, "snapshots");

        Assert.Throws<IOException>(() =>
            new SnapshotStorageOwnership(root, new RecordingSnapshotDirectorySync(failingOperation)));
        Assert.True(Directory.Exists(root));

        using var retry = new SnapshotStorageOwnership(root);
        var target = retry.Resolve("0123456789abcdef0123456789abcdef.jpg");
        await retry.WriteNewFileAsync(target, new byte[] { 1 }, default);
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void SnapshotRootConstructionRejectsMultipleMissingComponents()
    {
        var root = Path.Combine(_root, "missing-parent", "snapshots");

        Assert.Throws<DirectoryNotFoundException>(() => new SnapshotStorageOwnership(root));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task RootPathReplacementCannotRedirectHandleAnchoredOperations()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(_root, "anchored-root");
        var preserved = Path.Combine(_root, "preserved-root");
        using var ownership = new SnapshotStorageOwnership(root);
        var source = ownership.Resolve("0123456789abcdef0123456789abcdef.jpg");
        await ownership.WriteNewFileAsync(source, new byte[] { 1, 2, 3 }, default);
        Directory.Move(root, preserved);
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await File.WriteAllBytesAsync(Path.Combine(root, Path.GetFileName(source)), [9]);

        Assert.Equal([1, 2, 3], await ownership.ReadOwnedFileAsync(source, default));
        var target = ownership.Resolve(SnapshotStorageLayout.ManagedRelativePath(Path.GetFileName(source)));
        ownership.MoveOwnedFile(source, target);
        Assert.True(File.Exists(Path.Combine(preserved, SnapshotStorageLayout.ManagedRelativePath(Path.GetFileName(source)))));
        Assert.Equal([9], await File.ReadAllBytesAsync(Path.Combine(root, Path.GetFileName(source))));

        var created = ownership.Resolve("fedcba9876543210fedcba9876543210.jpg");
        await ownership.WriteNewFileAsync(created, new byte[] { 4 }, default);
        Assert.True(File.Exists(Path.Combine(preserved, Path.GetFileName(created))));
        Assert.False(File.Exists(Path.Combine(root, Path.GetFileName(created))));
        ownership.DeleteOwnedFile(created);
        Assert.False(File.Exists(Path.Combine(preserved, Path.GetFileName(created))));
    }

    [Fact]
    public async Task SnapshotMetadataMutationsSyncTheirPinnedDirectoriesBeforeSuccess()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(_root, "directory-sync-order");
        var sync = new RecordingSnapshotDirectorySync();
        using var ownership = new SnapshotStorageOwnership(root, sync);
        var source = ownership.Resolve("0123456789abcdef0123456789abcdef.jpg");

        await ownership.WriteNewFileAsync(source, new byte[] { 1, 2, 3 }, default);
        await ownership.PersistAtomicallyAsync(
            ownership.Resolve(".snapshot-move.json"),
            ownership.Resolve(".snapshot-move.json.tmp"),
            new byte[] { 4, 5 },
            default);
        var sameParent = ownership.Resolve("fedcba9876543210fedcba9876543210.jpg");
        ownership.MoveOwnedFile(source, sameParent);
        var managed = ownership.Resolve(SnapshotStorageLayout.ManagedRelativePath(Path.GetFileName(sameParent)));
        ownership.MoveOwnedFile(sameParent, managed);
        ownership.DeleteOwnedFile(managed);

        Assert.Contains("mkdir:.managed", sync.Operations);
        Assert.Contains($"mkdir:{Path.GetFileName(Path.GetDirectoryName(managed))}", sync.Operations);
        Assert.Contains("publish:0123456789abcdef0123456789abcdef.jpg", sync.Operations);
        Assert.Contains("publish:.snapshot-move.json.tmp", sync.Operations);
        Assert.Contains("replace:.snapshot-move.json", sync.Operations);
        Assert.Equal(1, sync.Operations.Count(operation => operation == "move-source:0123456789abcdef0123456789abcdef.jpg"));
        Assert.Contains("move-source:fedcba9876543210fedcba9876543210.jpg", sync.Operations);
        Assert.Contains($"move-target:{Path.GetFileName(managed)}", sync.Operations);
        Assert.Contains($"delete:{Path.GetFileName(managed)}", sync.Operations);
    }

    [Fact]
    public async Task SnapshotPublicationSyncFailureIsSurfacedAfterCompletePublication()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(_root, "directory-sync-failure");
        var target = Path.Combine(root, "0123456789abcdef0123456789abcdef.jpg");
        var sync = new RecordingSnapshotDirectorySync("publish:0123456789abcdef0123456789abcdef.jpg", operation =>
        {
            Assert.Equal([1, 2, 3], File.ReadAllBytes(target));
        });
        using var ownership = new SnapshotStorageOwnership(root, sync);

        await Assert.ThrowsAsync<IOException>(() =>
            ownership.WriteNewFileAsync(target, new byte[] { 1, 2, 3 }, default).AsTask());

        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task AtomicStateSyncFailureRetainsRetryableEvidenceAndRetryIsIdempotent()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(_root, "atomic-sync-retry");
        var destination = Path.Combine(root, ".reconciliation-cursor.json");
        var temporary = destination + ".tmp";
        var failingSync = new RecordingSnapshotDirectorySync("publish:.reconciliation-cursor.json.tmp");
        using (var failing = new SnapshotStorageOwnership(root, failingSync))
        {
            await Assert.ThrowsAsync<IOException>(() =>
                failing.PersistAtomicallyAsync(destination, temporary, new byte[] { 7, 8 }, default).AsTask());
        }

        Assert.True(File.Exists(temporary));
        using (var retry = new SnapshotStorageOwnership(root, new RecordingSnapshotDirectorySync()))
        {
            await retry.PersistAtomicallyAsync(destination, temporary, new byte[] { 7, 8 }, default);
        }

        Assert.Equal([7, 8], await File.ReadAllBytesAsync(destination));
        Assert.False(File.Exists(temporary));
    }

    [Fact]
    public async Task AtomicReplacementSyncFailureDoesNotReportSuccessAndRetryConverges()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(_root, "atomic-replace-retry");
        var destination = Path.Combine(root, ".snapshot-move.json");
        var temporary = destination + ".tmp";
        using (var seed = new SnapshotStorageOwnership(root))
        {
            await seed.PersistAtomicallyAsync(destination, temporary, new byte[] { 1 }, default);
        }
        using (var failing = new SnapshotStorageOwnership(
                   root, new RecordingSnapshotDirectorySync("replace:.snapshot-move.json")))
        {
            await Assert.ThrowsAsync<IOException>(() =>
                failing.PersistAtomicallyAsync(destination, temporary, new byte[] { 2 }, default).AsTask());
        }

        Assert.Equal([2], await File.ReadAllBytesAsync(destination));
        using (var retry = new SnapshotStorageOwnership(root))
        {
            await retry.PersistAtomicallyAsync(destination, temporary, new byte[] { 2 }, default);
        }
        Assert.Equal([2], await File.ReadAllBytesAsync(destination));
    }

    [Fact]
    public async Task MoveDeleteAndDirectorySyncFailuresRemainRetryable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(_root, "mutation-sync-retry");
        var sourceName = "0123456789abcdef0123456789abcdef.jpg";
        var source = Path.Combine(root, sourceName);
        var target = Path.Combine(root, SnapshotStorageLayout.ManagedRelativePath(sourceName));
        var shard = Path.GetFileName(Path.GetDirectoryName(target))!;
        var mkdirSync = new RecordingSnapshotDirectorySync("mkdir:.managed");
        using (var failingMkdir = new SnapshotStorageOwnership(root, mkdirSync))
        {
            Assert.Throws<IOException>(() => failingMkdir.EnsureDirectory(Path.GetDirectoryName(target)!));
        }
        Assert.True(Directory.Exists(Path.Combine(root, ".managed")));

        using (var seed = new SnapshotStorageOwnership(root))
        {
            seed.EnsureDirectory(Path.GetDirectoryName(target)!);
            await seed.WriteNewFileAsync(source, new byte[] { 3 }, default);
        }
        var moveSync = new RecordingSnapshotDirectorySync($"move-source:{sourceName}");
        using (var failingMove = new SnapshotStorageOwnership(root, moveSync))
        {
            Assert.Throws<IOException>(() => failingMove.MoveOwnedFile(source, target));
        }
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Contains($"move-target:{sourceName}", moveSync.Operations);

        using (var failingDelete = new SnapshotStorageOwnership(
                   root, new RecordingSnapshotDirectorySync($"delete:{sourceName}")))
        {
            Assert.Throws<IOException>(() => failingDelete.DeleteOwnedFile(target));
        }
        Assert.False(File.Exists(target));
        using (var retryDelete = new SnapshotStorageOwnership(root))
        {
            retryDelete.DeleteOwnedFile(target);
        }
        Assert.True(Directory.Exists(Path.Combine(root, ".managed", shard)));
    }

    private sealed class RecordingSnapshotDirectorySync(
        string? failingOperation = null,
        Action<string>? beforeFailure = null) : ISnapshotDirectorySync
    {
        public List<string> Operations { get; } = [];

        public void Sync(SafeFileHandle directory, string operation)
        {
            Assert.False(directory.IsInvalid);
            Operations.Add(operation);
            if (operation == failingOperation)
            {
                beforeFailure?.Invoke(operation);
                throw new IOException($"Injected directory sync failure for {operation}.");
            }
        }
    }

    [Fact]
    public void HomeAssistantNormalizerIsFixedToAcceptedEightCameraAllowlist()
    {
        var normalizer = HomeAssistantEventNormalizer.CreateAccepted();

        var first = normalizer.Normalize("binary_sensor.sample_camera_01_person", true, DateTimeOffset.UtcNow);
        var second = normalizer.Normalize("binary_sensor.sample_camera_02_doorbell", true, DateTimeOffset.UtcNow);
        Assert.Equal("sample-camera-01", first?.CameraId);
        Assert.Equal(1, first?.Sequence);
        Assert.Equal("sample-camera-02", second?.CameraId);
        Assert.Equal(2, second?.Sequence);
        Assert.Null(normalizer.Normalize("binary_sensor.unapproved_person", true, DateTimeOffset.UtcNow));
        Assert.Equal(8, normalizer.CameraCount);
    }

    [Fact]
    public void MediaBrokerIsOpaqueAllowlistedAndBounded()
    {
        var broker = new BoundedMediaSessionBroker(["sample-camera-01", "sample-camera-02"], capacity: 2, TimeProvider.System);
        var first = broker.Create("sample-camera-01");
        var duplicate = broker.Create("sample-camera-01");
        var second = broker.Create("sample-camera-02");

        Assert.Equal(first.SessionId, duplicate.SessionId);
        Assert.StartsWith("/api/v1/media/sessions/", first.Path, StringComparison.Ordinal);
        Assert.DoesNotContain("sample-camera-01", first.Path, StringComparison.Ordinal);
        Assert.Equal(2, broker.ActiveCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => broker.Create("unknown"));
        Assert.Throws<InvalidOperationException>(() => broker.Create("sample-camera-01", "another-owner"));
        broker.Release(first.SessionId);
        Assert.Equal(1, broker.ActiveCount);
    }

    [Fact]
    public async Task SafetyJournalPersistsTruthfulEnvelopeWithoutSecrets()
    {
        var journal = new PreallocatedAlarmSafetyJournal(Path.Combine(_root, "alarm-safety.jsonl"), maxEntries: 4);
        var envelope = new AuditEnvelope("user-1", false, "lan", "stop", "all-enabled-sirens", "attempted", DateTimeOffset.UtcNow);

        Assert.True(await journal.TryAppendAsync(envelope));
        var entries = await journal.ReadAsync();
        Assert.Single(entries);
        Assert.Equal("stop", entries[0].Action);
        Assert.DoesNotContain("token", await File.ReadAllTextAsync(journal.Path), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(8192, new FileInfo(journal.ReservePath).Length);
    }

    [Fact]
    public void PushEndpointProtectionDoesNotPersistPlaintextAndDetectsTampering()
    {
        var protector = new AesGcmSecretProtector(Enumerable.Range(1, 32).Select(value => (byte)value).ToArray());
        const string endpoint = "https://push.example.test/private/opaque-endpoint";

        var protectedValue = protector.Protect(endpoint);

        Assert.DoesNotContain(endpoint, protectedValue, StringComparison.Ordinal);
        Assert.Equal(endpoint, protector.Unprotect(protectedValue));
        var bytes = Convert.FromBase64String(protectedValue);
        bytes[^1] ^= 0x01;
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            protector.Unprotect(Convert.ToBase64String(bytes)));
    }

    [Fact]
    public async Task DurablePushMetadataSurvivesRestartWithoutExposingEndpointSecrets()
    {
        var databasePath = Path.Combine(_root, "push.db");
        await using (var db = DashboardDbContext.Create(databasePath))
        {
            await db.Database.MigrateAsync();
        }

        var protector = new AesGcmSecretProtector(Enumerable.Range(1, 32).Select(value => (byte)value).ToArray());
        var store = new SqlitePushSubscriptionStore(databasePath, protector, capacity: 2);
        const string endpoint = "https://push.example.test/private/opaque-endpoint";
        var enrolled = await store.EnrollAsync("user-1", "installation-1", "Sample Display", endpoint);

        var restarted = new SqlitePushSubscriptionStore(databasePath, protector, capacity: 2);
        var metadata = Assert.Single(await restarted.ListAsync("user-1", isAdministrator: false));
        Assert.Equal(enrolled.Id, metadata.Id);
        Assert.DoesNotContain(endpoint, System.Text.Json.JsonSerializer.Serialize(metadata), StringComparison.Ordinal);
        Assert.Equal(endpoint, await restarted.GetEndpointForDeliveryAsync(metadata.Id));
        Assert.DoesNotContain(endpoint, await File.ReadAllTextAsync(databasePath), StringComparison.Ordinal);

        await restarted.MarkExpiredAsync(metadata.Id);
        Assert.Null(await restarted.GetEndpointForDeliveryAsync(metadata.Id));
    }

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    private static SnapshotRecord Snapshot(string id, DateTimeOffset capturedAt, bool baseline) => new()
    {
        Id = id,
        CameraId = "sample-camera-01",
        CapturedAt = capturedAt,
        IsBaseline = baseline,
        FileName = $"{id}.jpg",
    };

    private static void CreateHardLink(string existingPath, string newPath)
    {
        if (NativeMethods.Link(Utf8Path(existingPath), Utf8Path(newPath)) != 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static byte[] Utf8Path(string path) => Encoding.UTF8.GetBytes(path + '\0');

    private static class NativeMethods
    {
        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
        internal static extern int Link(byte[] existingPath, byte[] newPath);
    }
}
