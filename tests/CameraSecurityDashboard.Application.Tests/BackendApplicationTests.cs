using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Application.Audit;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Application.Events;
using CameraSecurityDashboard.Application.Incidents;
using CameraSecurityDashboard.Application.HomeAssistant;
using CameraSecurityDashboard.Application.Maintenance;
using CameraSecurityDashboard.Application.Storage;
using CameraSecurityDashboard.Domain.Alarms;
using CameraSecurityDashboard.Domain.Incidents;

namespace CameraSecurityDashboard.Application.Tests;

public sealed class BackendApplicationTests
{
    [Fact]
    public void EventSequencerDeduplicatesBoundsAndSignalsGaps()
    {
        var sequencer = new NormalizedEventSequencer(capacity: 3);

        Assert.Equal(SequenceResult.Accepted, sequencer.Accept(new(1, "sample-camera-01", SecurityActivity.Person, Utc(0))));
        Assert.Equal(SequenceResult.Duplicate, sequencer.Accept(new(1, "sample-camera-01", SecurityActivity.Person, Utc(0))));
        Assert.Equal(SequenceResult.Gap, sequencer.Accept(new(3, "sample-camera-03", SecurityActivity.Vehicle, Utc(1))));
        Assert.Equal(SequenceResult.Gap, sequencer.Accept(new(2, "sample-camera-05", SecurityActivity.GenericMotion, Utc(2))));
        Assert.Single(sequencer.Events);
    }

