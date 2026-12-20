using System.Security.Cryptography;
using System.Text;

namespace CameraSecurityDashboard.Application.Notifications;

public sealed record PushSubscriptionMetadata(
    Guid Id,
    string OwnerId,
    string InstallationId,
    string InstallationName,
    string EndpointFingerprint,
    DateTimeOffset? LastDeliveryAt,
    bool Expired,
    string? LastDeliveryResult = null);

public enum PushTestDeliveryResult
{
    Succeeded,
    Failed,
    Unavailable,
}

public interface IPushTestDeliveryPort
{
    ValueTask<PushTestDeliveryResult> SendTestAsync(string endpoint, CancellationToken cancellationToken);
}

public sealed class PushSubscriptionRegistry(int capacity)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, PushSubscriptionMetadata> _entries = [];

    public PushSubscriptionMetadata Enroll(string ownerId, string installationName, string endpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(installationName);
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not "https")
        {
            throw new ArgumentException("Push endpoints must be absolute HTTPS addresses.", nameof(endpoint));
        }

        lock (_gate)
        {
            if (_entries.Count >= capacity)
            {
                throw new InvalidOperationException("The bounded subscription capacity is exhausted.");
            }

            var metadata = new PushSubscriptionMetadata(
                Guid.NewGuid(), ownerId, Guid.NewGuid().ToString("N"), installationName,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))), null, false);
            _entries.Add(metadata.Id, metadata);
            return metadata;
        }
    }

    public bool Revoke(Guid id, string actorId, bool isAdministrator)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(id, out var entry) &&
                   (isAdministrator || entry.OwnerId.Equals(actorId, StringComparison.Ordinal)) &&
                   _entries.Remove(id);
        }
    }

    public IReadOnlyList<PushSubscriptionMetadata> List(string actorId, bool isAdministrator)
    {
        lock (_gate)
        {
            return _entries.Values
                .Where(entry => isAdministrator || entry.OwnerId.Equals(actorId, StringComparison.Ordinal))
                .ToArray();
        }
    }
}
