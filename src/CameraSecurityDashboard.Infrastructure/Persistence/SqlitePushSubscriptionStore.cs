using System.Security.Cryptography;
using System.Text;
using CameraSecurityDashboard.Application.Notifications;
using CameraSecurityDashboard.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class SqlitePushSubscriptionStore(
    string databasePath,
    AesGcmSecretProtector protector,
    int capacity)
{
    public async ValueTask<PushSubscriptionMetadata> EnrollAsync(
        string ownerId,
        string installationId,
        string installationName,
        string endpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(installationName);
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri) || endpointUri.Scheme is not "https")
        {
            throw new ArgumentException("Push endpoints must be absolute HTTPS addresses.", nameof(endpoint));
        }

        await using var db = DashboardDbContext.Create(databasePath);
        if (await db.PushSubscriptions.CountAsync(cancellationToken) >= capacity)
        {
            throw new InvalidOperationException("The durable push subscription capacity is exhausted.");
        }

        var record = new PushSubscriptionRecord
        {
            Id = Guid.NewGuid(),
            OwnerId = ownerId,
            InstallationId = installationId,
            InstallationName = installationName,
            EndpointFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))),
            ProtectedEndpoint = protector.Protect(endpoint),
            Expired = false,
        };
        db.PushSubscriptions.Add(record);
        await db.SaveChangesAsync(cancellationToken);
        return ToMetadata(record);
    }

    public async ValueTask<IReadOnlyList<PushSubscriptionMetadata>> ListAsync(
        string actorId,
        bool isAdministrator,
        CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var query = db.PushSubscriptions.AsNoTracking();
        if (!isAdministrator)
        {
            query = query.Where(subscription => subscription.OwnerId == actorId);
        }

        return await query.OrderBy(subscription => subscription.InstallationName)
            .Select(subscription => new PushSubscriptionMetadata(
                subscription.Id,
                subscription.OwnerId,
                subscription.InstallationId,
                subscription.InstallationName,
                subscription.EndpointFingerprint,
                subscription.LastDeliveryAt,
                subscription.Expired,
                subscription.LastDeliveryResult))
            .ToArrayAsync(cancellationToken);
    }

    public async ValueTask<string?> GetEndpointForDeliveryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var subscription = await db.PushSubscriptions.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == id && !candidate.Expired, cancellationToken);
        return subscription is null ? null : protector.Unprotect(subscription.ProtectedEndpoint);
    }

    public async ValueTask<string?> GetEndpointForTestAsync(
        Guid id,
        string actorId,
        bool isAdministrator,
        CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var query = db.PushSubscriptions.AsNoTracking()
            .Where(candidate => candidate.Id == id && !candidate.Expired);
        if (!isAdministrator)
        {
            query = query.Where(candidate => candidate.OwnerId == actorId);
        }
        var protectedEndpoint = await query.Select(candidate => candidate.ProtectedEndpoint)
            .SingleOrDefaultAsync(cancellationToken);
        return protectedEndpoint is null ? null : protector.Unprotect(protectedEndpoint);
    }

    public async ValueTask RecordDeliveryAsync(
        Guid id,
        DateTimeOffset occurredAt,
        PushTestDeliveryResult result,
        CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        await db.PushSubscriptions.Where(subscription => subscription.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(subscription => subscription.LastDeliveryAt, occurredAt)
                .SetProperty(subscription => subscription.LastDeliveryResult, result.ToString().ToLowerInvariant()),
                cancellationToken);
    }

    public async ValueTask MarkExpiredAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        await db.PushSubscriptions.Where(subscription => subscription.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(subscription => subscription.Expired, true), cancellationToken);
    }

    public async ValueTask<bool> RevokeAsync(
        Guid id,
        string actorId,
        bool isAdministrator,
        CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var query = db.PushSubscriptions.Where(subscription => subscription.Id == id);
        if (!isAdministrator)
        {
            query = query.Where(subscription => subscription.OwnerId == actorId);
        }

        return await query.ExecuteDeleteAsync(cancellationToken) == 1;
    }

    private static PushSubscriptionMetadata ToMetadata(PushSubscriptionRecord record) => new(
        record.Id,
        record.OwnerId,
        record.InstallationId,
        record.InstallationName,
        record.EndpointFingerprint,
        record.LastDeliveryAt,
        record.Expired,
        record.LastDeliveryResult);
}
