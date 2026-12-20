using CameraSecurityDashboard.Infrastructure.Media;
using CameraSecurityDashboard.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CameraSecurityDashboard.Server.Maintenance;

public sealed record BackendCapacitySnapshot(
    int ActiveMediaSessions,
    int MediaSessionCapacity,
    long IncidentRows,
    long AuditRows,
    long AlarmSessionRows,
    long AlarmCommandRows,
    bool MediaCapacityExhausted);

public sealed class BackendCapacityDiagnostics(string databasePath, BoundedMediaSessionBroker mediaSessions)
{
    public async ValueTask<BackendCapacitySnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var activeMedia = mediaSessions.ActiveCount;
        return new(
            activeMedia,
            mediaSessions.Capacity,
            await db.Incidents.LongCountAsync(cancellationToken),
            await db.AuditEntries.LongCountAsync(cancellationToken),
            await db.AlarmSessions.LongCountAsync(cancellationToken),
            await db.AlarmCommands.LongCountAsync(cancellationToken),
            activeMedia >= mediaSessions.Capacity);
    }
}
