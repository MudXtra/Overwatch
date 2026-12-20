using CameraSecurityDashboard.Application.Audit;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class SqliteSafetyAuditGapWriter(string databasePath) : ISafetyAuditGapWriter
{
    public async ValueTask WriteAsync(SafetyAuditGap gap, CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var existing = await db.SafetyAuditGaps.FindAsync([gap.AlarmSessionId], cancellationToken);
        if (existing is null)
        {
            db.SafetyAuditGaps.Add(new SafetyAuditGapRecord
            {
                AlarmSessionId = gap.AlarmSessionId,
                InterruptedAt = gap.InterruptedAt,
                RecoveredAt = gap.RecoveredAt,
                RecoveryActorId = gap.RecoveryActorId,
                OriginalActorId = gap.OriginalActorId,
                OriginalIngress = gap.OriginalIngress,
                ClaimsOriginalDelivery = gap.ClaimsOriginalDelivery,
            });
        }
        else
        {
            existing.RecoveredAt = gap.RecoveredAt;
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
