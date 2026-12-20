using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Application.Audit;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Domain.Alarms;

namespace CameraSecurityDashboard.Server.Alarms;

public sealed record AlarmActivationIntent(
    Guid Id,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> EnabledSirens);

public sealed class AlarmApiRuntime : IDisposable
{
    private readonly IDashboardConfigurationStore _configurationStore;
    private readonly AlarmCoordinator _coordinator;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PendingAlarmIntent? _pendingIntent;

    public AlarmApiRuntime(
        TimeProvider timeProvider,
        IDashboardConfigurationStore configurationStore,
        IAlarmCommandPort commandPort,
        IAlarmStateStore stateStore,
        IAlarmCommandJournal? commandJournal = null,
        ISafetyAuditGapWriter? safetyAuditGapWriter = null)
    {
        _configurationStore = configurationStore;
        _coordinator = new(
            timeProvider,
            commandPort,
            stateStore,
            [],
            commandJournal: commandJournal,
            safetyAuditGapWriter: safetyAuditGapWriter);
    }

    public AlarmPhase Phase => _coordinator.Phase;

    public async ValueTask<AlarmActivationIntent?> CreateIntentAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_coordinator.Phase is not AlarmPhase.Stopped)
            {
                return null;
            }

            var configuration = await _configurationStore.ReadAsync(cancellationToken);
            var sirens = NormalizeSirens(configuration.Configuration.EnabledSirens);
            if (sirens.Length == 0)
            {
                return null;
            }

            var displayNames = new List<string>(sirens.Length);
            foreach (var siren in sirens)
            {
                if (!SirenDisplayRegistry.TryGetDisplayName(siren, out var displayName))
                {
                    return null;
                }
                displayNames.Add(displayName);
            }

            var intent = _coordinator.CreateIntent();
            _pendingIntent = new(intent, sirens);
            return new(intent.Id, intent.ExpiresAt, displayNames);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<bool> ConfirmAsync(Guid intentId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_pendingIntent is not { } pending || pending.Intent.Id != intentId)
            {
                return false;
            }

            _pendingIntent = null;
            var configuration = await _configurationStore.ReadAsync(cancellationToken);
            var currentSirens = NormalizeSirens(configuration.Configuration.EnabledSirens);
            if (!pending.Sirens.SequenceEqual(currentSirens, StringComparer.Ordinal))
            {
                return false;
            }

            return await _coordinator.ConfirmAsync(pending.Intent, pending.Sirens, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _pendingIntent = null;
            await _coordinator.StopAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask RecoverAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _pendingIntent = null;
            await _coordinator.RecoverAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask TickAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await _coordinator.TickAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _coordinator.Dispose();
        _gate.Dispose();
    }

    private static string[] NormalizeSirens(IEnumerable<string> sirens) => sirens
        .Where(siren => !string.IsNullOrWhiteSpace(siren))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private sealed record PendingAlarmIntent(AlarmIntent Intent, IReadOnlyList<string> Sirens);
}

public sealed class InMemoryAlarmStateStore : IAlarmStateStore
{
    private readonly object _gate = new();
    private AlarmCoordinatorSnapshot? _snapshot;

    public ValueTask<AlarmCoordinatorSnapshot?> LoadAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_snapshot);
        }
    }

    public ValueTask SaveAsync(AlarmCoordinatorSnapshot snapshot, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _snapshot = snapshot;
        }

        return ValueTask.CompletedTask;
    }
}

public sealed class FailClosedAlarmCommandPort : IAlarmCommandPort
{
    public ValueTask<bool> SetAsync(
        string sirenId,
        bool enabled,
        TimeSpan? maximumOnDuration,
        CancellationToken cancellationToken) => ValueTask.FromResult(false);
}

public sealed class InMemoryAlarmSafetyJournal : IAlarmSafetyJournal
{
    private readonly object _gate = new();
    private readonly Queue<AuditEnvelope> _entries = new();

    public ValueTask<bool> TryAppendAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            while (_entries.Count >= 32)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(envelope);
        }

        return ValueTask.FromResult(true);
    }
}
