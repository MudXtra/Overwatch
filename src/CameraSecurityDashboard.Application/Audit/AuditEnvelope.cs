namespace CameraSecurityDashboard.Application.Audit;

public sealed record AuditEnvelope
{
    public AuditEnvelope(
        string actorId,
        bool isAdministrator,
        string ingress,
        string action,
        string target,
        string result,
        DateTimeOffset occurredAt,
        string? cloudflareIdentity = null,
        string? observedSourceAddress = null,
        string? clientDescription = null,
        string? installationId = null)
    {
        ActorId = RequireSafe(actorId, nameof(actorId));
        IsAdministrator = isAdministrator;
        Ingress = RequireSafe(ingress, nameof(ingress));
        Action = RequireSafe(action, nameof(action));
        Target = RequireSafe(target, nameof(target));
        Result = RequireSafe(result, nameof(result));
        CloudflareIdentity = cloudflareIdentity is null
            ? null
            : RequireSafe(cloudflareIdentity, nameof(cloudflareIdentity));
        ObservedSourceAddress = observedSourceAddress is null ? null : RequireSafe(observedSourceAddress, nameof(observedSourceAddress));
        ClientDescription = clientDescription is null ? null : RequireSafe(clientDescription, nameof(clientDescription));
        InstallationId = installationId is null ? null : RequireSafe(installationId, nameof(installationId));
        if (occurredAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Audit timestamps must be UTC.", nameof(occurredAt));
        }

        OccurredAt = occurredAt;
    }

    public string ActorId { get; init; }

    public bool IsAdministrator { get; init; }

    public string Ingress { get; init; }

    public string Action { get; init; }

    public string Target { get; init; }

    public string Result { get; init; }

    public DateTimeOffset OccurredAt { get; init; }

    public string? CloudflareIdentity { get; init; }

    public string? ObservedSourceAddress { get; init; }

    public string? ClientDescription { get; init; }

    public string? InstallationId { get; init; }

    private static string RequireSafe(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > 256)
        {
            throw new ArgumentException("Audit values must be bounded to 256 characters.", parameterName);
        }
        string[] forbidden = ["authorization:", "bearer ", "access_token", "refresh_token", "client_secret", "cf_authorization", "rtsp://", "rtsps://", "op://"];
        if (forbidden.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Audit values must not contain secret material.", parameterName);
        }

        return value;
    }
}

public interface IAuditWriter
{
    ValueTask WriteAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default);
}

public interface ISafetyAuditGapWriter
{
    ValueTask WriteAsync(SafetyAuditGap gap, CancellationToken cancellationToken = default);
}

public sealed record SafetyAuditGap(
    Guid AlarmSessionId,
    DateTimeOffset InterruptedAt,
    DateTimeOffset RecoveredAt,
    string RecoveryActorId,
    string? OriginalActorId,
    string? OriginalIngress,
    bool ClaimsOriginalDelivery)
{
    public static SafetyAuditGap Create(Guid alarmSessionId, DateTimeOffset interruptedAt, DateTimeOffset recoveredAt) =>
        new(alarmSessionId, interruptedAt, recoveredAt, "system-recovery", null, null, false);
}
