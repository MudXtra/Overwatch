using Microsoft.EntityFrameworkCore;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class DashboardDbContext(DbContextOptions<DashboardDbContext> options) : DbContext(options)
{
    public DbSet<GlobalConfigurationRecord> Configurations => Set<GlobalConfigurationRecord>();

    public DbSet<SnapshotRecord> Snapshots => Set<SnapshotRecord>();

    public DbSet<IncidentRecord> Incidents => Set<IncidentRecord>();

    public DbSet<AuditRecord> AuditEntries => Set<AuditRecord>();

    public DbSet<SafetyAuditGapRecord> SafetyAuditGaps => Set<SafetyAuditGapRecord>();

    public DbSet<AlarmSessionRecord> AlarmSessions => Set<AlarmSessionRecord>();

    public DbSet<AlarmCommandRecord> AlarmCommands => Set<AlarmCommandRecord>();

    public DbSet<PushSubscriptionRecord> PushSubscriptions => Set<PushSubscriptionRecord>();

    public DbSet<MaintenanceCheckpointRecord> MaintenanceCheckpoints => Set<MaintenanceCheckpointRecord>();

    public static DashboardDbContext Create(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var options = new DbContextOptionsBuilder<DashboardDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
        return new(options);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GlobalConfigurationRecord>().ToTable("Configurations");
        modelBuilder.Entity<SnapshotRecord>().ToTable("Snapshots");
        modelBuilder.Entity<IncidentRecord>().ToTable("Incidents");
        modelBuilder.Entity<IncidentRecord>().Property(incident => incident.StartedAt)
            .HasConversion(
                value => value.ToUnixTimeMilliseconds(),
                value => DateTimeOffset.FromUnixTimeMilliseconds(value));
        modelBuilder.Entity<IncidentRecord>().Property(incident => incident.LastEventAt)
            .HasConversion(
                value => value.ToUnixTimeMilliseconds(),
                value => DateTimeOffset.FromUnixTimeMilliseconds(value));
        modelBuilder.Entity<AuditRecord>().ToTable("AuditEntries");
        modelBuilder.Entity<SafetyAuditGapRecord>().ToTable("SafetyAuditGaps").HasKey(gap => gap.AlarmSessionId);
        modelBuilder.Entity<AlarmSessionRecord>().ToTable("AlarmSessions");
        modelBuilder.Entity<AlarmSessionRecord>().Property(session => session.UpdatedAt)
            .HasConversion(
                value => value.ToUnixTimeMilliseconds(),
                value => DateTimeOffset.FromUnixTimeMilliseconds(value));
        modelBuilder.Entity<AlarmCommandRecord>().ToTable("AlarmCommands");
        modelBuilder.Entity<PushSubscriptionRecord>().ToTable("PushSubscriptions");
        modelBuilder.Entity<MaintenanceCheckpointRecord>().ToTable("MaintenanceCheckpoints");
    }
}

public sealed class MaintenanceCheckpointRecord
{
    public required string Id { get; set; }

    public string? SnapshotCursor { get; set; }
}

public sealed class GlobalConfigurationRecord
{
    public long Id { get; set; }

    public long Revision { get; set; }

    public required string Json { get; set; }
}

public sealed class SnapshotRecord
{
    public required string Id { get; set; }

    public required string CameraId { get; set; }

    public DateTimeOffset CapturedAt { get; set; }

    public bool IsBaseline { get; set; }

    public required string FileName { get; set; }

    public Guid? IncidentId { get; set; }
}

public sealed class IncidentRecord
{
    public Guid Id { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset LastEventAt { get; set; }

    public required string Json { get; set; }

    public string SearchText { get; set; } = string.Empty;
}

public sealed class AuditRecord
{
    public long Id { get; set; }

    public required string ActorId { get; set; }

    public bool IsAdministrator { get; set; }

    public string? CloudflareIdentity { get; set; }

    public string? ObservedSourceAddress { get; set; }

    public string? ClientDescription { get; set; }

    public string? InstallationId { get; set; }

    public required string Ingress { get; set; }

    public required string Action { get; set; }

    public required string Target { get; set; }

    public required string Result { get; set; }

    public DateTimeOffset OccurredAt { get; set; }
}

public sealed class AlarmSessionRecord
{
    public Guid Id { get; set; }

    public required string Phase { get; set; }

    public required string SirenIdsJson { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SafetyAuditGapRecord
{
    public Guid AlarmSessionId { get; set; }

    public DateTimeOffset InterruptedAt { get; set; }

    public DateTimeOffset RecoveredAt { get; set; }

    public required string RecoveryActorId { get; set; }

    public string? OriginalActorId { get; set; }

    public string? OriginalIngress { get; set; }

    public bool ClaimsOriginalDelivery { get; set; }
}

public sealed class PushSubscriptionRecord
{
    public Guid Id { get; set; }

    public required string OwnerId { get; set; }

    public required string InstallationId { get; set; }

    public required string InstallationName { get; set; }

    public required string EndpointFingerprint { get; set; }

    public required string ProtectedEndpoint { get; set; }

    public DateTimeOffset? LastDeliveryAt { get; set; }

    public string? LastDeliveryResult { get; set; }

    public bool Expired { get; set; }
}

public sealed class AlarmCommandRecord
{
    public long Id { get; set; }

    public Guid SessionId { get; set; }

    public required string SirenId { get; set; }

    public bool Enabled { get; set; }

    public int Attempt { get; set; }

    public bool Succeeded { get; set; }

    public DateTimeOffset OccurredAt { get; set; }
}
