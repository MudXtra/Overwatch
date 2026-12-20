using CameraSecurityDashboard.Application.Alarms;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class SqliteAlarmCommandJournal(string databasePath) : IAlarmCommandJournal
{
    public async ValueTask AppendAsync(AlarmCommandResult result, CancellationToken cancellationToken)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        db.AlarmCommands.Add(new AlarmCommandRecord
        {
            SessionId = result.SessionId,
            SirenId = result.SirenId,
            Enabled = result.Enabled,
            Attempt = result.Attempt,
            Succeeded = result.Succeeded,
            OccurredAt = result.OccurredAt,
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
