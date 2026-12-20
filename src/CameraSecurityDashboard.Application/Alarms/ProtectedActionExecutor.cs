using CameraSecurityDashboard.Application.Audit;

namespace CameraSecurityDashboard.Application.Alarms;

public interface IAlarmSafetyJournal
{
    ValueTask<bool> TryAppendAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default);
}

public enum ProtectedActionOutcome
{
    Completed,
    AuditUnavailable,
    SafetyAttempted,
}

public sealed record ProtectedActionResult<T>(ProtectedActionOutcome Outcome, T? Value);

public sealed class ProtectedActionExecutor(IAuditWriter auditWriter, IAlarmSafetyJournal? safetyJournal)
{
    public async ValueTask<ProtectedActionResult<T>> ExecuteAsync<T>(
        AuditEnvelope envelope,
        Func<ValueTask<T>> action,
        bool isStop,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await auditWriter.WriteAsync(envelope, cancellationToken);
        }
        catch when (isStop)
        {
            try
            {
                if (safetyJournal is not null)
                {
                    _ = await safetyJournal.TryAppendAsync(envelope, cancellationToken);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Stop is the catastrophic exception: neither audit path may interlock the command.
            }

            return new(ProtectedActionOutcome.SafetyAttempted, await action());
        }
        catch
        {
            return new(ProtectedActionOutcome.AuditUnavailable, default);
        }

        return new(ProtectedActionOutcome.Completed, await action());
    }
}
