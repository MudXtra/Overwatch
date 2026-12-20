using Microsoft.EntityFrameworkCore;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class RetentionService(
    DashboardDbContext dbContext,
    Action<SnapshotRecord>? beforeSnapshotRemoval = null)
{
    private const int BatchSize = 500;

    public async Task RunAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var activityCutoff = now.AddDays(-7);
        var activitySnapshots = await dbContext.Snapshots
            .FromSql($$"""
                SELECT * FROM Snapshots
                WHERE IsBaseline = 0
                  AND julianday(CapturedAt) < julianday({{activityCutoff}})
                ORDER BY julianday(CapturedAt), Id
                LIMIT {{BatchSize}}
                """)
            .ToListAsync(cancellationToken);
        RemoveSnapshots(activitySnapshots);
        var incidents = await dbContext.Incidents
            .Where(incident => incident.LastEventAt < activityCutoff)
            .OrderBy(incident => incident.LastEventAt)
            .ThenBy(incident => incident.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        dbContext.Incidents.RemoveRange(incidents);

        var baselines = await dbContext.Snapshots
            .FromSqlRaw("""
                SELECT * FROM Snapshots
                WHERE Id IN (
                    SELECT Id FROM (
                        SELECT Id,
                               ROW_NUMBER() OVER (
                                   PARTITION BY CameraId
                                   ORDER BY julianday(CapturedAt) DESC, Id DESC) AS RetentionRank
                        FROM Snapshots
                        WHERE IsBaseline = 1
                    ) ranked
                    WHERE RetentionRank > 1
                    LIMIT 500
                )
                """)
            .ToListAsync(cancellationToken);
        RemoveSnapshots(baselines);

        var oldAudit = await dbContext.AuditEntries
            .FromSql($$"""
                SELECT * FROM AuditEntries
                WHERE julianday(OccurredAt) < julianday({{activityCutoff}})
                ORDER BY Id
                LIMIT {{BatchSize}}
                """)
            .ToListAsync(cancellationToken);
        dbContext.AuditEntries.RemoveRange(oldAudit);

        var newestSessionId = await dbContext.AlarmSessions.OrderByDescending(session => session.UpdatedAt)
            .Select(session => (Guid?)session.Id).FirstOrDefaultAsync(cancellationToken);
        var oldSessions = await dbContext.AlarmSessions
            .Where(session => session.Id != newestSessionId && session.UpdatedAt < activityCutoff)
            .OrderBy(session => session.UpdatedAt)
            .ThenBy(session => session.Id)
            .Take(BatchSize)
            .ToArrayAsync(cancellationToken);
        var oldSessionIds = oldSessions.Select(session => session.Id).ToArray();
        dbContext.AlarmCommands.RemoveRange(await dbContext.AlarmCommands
            .Where(command => oldSessionIds.Contains(command.SessionId))
            .OrderBy(command => command.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken));

        await dbContext.SaveChangesAsync(cancellationToken);

        var removableSessionIds = await dbContext.AlarmSessions
            .Where(session => oldSessionIds.Contains(session.Id) &&
                              !dbContext.AlarmCommands.Any(command => command.SessionId == session.Id))
            .Select(session => session.Id)
            .ToArrayAsync(cancellationToken);
        dbContext.AlarmSessions.RemoveRange(oldSessions.Where(session => removableSessionIds.Contains(session.Id)));

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private void RemoveSnapshots(IEnumerable<SnapshotRecord> snapshots)
    {
        var records = snapshots.ToArray();
        foreach (var snapshot in records)
        {
            beforeSnapshotRemoval?.Invoke(snapshot);
        }
        dbContext.Snapshots.RemoveRange(records);
    }
}