    [Fact]
    public void EventSequencerBoundsItsDeduplicationState()
    {
        var sequencer = new NormalizedEventSequencer(capacity: 3);
        for (var sequence = 1; sequence <= 100; sequence++)
        {
            Assert.Equal(SequenceResult.Accepted, sequencer.Accept(
                new(sequence, "sample-camera-01", SecurityActivity.Person, Utc(sequence))));
        }

        var field = typeof(NormalizedEventSequencer).GetField(
            "_seen", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var tracked = Assert.IsType<HashSet<long>>(field?.GetValue(sequencer));
        Assert.True(tracked.Count <= 3, $"Deduplication state retained {tracked.Count} entries for capacity 3.");
        Assert.Equal(SequenceResult.Duplicate, sequencer.Accept(
            new(1, "sample-camera-01", SecurityActivity.Person, Utc(1))));
    }

    [Fact]
    public void IncidentCoordinatorGroupsGloballyAndClosesDeterministically()
    {
        var coordinator = new IncidentCoordinator();
        var first = coordinator.Apply(new(1, "sample-camera-01", SecurityActivity.Person, Utc(0)));
        var related = coordinator.Apply(new(2, "sample-camera-08", SecurityActivity.GenericMotion, Utc(120)));
        var next = coordinator.Apply(new(3, "sample-camera-05", SecurityActivity.Vehicle, Utc(241)));

        Assert.Equal(first.Id, related.Id);
        Assert.NotEqual(first.Id, next.Id);
        Assert.Equal(2, first.Events.Count);
    }

    [Fact]
    public void ConfigurationUpdatesRequireCurrentRevision()
    {
        var store = new RevisionedConfigurationStore(new DashboardConfiguration([], []));
        var original = store.Read();

        Assert.Equal(ConfigurationUpdateResult.Updated, store.TryUpdate(original.Revision, new(["sample-camera-01"], [])));
        Assert.Equal(ConfigurationUpdateResult.Conflict, store.TryUpdate(original.Revision, new(["sample-camera-05"], [])));
        Assert.Equal(1, store.Read().Revision);
    }

    [Fact]
    public void StorageCapacityFailsVisiblyUntilThresholdIsApprovedAndConfigured()
    {
        var unconfigured = new StorageCapacityPolicy(null).Evaluate(
            freeBytes: 14L * 1024 * 1024 * 1024,
            projectedSevenDayBytes: 2L * 1024 * 1024 * 1024,
            peakWriteReserveBytes: 512L * 1024 * 1024);
        var configured = new StorageCapacityPolicy(4L * 1024 * 1024 * 1024).Evaluate(
            freeBytes: 14L * 1024 * 1024 * 1024,
            projectedSevenDayBytes: 2L * 1024 * 1024 * 1024,
            peakWriteReserveBytes: 512L * 1024 * 1024);

        Assert.Equal(StorageCapacityState.Unconfigured, unconfigured.State);
        Assert.False(unconfigured.AllowSnapshotWrites);
        Assert.Equal(StorageCapacityState.Healthy, configured.State);
        Assert.True(configured.AllowSnapshotWrites);
    }

    [Fact]
    public void AuditEnvelopeRejectsSecretShapedValuesAndGapCannotInventActor()
    {
        Assert.Throws<ArgumentException>(() => new AuditEnvelope(
            "user-1", false, "lan", "activate", "access_token=secret", "accepted", Utc(0)));

        var gap = SafetyAuditGap.Create(Guid.NewGuid(), Utc(0), Utc(30));
        Assert.Null(gap.OriginalActorId);
        Assert.Null(gap.OriginalIngress);
        Assert.False(gap.ClaimsOriginalDelivery);
        Assert.Equal("system-recovery", gap.RecoveryActorId);
    }

    [Fact]
    public async Task ProtectedActionFailsClosedOnAuditFailureButStopStillAttemptsSafetyPath()
    {
        var audit = new FailingAuditWriter();
        var safety = new RecordingSafetyJournal();
        var executor = new ProtectedActionExecutor(audit, safety);
        var envelope = new AuditEnvelope("user-1", false, "lan", "configure", "global", "accepted", Utc(0));

        var protectedResult = await executor.ExecuteAsync(envelope, () => ValueTask.FromResult("released"), isStop: false);
        var stopResult = await executor.ExecuteAsync(envelope with { Action = "stop" }, () => ValueTask.FromResult("attempted"), isStop: true);

        Assert.Equal(ProtectedActionOutcome.AuditUnavailable, protectedResult.Outcome);
        Assert.Null(protectedResult.Value);
        Assert.Equal(ProtectedActionOutcome.SafetyAttempted, stopResult.Outcome);
        Assert.Equal("attempted", stopResult.Value);
        Assert.Single(safety.Envelopes);
    }

    [Fact]
    public async Task StopStillRunsWhenBothDurableAuditPathsThrow()
    {
        var executor = new ProtectedActionExecutor(new FailingAuditWriter(), new FailingSafetyJournal());
        var executed = false;

        var result = await executor.ExecuteAsync(
            new AuditEnvelope("user-1", false, "lan", "stop", "global", "attempted", Utc(0)),
            () =>
            {
                executed = true;
                return ValueTask.FromResult("attempted");
            },
            isStop: true);

        Assert.True(executed);
        Assert.Equal(ProtectedActionOutcome.SafetyAttempted, result.Outcome);
    }

    [Fact]
    public async Task CapabilityPortRejectsArbitraryEntitiesAndCrossCameraCommands()
    {
        var transport = new RecordingHomeAssistantTransport();
        var port = new CapabilityCommandPort(
            transport,
            new Dictionary<(string, string), CameraCommand[]>
            {
                [("sample-camera-04", "siren.sample_camera_04")] = [CameraCommand.SirenOn, CameraCommand.SirenOff],
            });

        Assert.True(await port.SendAsync("sample-camera-04", "siren.sample_camera_04", CameraCommand.SirenOn));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            port.SendAsync("sample-camera-08", "siren.sample_camera_04", CameraCommand.SirenOn).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            port.SendAsync("sample-camera-04", "siren.sample_camera_04", CameraCommand.Snapshot).AsTask());
        Assert.Single(transport.Commands);
    }

    [Fact]
    public async Task AlarmControlLossStopsSchedulingAndUsesBoundedDeduplicatedStopRecovery()
    {
        var clock = new ManualTimeProvider(Utc(0));
        var commands = new FailingAlarmPort();
        var store = new RecordingAlarmStore();
        var coordinator = new AlarmCoordinator(clock, commands, store, ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 3);

        Assert.False(await coordinator.ConfirmAsync(coordinator.CreateIntent()));
        Assert.Equal(AlarmPhase.Unknown, coordinator.Phase);
        Assert.Equal(3, commands.StopAttemptsByDevice["sample-camera-04"]);
        Assert.Equal(3, commands.StopAttemptsByDevice["sample-camera-08"]);

        clock.Advance(TimeSpan.FromMinutes(2));
        await coordinator.TickAsync();
        Assert.Equal(2, commands.Commands.Count(command => command.Enabled));
        Assert.Equal(AlarmPhase.Unknown, store.Snapshot!.Phase);
    }

