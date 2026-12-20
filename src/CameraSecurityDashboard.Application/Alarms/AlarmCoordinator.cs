using CameraSecurityDashboard.Domain.Alarms;
using CameraSecurityDashboard.Application.Audit;

namespace CameraSecurityDashboard.Application.Alarms;

public sealed record AlarmCoordinatorSnapshot(
    Guid SessionId,
    AlarmPhase Phase,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string>? SirenIds = null);

public interface IAlarmCommandPort
{
    ValueTask<bool> SetAsync(string sirenId, bool enabled, TimeSpan? maximumOnDuration, CancellationToken cancellationToken);

    /// <summary>Every siren this port can command. Stop always targets all of them, whatever the recorded session.</summary>
    IReadOnlyList<string> MappedSirens => [];

    /// <summary>Alarm-wide companion action (an announcement) on start and on every stop. Best effort.</summary>
    ValueTask CompanionAsync(bool alarmActive, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

public interface IAlarmStateStore
{
    ValueTask<AlarmCoordinatorSnapshot?> LoadAsync(CancellationToken cancellationToken);

    ValueTask SaveAsync(AlarmCoordinatorSnapshot snapshot, CancellationToken cancellationToken);
}

public sealed record AlarmCommandResult(
    Guid SessionId,
    string SirenId,
    bool Enabled,
    int Attempt,
    bool Succeeded,
    DateTimeOffset OccurredAt);

public interface IAlarmCommandJournal
{
    ValueTask AppendAsync(AlarmCommandResult result, CancellationToken cancellationToken);
}

public sealed class AlarmControlPathException(string message) : Exception(message);

public sealed class AlarmCoordinator(
    TimeProvider timeProvider,
    IAlarmCommandPort commandPort,
    IAlarmStateStore stateStore,
    IReadOnlyList<string> enabledSirens,
    int stopAttemptLimit = 3,
    IAlarmCommandJournal? commandJournal = null,
    ISafetyAuditGapWriter? safetyAuditGapWriter = null) : IDisposable
{
    private readonly AlarmStateMachine _machine = new(timeProvider);
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private Guid _sessionId;
    private string[] _sessionSirens = NormalizeSirens(enabledSirens);
    private readonly Queue<DateTimeOffset> _stopResends = new();

    /// <summary>
    /// Every stop sends OFF at once and again at these offsets. A siren's cloud can drop an OFF that arrives while its ON is
    /// still in flight, and no reported state proves silence, so the OFF is simply repeated.
    /// </summary>
    public static readonly TimeSpan[] StopResendOffsets = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    public AlarmPhase Phase => _machine.Phase;

    public AlarmIntent CreateIntent()
    {
        lock (_machine)
        {
            return _machine.CreateIntent();
        }
    }

    public async ValueTask<bool> ConfirmAsync(AlarmIntent intent, CancellationToken cancellationToken = default)
        => await ConfirmAsync(intent, _sessionSirens, cancellationToken);

    public async ValueTask<bool> ConfirmAsync(
        AlarmIntent intent,
        IReadOnlyList<string> sirenIds,
        CancellationToken cancellationToken = default)
    {
        var confirmedSirens = NormalizeSirens(sirenIds);
        if (confirmedSirens.Length == 0)
        {
            return false;
        }

        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            lock (_machine)
            {
                if (!_machine.Confirm(intent))
                {
                    return false;
                }
            }

            _sessionId = Guid.NewGuid();
            _sessionSirens = confirmedSirens;
            await PersistAsync(cancellationToken);
            await ApplyPhaseAsync(enabled: true, cancellationToken);
            if (_machine.Phase is AlarmPhase.On)
            {
                await CompanionBestEffortAsync(alarmActive: true);
            }
            return _machine.Phase is AlarmPhase.On;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async ValueTask TickAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            await ResendStopAsync();
            var previous = _machine.Phase;
            _machine.Advance();
            if (_machine.Phase == previous)
            {
                return;
            }

            if (!await PersistBestEffortAsync())
            {
                _machine.CommandPathLost();
                await ReconcileStopAsync(stateUncertain: true);
                return;
            }
            await ApplyPhaseAsync(_machine.Phase is AlarmPhase.On, cancellationToken);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(CancellationToken.None);
        try
        {
            // Stop is never a no-op: whatever the recorded state, every mapped siren is sent OFF. A recorded "Stopped" can be
            // wrong (an OFF that raced an in-flight ON was lost by the siren's cloud while the app believed it stopped).
            _sessionSirens = NormalizeSirens(_sessionSirens.Concat(commandPort.MappedSirens));
            if (_machine.Phase is not AlarmPhase.Stopped)
            {
                _machine.RequestStop();
            }
            var stateUncertain = !await PersistBestEffortAsync();
            await ReconcileStopAsync(stateUncertain);
            await CompanionBestEffortAsync(alarmActive: false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async ValueTask RecoverAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = await stateStore.LoadAsync(cancellationToken);
            if (snapshot is null || snapshot.Phase is AlarmPhase.Stopped)
            {
                return;
            }

            _sessionId = snapshot.SessionId;
            _sessionSirens = NormalizeSirens(snapshot.SirenIds ?? enabledSirens);
            if (_sessionSirens.Length == 0)
            {
                _machine.RestoreInterrupted();
                _machine.CommandPathLost();
                await PersistBestEffortAsync();
                return;
            }
            _machine.RestoreInterrupted();
            var stateUncertain = !await PersistBestEffortAsync();
            await ReconcileStopAsync(stateUncertain);
            if (safetyAuditGapWriter is not null)
            {
                try
                {
                    await safetyAuditGapWriter.WriteAsync(
                        SafetyAuditGap.Create(snapshot.SessionId, snapshot.UpdatedAt, timeProvider.GetUtcNow()),
                        cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Alarm recovery is never interlocked on either durable audit path.
                }
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async ValueTask ApplyPhaseAsync(bool enabled, CancellationToken cancellationToken)
    {
        var controlPathLost = false;
        foreach (var siren in _sessionSirens)
        {
            try
            {
                var succeeded = await commandPort.SetAsync(
                    siren, enabled, enabled ? TimeSpan.FromSeconds(30) : null, cancellationToken);
                controlPathLost |= !succeeded;
                await JournalBestEffortAsync(new(
                    _sessionId, siren, enabled, 1, succeeded, timeProvider.GetUtcNow()), cancellationToken);
            }
            catch (Exception)
            {
                controlPathLost = true;
                await JournalBestEffortAsync(new(
                    _sessionId, siren, enabled, 1, false, timeProvider.GetUtcNow()), cancellationToken);
            }
        }

        if (controlPathLost)
        {
            _machine.CommandPathLost();
            var stateUncertain = !await PersistBestEffortAsync();
            await ReconcileStopAsync(stateUncertain);
            await CompanionBestEffortAsync(alarmActive: false);
        }
    }

    private async ValueTask ReconcileStopAsync(bool stateUncertain)
    {
        _stopResends.Clear();
        foreach (var offset in StopResendOffsets) _stopResends.Enqueue(timeProvider.GetUtcNow() + offset);
        for (var attempt = 0; attempt < stopAttemptLimit; attempt++)
        {
            var allStopped = true;
            foreach (var siren in _sessionSirens)
            {
                var stopped = false;
                try
                {
                    stopped = await commandPort.SetAsync(siren, false, null, CancellationToken.None);
                }
                catch (Exception)
                {
                    // Continue issuing Stop to every enabled siren; uncertainty is reconciled as a set.
                }

                allStopped &= stopped;
                await JournalBestEffortAsync(new(
                    _sessionId, siren, false, attempt + 1, stopped, timeProvider.GetUtcNow()), CancellationToken.None);
            }

            if (allStopped && !stateUncertain)
            {
                _machine.ReconcileStopped();
                if (!await PersistBestEffortAsync())
                {
                    _machine.CommandPathLost();
                    await PersistBestEffortAsync();
                }
                return;
            }
        }

        _machine.CommandPathLost();
        await PersistBestEffortAsync();
    }

    /// <summary>Sends the scheduled repeat OFFs of the last stop to every session siren, unless an alarm is on again.</summary>
    private async ValueTask ResendStopAsync()
    {
        if (_stopResends.Count == 0 || timeProvider.GetUtcNow() < _stopResends.Peek()) return;
        while (_stopResends.Count > 0 && timeProvider.GetUtcNow() >= _stopResends.Peek()) _stopResends.Dequeue();
        if (_machine.Phase is AlarmPhase.On or AlarmPhase.Break) return;
        foreach (var siren in _sessionSirens)
        {
            var stopped = false;
            try
            {
                stopped = await commandPort.SetAsync(siren, false, null, CancellationToken.None);
            }
            catch (Exception)
            {
                // The next scheduled repeat, or the user's next Stop, tries again.
            }
            await JournalBestEffortAsync(new(
                _sessionId, siren, false, 0, stopped, timeProvider.GetUtcNow()), CancellationToken.None);
        }
    }

    private async ValueTask CompanionBestEffortAsync(bool alarmActive)
    {
        try
        {
            await commandPort.CompanionAsync(alarmActive, CancellationToken.None);
        }
        catch (Exception)
        {
            // Announcements never interlock siren commands.
        }
    }

    private ValueTask PersistAsync(CancellationToken cancellationToken) =>
        stateStore.SaveAsync(new(_sessionId, _machine.Phase, timeProvider.GetUtcNow(), _sessionSirens), cancellationToken);

    private async ValueTask<bool> PersistBestEffortAsync()
    {
        try
        {
            await PersistAsync(CancellationToken.None);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async ValueTask JournalBestEffortAsync(AlarmCommandResult result, CancellationToken cancellationToken)
    {
        if (commandJournal is null)
        {
            return;
        }

        try
        {
            await commandJournal.AppendAsync(result, cancellationToken);
        }
        catch (Exception)
        {
            // Command safety and Stop reconciliation must not wait on the ordinary result journal.
        }
    }

    private static string[] NormalizeSirens(IEnumerable<string> sirens) => sirens
        .Where(siren => !string.IsNullOrWhiteSpace(siren))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    public void Dispose() => _operationGate.Dispose();
}
