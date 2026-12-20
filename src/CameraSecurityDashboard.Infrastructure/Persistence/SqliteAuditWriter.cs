using CameraSecurityDashboard.Application.Audit;
using Microsoft.EntityFrameworkCore;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class SqliteAuditWriter(string databasePath) : IAuditWriter
{
    public async ValueTask WriteAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        db.AuditEntries.Add(new AuditRecord
        {
            ActorId = envelope.ActorId,
            IsAdministrator = envelope.IsAdministrator,
            CloudflareIdentity = envelope.CloudflareIdentity,
            ObservedSourceAddress = envelope.ObservedSourceAddress,
            ClientDescription = envelope.ClientDescription,
            InstallationId = envelope.InstallationId,
            Ingress = envelope.Ingress,
            Action = envelope.Action,
            Target = envelope.Target,
            Result = envelope.Result,
            OccurredAt = envelope.OccurredAt,
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async ValueTask<IReadOnlyList<AuditEnvelope>> ReadLatestAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 1000);
        await using var db = DashboardDbContext.Create(databasePath);
        var records = await db.AuditEntries.AsNoTracking()
            .OrderByDescending(entry => entry.Id)
            .Take(limit)
            .ToArrayAsync(cancellationToken);
        return records.Select(entry => new AuditEnvelope(
            entry.ActorId, entry.IsAdministrator, entry.Ingress, entry.Action, entry.Target,
            entry.Result, entry.OccurredAt, entry.CloudflareIdentity, entry.ObservedSourceAddress,
            entry.ClientDescription, entry.InstallationId)).ToArray();
    }
}