    [Fact]
    public async Task AutomaticControlLossCannotBeInterlockedByUnknownStateSaveFailure()
    {
        var commands = new FailedOnSuccessfulStopPort();
        var store = new FailSecondSaveAlarmStore();
        using var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(0)), commands, store,
            ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 1);

        Assert.False(await coordinator.ConfirmAsync(coordinator.CreateIntent()));

        Assert.Equal(AlarmPhase.Unknown, coordinator.Phase);
        Assert.Equal(2, commands.Commands.Count(command => command.Enabled));
        Assert.Equal(["sample-camera-04", "sample-camera-08"], commands.Commands
            .Where(command => !command.Enabled).Select(command => command.SirenId));
        Assert.Equal(3, store.SaveCount);
    }

    [Fact]
    public async Task AutomaticControlLossIgnoresCallerCancellationDuringSafetyClosure()
    {
        using var cancellation = new CancellationTokenSource();
        var commands = new CancelAfterFirstOnPort(cancellation);
        using var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(0)), commands, new RecordingAlarmStore(),
            ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 1);

        Assert.False(await coordinator.ConfirmAsync(coordinator.CreateIntent(), cancellation.Token));

        Assert.Equal(["sample-camera-04", "sample-camera-08"], commands.StopTargets);
        Assert.DoesNotContain(commands.Commands.SkipWhile(command => command.Enabled), command => command.Enabled);
    }

    [Fact]
    public async Task AlarmPhaseCommandsContinueAcrossDeviceFailureBeforeEnteringUnknown()
    {
        var commands = new FirstOnCommandFailsAlarmPort();
        var store = new RecordingAlarmStore();
        var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(0)), commands, store, ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 1);

        Assert.False(await coordinator.ConfirmAsync(coordinator.CreateIntent()));

        Assert.Contains(commands.Commands, command => command == ("sample-camera-04", true));
        Assert.Contains(commands.Commands, command => command == ("sample-camera-08", true));
        Assert.Equal(AlarmPhase.Stopped, coordinator.Phase);
    }

    [Fact]
    public async Task FailedBreakCommandEntersUnknownAndNeverSchedulesALaterOnPhase()
    {
        var clock = new ManualTimeProvider(Utc(0));
        var commands = new FailedBreakAlarmPort();
        var store = new RecordingAlarmStore();
        var coordinator = new AlarmCoordinator(
            clock, commands, store, ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 1);

        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent()));
        clock.Advance(TimeSpan.FromSeconds(30));
        await coordinator.TickAsync();

        Assert.Equal(AlarmPhase.Unknown, coordinator.Phase);
        var onCommandCount = commands.Commands.Count(command => command.Enabled);

        clock.Advance(TimeSpan.FromMinutes(5));
        await coordinator.TickAsync();

        Assert.Equal(AlarmPhase.Unknown, coordinator.Phase);
        Assert.Equal(onCommandCount, commands.Commands.Count(command => command.Enabled));
    }

    [Fact]
    public async Task BreakControlLossStillOwnsEveryStopWhenUnknownSaveFailsAndCallerCancels()
    {
        var clock = new ManualTimeProvider(Utc(0));
        using var cancellation = new CancellationTokenSource();
        var commands = new CancelingBreakThenSuccessfulStopPort(cancellation);
        var store = new FailNthSaveAlarmStore(3);
        using var coordinator = new AlarmCoordinator(
            clock, commands, store, ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 1);

        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent()));
        clock.Advance(TimeSpan.FromSeconds(30));
        await coordinator.TickAsync(cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(AlarmPhase.Unknown, coordinator.Phase);
        Assert.Equal(4, commands.Commands.Count(command => !command.Enabled));
        Assert.Equal(["sample-camera-04", "sample-camera-08"], commands.Commands
            .TakeLast(2).Select(command => command.SirenId));
        var onCount = commands.Commands.Count(command => command.Enabled);
        clock.Advance(TimeSpan.FromMinutes(5));
        await coordinator.TickAsync();
        Assert.Equal(onCount, commands.Commands.Count(command => command.Enabled));
    }

    [Fact]
    public async Task StopAttemptsEveryEnabledSirenWhenOneCommandPathThrows()
    {
        var commands = new FirstStopThrowsAlarmPort();
        var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(0)), commands, new RecordingAlarmStore(),
            ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 1);

        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent()));
        await coordinator.StopAsync();

        Assert.Contains(("sample-camera-04", false), commands.Commands);
        Assert.Contains(("sample-camera-08", false), commands.Commands);
        Assert.Equal(AlarmPhase.Unknown, coordinator.Phase);
    }

    [Fact]
    public async Task ConcurrentStopCallsAreIdempotentAndDeduplicated()
    {
        var commands = new RecordingAlarmPort();
        var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(0)), commands, new RecordingAlarmStore(),
            ["sample-camera-04", "sample-camera-08"]);

        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent()));
        await Task.WhenAll(coordinator.StopAsync().AsTask(), coordinator.StopAsync().AsTask());

        Assert.Equal(AlarmPhase.Stopped, coordinator.Phase);
        // Serialized, not merged: Stop is never a no-op, so the second call sends OFF to both sirens again.
        Assert.Equal(4, commands.Commands.Count(command => !command.Enabled));
    }

    [Fact]
    public async Task StopAttemptsEverySessionSirenWhenStatePersistenceFails()
    {
        var commands = new RecordingAlarmPort();
        var store = new FailOnStoppingAlarmStore();
        var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(0)), commands, store,
            ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 1);

        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent()));
        await coordinator.StopAsync();

        Assert.Equal(["sample-camera-04", "sample-camera-08"], commands.Commands
            .Where(command => !command.Enabled).Select(command => command.SirenId));
        Assert.Equal(AlarmPhase.Unknown, coordinator.Phase);
    }

    [Fact]
    public async Task StopContainsGenericTransportFailureAndAttemptsEverySessionSiren()
    {
        var commands = new GenericFirstStopFailurePort();
        var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(0)), commands, new RecordingAlarmStore(),
            ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 1);

        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent()));
        await coordinator.StopAsync();

        Assert.Equal(["sample-camera-04", "sample-camera-08"], commands.StopTargets);
        Assert.Equal(AlarmPhase.Unknown, coordinator.Phase);
    }

    [Fact]
    public async Task StopContainsOrdinaryJournalFailureAndAttemptsEverySessionSiren()
    {
        var commands = new RecordingAlarmPort();
        var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(0)), commands, new RecordingAlarmStore(),
            ["sample-camera-04", "sample-camera-08"], stopAttemptLimit: 1,
            commandJournal: new FailingAlarmCommandJournal());

        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent()));
        await coordinator.StopAsync();

        Assert.Equal(["sample-camera-04", "sample-camera-08"], commands.Commands
            .Where(command => !command.Enabled).Select(command => command.SirenId));
        Assert.Equal(AlarmPhase.Stopped, coordinator.Phase);
    }

    [Fact]
    public async Task RestartRecoveryNeverResumesAndReconcilesEverySirenOff()
    {
        var store = new RecordingAlarmStore
        {
            Snapshot = new AlarmCoordinatorSnapshot(Guid.NewGuid(), AlarmPhase.On, Utc(0)),
        };
        var commands = new RecordingAlarmPort();
        var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(30)), commands, store, ["sample-camera-04", "sample-camera-08"]);

        await coordinator.RecoverAsync();

        Assert.Equal(AlarmPhase.Stopped, coordinator.Phase);
        Assert.Equal(["sample-camera-04", "sample-camera-08"], commands.Commands.Select(command => command.SirenId));
        Assert.All(commands.Commands, command => Assert.False(command.Enabled));
    }

    [Fact]
    public async Task RestartRecoveryRecordsOnlyProvableSafetyAuditGapFacts()
    {
        var sessionId = Guid.NewGuid();
        var store = new RecordingAlarmStore
        {
            Snapshot = new AlarmCoordinatorSnapshot(sessionId, AlarmPhase.Unknown, Utc(0)),
        };
        var gapWriter = new RecordingSafetyAuditGapWriter();
        using var coordinator = new AlarmCoordinator(
            new ManualTimeProvider(Utc(30)), new RecordingAlarmPort(), store,
            ["sample-camera-04", "sample-camera-08"], safetyAuditGapWriter: gapWriter);

        await coordinator.RecoverAsync();

        var gap = Assert.Single(gapWriter.Gaps);
        Assert.Equal(sessionId, gap.AlarmSessionId);
        Assert.Null(gap.OriginalActorId);
        Assert.Null(gap.OriginalIngress);
        Assert.False(gap.ClaimsOriginalDelivery);
        Assert.Equal("system-recovery", gap.RecoveryActorId);
    }

    [Fact]
    public async Task MaintenancePassesAreBoundedAndNeverOverlap()
    {
        var task = new BlockingMaintenanceTask();
        using var coordinator = new BackendMaintenanceCoordinator(
            new ManualTimeProvider(Utc(0)), [task]);

        var first = coordinator.TryRunOnceAsync().AsTask();
        await task.Started.Task;
        Assert.False(await coordinator.TryRunOnceAsync());
        task.Release.SetResult();

        Assert.True(await first);
        Assert.Equal(1, task.CallCount);
        Assert.Equal(Utc(0), task.ObservedAt);
    }

    private static DateTimeOffset Utc(int seconds) =>
        new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero).AddSeconds(seconds);

    private sealed class FailingAuditWriter : IAuditWriter
    {
        public ValueTask WriteAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("audit unavailable"));
    }

    private sealed class RecordingSafetyJournal : IAlarmSafetyJournal
    {
        public List<AuditEnvelope> Envelopes { get; } = [];

        public ValueTask<bool> TryAppendAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Envelopes.Add(envelope);
            return ValueTask.FromResult(true);
        }
    }

    private sealed class FailingSafetyJournal : IAlarmSafetyJournal
    {
        public ValueTask<bool> TryAppendAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<bool>(new IOException("safety journal unavailable"));
    }

    private sealed class RecordingSafetyAuditGapWriter : ISafetyAuditGapWriter
    {
        public List<SafetyAuditGap> Gaps { get; } = [];

        public ValueTask WriteAsync(SafetyAuditGap gap, CancellationToken cancellationToken = default)
        {
            Gaps.Add(gap);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingMaintenanceTask : IBackendMaintenanceTask
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CallCount { get; private set; }

        public DateTimeOffset ObservedAt { get; private set; }

        public async ValueTask RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            CallCount++;
            ObservedAt = now;
            Started.SetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class RecordingHomeAssistantTransport : IHomeAssistantCommandTransport
    {
        public List<(string EntityId, CameraCommand Command)> Commands { get; } = [];

        public ValueTask<bool> SendAsync(string entityId, CameraCommand command, CancellationToken cancellationToken)
        {
            Commands.Add((entityId, command));
            return ValueTask.FromResult(true);
        }
    }

    [Fact]
    public async Task StopWhileRecordedStoppedStillSendsOffToEveryMappedSirenAndStopsTheCompanion()
    {
        // the app recorded "stopped" after a false ON failure; the later user Stop must not be a no-op.
        var port = new MappedSirenPort();
        using var coordinator = new AlarmCoordinator(new ManualTimeProvider(Utc(0)), port, new RecordingAlarmStore(), []);

        await coordinator.StopAsync();

        Assert.Equal(AlarmPhase.Stopped, coordinator.Phase);
        Assert.Equal(["sample-camera-04", "sample-camera-08"], port.Commands.Where(command => !command.Enabled).Select(command => command.SirenId));
        Assert.Equal([false], port.Companion);
    }

    [Fact]
    public async Task ConfirmedAlarmStartsTheCompanionAndStopEndsIt()
    {
        var port = new MappedSirenPort();
        using var coordinator = new AlarmCoordinator(new ManualTimeProvider(Utc(0)), port, new RecordingAlarmStore(), []);

        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent(), ["sample-camera-04", "sample-camera-08"]));
        await coordinator.StopAsync();

        Assert.Equal([true, false], port.Companion);
    }

    [Fact]
    public async Task EveryStopRepeatsOffToEverySirenAtTwoAndFiveSeconds()
    {
        // An OFF that reaches the siren's cloud while its ON is still in flight can be lost; no state proves silence.
        var clock = new ManualTimeProvider(Utc(0));
        var port = new MappedSirenPort();
        using var coordinator = new AlarmCoordinator(clock, port, new RecordingAlarmStore(), []);
        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent(), ["sample-camera-04", "sample-camera-08"]));
        port.Commands.Clear();

        await coordinator.StopAsync();
        Assert.Equal(2, port.Commands.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        await coordinator.TickAsync();
        Assert.Equal(2, port.Commands.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        await coordinator.TickAsync();
        Assert.Equal(4, port.Commands.Count);
        clock.Advance(TimeSpan.FromSeconds(3));
        await coordinator.TickAsync();
        Assert.Equal(6, port.Commands.Count);
        clock.Advance(TimeSpan.FromMinutes(1));
        await coordinator.TickAsync();

        Assert.Equal(6, port.Commands.Count);
        Assert.All(port.Commands, command => Assert.False(command.Enabled));
        Assert.Equal(3, port.Commands.Count(command => command.SirenId == "sample-camera-04"));
        Assert.Equal(3, port.Commands.Count(command => command.SirenId == "sample-camera-08"));
    }

    [Fact]
    public async Task AnAcceptedActivateSendsNoOffUntilStop()
    {
        // a false ON failure triggered an automatic OFF that raced the ON.
        var clock = new ManualTimeProvider(Utc(0));
        var port = new MappedSirenPort();
        using var coordinator = new AlarmCoordinator(clock, port, new RecordingAlarmStore(), []);

        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent(), ["sample-camera-04", "sample-camera-08"]));
        clock.Advance(TimeSpan.FromSeconds(5));
        await coordinator.TickAsync();

        Assert.Equal(AlarmPhase.On, coordinator.Phase);
        Assert.DoesNotContain(port.Commands, command => !command.Enabled);
    }

    [Fact]
    public async Task ARepeatOffIsSkippedWhenANewAlarmIsAlreadyOn()
    {
        var clock = new ManualTimeProvider(Utc(0));
        var port = new MappedSirenPort();
        using var coordinator = new AlarmCoordinator(clock, port, new RecordingAlarmStore(), []);
        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent(), ["sample-camera-04", "sample-camera-08"]));
        await coordinator.StopAsync();
        Assert.True(await coordinator.ConfirmAsync(coordinator.CreateIntent(), ["sample-camera-04", "sample-camera-08"]));
        port.Commands.Clear();

        clock.Advance(TimeSpan.FromSeconds(6));
        await coordinator.TickAsync();

        Assert.DoesNotContain(port.Commands, command => !command.Enabled);
    }

    private sealed class MappedSirenPort : IAlarmCommandPort
    {
        public bool OnSucceeds { get; init; } = true;
        public List<(string SirenId, bool Enabled)> Commands { get; } = [];
        public List<bool> Companion { get; } = [];
        public IReadOnlyList<string> MappedSirens => ["sample-camera-04", "sample-camera-08"];

        public ValueTask<bool> SetAsync(string sirenId, bool enabled, TimeSpan? maximumOnDuration, CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled));
            return ValueTask.FromResult(!enabled || OnSucceeds);
        }

        public ValueTask CompanionAsync(bool alarmActive, CancellationToken cancellationToken)
        {
            Companion.Add(alarmActive);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingAlarmStore : IAlarmStateStore
    {
        public AlarmCoordinatorSnapshot? Snapshot { get; set; }

        public ValueTask<AlarmCoordinatorSnapshot?> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(Snapshot);

        public ValueTask SaveAsync(AlarmCoordinatorSnapshot snapshot, CancellationToken cancellationToken)
        {
            Snapshot = snapshot;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailOnStoppingAlarmStore : IAlarmStateStore
    {
        private AlarmCoordinatorSnapshot? _snapshot;

        public ValueTask<AlarmCoordinatorSnapshot?> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(_snapshot);

        public ValueTask SaveAsync(AlarmCoordinatorSnapshot snapshot, CancellationToken cancellationToken)
        {
            if (snapshot.Phase is AlarmPhase.Stopping)
            {
                return ValueTask.FromException(new IOException("state unavailable"));
            }

            _snapshot = snapshot;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingAlarmCommandJournal : IAlarmCommandJournal
    {
        public ValueTask AppendAsync(AlarmCommandResult result, CancellationToken cancellationToken) =>
            ValueTask.FromException(new InvalidOperationException("journal unavailable"));
    }

    private sealed class GenericFirstStopFailurePort : IAlarmCommandPort
    {
        public List<string> StopTargets { get; } = [];

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            if (enabled)
            {
                return ValueTask.FromResult(true);
            }

            StopTargets.Add(sirenId);
            return sirenId == "sample-camera-04"
                ? ValueTask.FromException<bool>(new HttpRequestException("transport unavailable"))
                : ValueTask.FromResult(true);
        }
    }

    private sealed class RecordingAlarmPort : IAlarmCommandPort
    {
        public List<(string SirenId, bool Enabled, TimeSpan? MaximumOnDuration)> Commands { get; } = [];

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled, maximumOnDuration));
            return ValueTask.FromResult(true);
        }
    }

    private sealed class FailingAlarmPort : IAlarmCommandPort
    {
        public List<(string SirenId, bool Enabled)> Commands { get; } = [];

        public Dictionary<string, int> StopAttemptsByDevice { get; } = new(StringComparer.Ordinal);

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled));
            if (enabled)
            {
                throw new AlarmControlPathException("simulated control loss");
            }

            StopAttemptsByDevice[sirenId] = StopAttemptsByDevice.GetValueOrDefault(sirenId) + 1;
            return ValueTask.FromResult(false);
        }
    }

    private sealed class FailedOnSuccessfulStopPort : IAlarmCommandPort
    {
        public List<(string SirenId, bool Enabled)> Commands { get; } = [];

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled));
            return ValueTask.FromResult(!enabled);
        }
    }

    private sealed class FailSecondSaveAlarmStore : IAlarmStateStore
    {
        public int SaveCount { get; private set; }

        public ValueTask<AlarmCoordinatorSnapshot?> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<AlarmCoordinatorSnapshot?>(null);

        public ValueTask SaveAsync(AlarmCoordinatorSnapshot snapshot, CancellationToken cancellationToken)
        {
            SaveCount++;
            return SaveCount == 2
                ? ValueTask.FromException(new IOException("unknown state unavailable"))
                : ValueTask.CompletedTask;
        }
    }

    private sealed class FailNthSaveAlarmStore(int failureNumber) : IAlarmStateStore
    {
        private int _saveCount;

        public ValueTask<AlarmCoordinatorSnapshot?> LoadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<AlarmCoordinatorSnapshot?>(null);

        public ValueTask SaveAsync(AlarmCoordinatorSnapshot snapshot, CancellationToken cancellationToken)
        {
            _saveCount++;
            return _saveCount == failureNumber
                ? ValueTask.FromException(new IOException("synthetic state failure"))
                : ValueTask.CompletedTask;
        }
    }

    private sealed class CancelingBreakThenSuccessfulStopPort(CancellationTokenSource cancellation) : IAlarmCommandPort
    {
        public List<(string SirenId, bool Enabled)> Commands { get; } = [];

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled));
            if (!enabled && cancellationToken.CanBeCanceled)
            {
                cancellation.Cancel();
                return ValueTask.FromResult(false);
            }

            return ValueTask.FromResult(true);
        }
    }

    private sealed class CancelAfterFirstOnPort(CancellationTokenSource cancellation) : IAlarmCommandPort
    {
        public List<(string SirenId, bool Enabled)> Commands { get; } = [];

        public IReadOnlyList<string> StopTargets => Commands
            .Where(command => !command.Enabled).Select(command => command.SirenId).ToArray();

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled));
            if (enabled)
            {
                cancellation.Cancel();
                return ValueTask.FromResult(false);
            }

            return ValueTask.FromResult(true);
        }
    }

    private sealed class FirstOnCommandFailsAlarmPort : IAlarmCommandPort
    {
        public List<(string SirenId, bool Enabled)> Commands { get; } = [];

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled));
            if (enabled && sirenId == "sample-camera-04")
            {
                throw new AlarmControlPathException("simulated per-device control loss");
            }

            return ValueTask.FromResult(!enabled);
        }
    }

    private sealed class FailedBreakAlarmPort : IAlarmCommandPort
    {
        public List<(string SirenId, bool Enabled)> Commands { get; } = [];

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled));
            return ValueTask.FromResult(enabled);
        }
    }

    private sealed class FirstStopThrowsAlarmPort : IAlarmCommandPort
    {
        public List<(string SirenId, bool Enabled)> Commands { get; } = [];

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled));
            if (!enabled && sirenId == "sample-camera-04")
            {
                throw new AlarmControlPathException("simulated first Stop path failure");
            }

            return ValueTask.FromResult(true);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset current) : TimeProvider
    {
        private DateTimeOffset _current = current;

        public override DateTimeOffset GetUtcNow() => _current;

        public void Advance(TimeSpan elapsed) => _current += elapsed;
    }
}
