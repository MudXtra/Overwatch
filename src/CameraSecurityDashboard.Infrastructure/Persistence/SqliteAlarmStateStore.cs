using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Domain.Alarms;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class SqliteAlarmStateStore(string databasePath) : IAlarmStateStore
{
    public async ValueTask<AlarmCoordinatorSnapshot?> LoadAsync(CancellationToken cancellationToken)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var latest = await db.AlarmSessions.AsNoTracking()
            .OrderByDescending(session => session.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return latest is null || !Enum.TryParse<AlarmPhase>(latest.Phase, out var phase)
            ? null
            : new(latest.Id, phase, latest.UpdatedAt, DeserializeSirens(latest.SirenIdsJson));
    }

    public async ValueTask SaveAsync(AlarmCoordinatorSnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var record = await db.AlarmSessions.FindAsync([snapshot.SessionId], cancellationToken);
        if (record is null)
        {
            db.AlarmSessions.Add(new AlarmSessionRecord
            {
                Id = snapshot.SessionId,
                Phase = snapshot.Phase.ToString(),
                SirenIdsJson = SerializeSirens(snapshot.SirenIds),
                UpdatedAt = snapshot.UpdatedAt,
            });
        }
        else
        {
            record.Phase = snapshot.Phase.ToString();
            record.SirenIdsJson = SerializeSirens(snapshot.SirenIds);
            record.UpdatedAt = snapshot.UpdatedAt;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static string SerializeSirens(IReadOnlyList<string>? sirens) =>
        JsonSerializer.Serialize(sirens ?? []);

    private static string[] DeserializeSirens(string json) =>
        JsonSerializer.Deserialize<string[]>(json) ?? [];
}
