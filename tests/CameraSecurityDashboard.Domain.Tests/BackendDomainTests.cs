using CameraSecurityDashboard.Domain.Alarms;
using CameraSecurityDashboard.Domain.Cameras;
using CameraSecurityDashboard.Domain.Focus;
using CameraSecurityDashboard.Domain.Incidents;
using CameraSecurityDashboard.Domain.Media;
using CameraSecurityDashboard.Domain.Notifications;

namespace CameraSecurityDashboard.Domain.Tests;

public sealed class BackendDomainTests
{
    [Fact]
    public void ContinuousIncidentHistoryIsBoundedWithoutLosingSummaryTruth()
    {
        var start = new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero);
        var incident = IncidentAggregate.Start(Guid.NewGuid(), "sample-camera-01", SecurityActivity.GenericMotion, start);
        for (var index = 1; index <= 1000; index++)
        {
            Assert.True(incident.TryAdd(
                index % 2 == 0 ? "sample-camera-01" : "sample-camera-05",
                index == 999 ? SecurityActivity.Doorbell : SecurityActivity.GenericMotion,
                start.AddSeconds(index)));
        }

        Assert.Equal(256, incident.Events.Count);
        Assert.Equal(745, incident.DroppedEventCount);
        Assert.Equal(start, incident.StartedAt);
        Assert.Equal(start.AddSeconds(1000), incident.LastEventAt);
        Assert.Equal(SecurityActivity.Doorbell, incident.HighestPriority);
        Assert.Equal(["sample-camera-01", "sample-camera-05"], incident.CameraIds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DefaultCameraRegistryIsExactAndRingIsNeverPrimaryEligible()
    {
        var cameras = CameraRegistry.CreateDefault();

        Assert.Equal(
            ["sample-camera-01", "sample-camera-02", "sample-camera-03", "sample-camera-04", "sample-camera-05", "sample-camera-06", "sample-camera-07", "sample-camera-08"],
            cameras.Select(camera => camera.Id));
        Assert.Equal("sample-camera-01", cameras.Single(camera => camera.IsDefaultPrimary).Id);
        Assert.All(cameras.Where(camera => camera.Provider is CameraProvider.Ring), camera => Assert.False(camera.PrimaryEligible));
    }

    [Fact]
    public void FocusPriorityHonorsPinAndDeterministicHoldBoundaries()
    {
        var clock = new ManualTimeProvider(new(2026, 8, 29, 12, 0, 0, TimeSpan.Zero));
        var arbiter = new FocusArbiter(clock);

        Assert.True(arbiter.TryFocus("sample-camera-05", FocusReason.Vehicle));
        Assert.False(arbiter.TryFocus("sample-camera-03", FocusReason.Vehicle));
        Assert.True(arbiter.TryFocus("sample-camera-01", FocusReason.Person));

        arbiter.Pin("sample-camera-07");
        Assert.False(arbiter.TryFocus("sample-camera-02", FocusReason.Doorbell));
        Assert.Equal("sample-camera-07", arbiter.Current.CameraId);

        arbiter.Unpin();
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(arbiter.TryFocus("sample-camera-02", FocusReason.Doorbell));
    }

    [Fact]
    public void LowerPriorityActivityNeverStealsFocusFromAStrongerActiveEvent()
    {
        var clock = new ManualTimeProvider(new(2026, 8, 29, 12, 0, 0, TimeSpan.Zero));
        var arbiter = new FocusArbiter(clock);

        Assert.True(arbiter.TryFocus("sample-camera-01", FocusReason.Person));
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.False(arbiter.TryFocus("sample-camera-05", FocusReason.Vehicle));
        Assert.Equal("sample-camera-01", arbiter.Current.CameraId);
    }

    [Theory]
    [InlineData(120, true)]
    [InlineData(121, false)]
    public void IncidentRelationUsesInclusiveTwoMinuteBoundary(int seconds, bool expected)
    {
        var previous = new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, IncidentRelationPolicy.IsRelated(previous, previous.AddSeconds(seconds)));
    }

    [Fact]
    public void IncidentLifecycleLeavesActiveAtSixtyAndClosesAfterTwoMinutes()
    {
        var started = new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero);
        var incident = IncidentAggregate.Start(Guid.NewGuid(), "sample-camera-01", SecurityActivity.Person, started);

        Assert.Equal(IncidentLifecycle.Active, incident.GetLifecycle(started.AddSeconds(59)));
        Assert.Equal(IncidentLifecycle.Continuation, incident.GetLifecycle(started.AddSeconds(60)));
        Assert.Equal(IncidentLifecycle.Closed, incident.GetLifecycle(started.AddSeconds(121)));
        Assert.False(NotificationPolicy.ShouldPush(SecurityActivity.GenericMotion));
    }

    [Fact]
    public void MediaTruthNeverLabelsStaleOrUnknownFramesLive()
    {
        var now = new DateTimeOffset(2026, 8, 29, 12, 0, 30, TimeSpan.Zero);

        Assert.Equal(MediaState.Live, MediaTruth.Evaluate(now, now.AddSeconds(-4), null, sourceKnown: true));
        Assert.Equal(MediaState.Reconnecting, MediaTruth.Evaluate(now, now.AddSeconds(-30), null, sourceKnown: true));
        Assert.Equal(MediaState.Snapshot, MediaTruth.Evaluate(now, null, now.AddMinutes(-3), sourceKnown: true));
        Assert.Equal(MediaState.Unknown, MediaTruth.Evaluate(now, null, now.AddMinutes(-3), sourceKnown: false));
        Assert.Equal(MediaState.Unknown, MediaTruth.Evaluate(now, now.AddSeconds(1), null, sourceKnown: true));
    }

    [Fact]
    public void MediaFallbackAndRingRestartAreBounded()
    {
        var clock = new ManualTimeProvider(new(2026, 8, 29, 12, 0, 0, TimeSpan.Zero));
        var ring = new RingSessionStateMachine(clock);
        ring.Start(TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(31));

        Assert.True(ring.ObserveActivity());
        Assert.Equal(RingSessionPhase.Reconnecting, ring.Phase);
        ring.Restarted(TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(ring.ObserveActivity());
        Assert.Equal(RingSessionPhase.Exhausted, ring.Phase);
        Assert.Equal(MediaDeliveryKind.LowLatency, MediaDeliveryPolicy.Select(true, true));
        Assert.Equal(MediaDeliveryKind.Hls, MediaDeliveryPolicy.Select(false, true));
        Assert.Equal(MediaDeliveryKind.Snapshot, MediaDeliveryPolicy.Select(false, false));
    }

    [Fact]
    public void FailureEpisodeThresholdReminderAndRecoveryAreBounded()
    {
        var started = new DateTimeOffset(2026, 8, 29, 12, 0, 0, TimeSpan.Zero);
        var episode = new FailureEpisode("storage", started, immediate: false);

        Assert.False(episode.ShouldNotify(started.AddSeconds(119)));
        Assert.True(episode.ShouldNotify(started.AddMinutes(2)));
        episode.MarkNotified(started.AddMinutes(2));
        Assert.False(episode.ShouldNotify(started.AddMinutes(31)));
        Assert.True(episode.ShouldNotify(started.AddMinutes(32)));
        Assert.True(episode.TryRecover());
        Assert.False(episode.TryRecover());
    }

    [Fact]
    public void IncidentNotificationsUseAStableTagAndOnlyEscalatePriority()
    {
        var incidentId = Guid.NewGuid();
        var episode = new IncidentNotificationEpisode(incidentId);

        Assert.Null(episode.Observe(SecurityActivity.GenericMotion));
        var vehicle = Assert.IsType<IncidentNotificationDecision>(episode.Observe(SecurityActivity.Vehicle));
        Assert.Equal($"incident:{incidentId:N}", vehicle.Tag);
        Assert.False(vehicle.ReplacesExisting);
        Assert.Null(episode.Observe(SecurityActivity.Vehicle));
        var person = Assert.IsType<IncidentNotificationDecision>(episode.Observe(SecurityActivity.Person));
        Assert.True(person.ReplacesExisting);
        Assert.Null(episode.Observe(SecurityActivity.Vehicle));
    }

    [Fact]
    public void AlarmCycleUnknownStopAndReconciliationAreFailSafe()
    {
        var clock = new ManualTimeProvider(new(2026, 8, 29, 12, 0, 0, TimeSpan.Zero));
        var machine = new AlarmStateMachine(clock);
        var intent = machine.CreateIntent();

        Assert.True(machine.Confirm(intent));
        Assert.False(machine.Confirm(intent));
        Assert.Equal(AlarmPhase.On, machine.Phase);
        clock.Advance(TimeSpan.FromSeconds(30));
        machine.Advance();
        Assert.Equal(AlarmPhase.Break, machine.Phase);
        clock.Advance(TimeSpan.FromSeconds(10));
        machine.Advance();
        Assert.Equal(AlarmPhase.On, machine.Phase);

        machine.CommandPathLost();
        Assert.Equal(AlarmPhase.Unknown, machine.Phase);
        Assert.False(machine.CanActivate);
        Assert.True(machine.StopRequested);
        clock.Advance(TimeSpan.FromMinutes(1));
        machine.Advance();
        Assert.Equal(AlarmPhase.Unknown, machine.Phase);

        machine.RequestStop();
        machine.RequestStop();
        Assert.Equal(1, machine.StopGeneration);
        machine.ReconcileStopped();
        Assert.Equal(AlarmPhase.Stopped, machine.Phase);
    }

    [Fact]
    public void RestartDuringAlarmNeverResumesAndRequiresStopReconciliation()
    {
        var machine = new AlarmStateMachine(new ManualTimeProvider(DateTimeOffset.UtcNow));
        Assert.True(machine.Confirm(machine.CreateIntent()));

        machine.Restarted();

        Assert.Equal(AlarmPhase.Unknown, machine.Phase);
        Assert.True(machine.StopRequested);
        Assert.False(machine.CanActivate);
    }

    [Fact]
    public void AlarmConfirmationExpiresAtTheExactDeadline()
    {
        var clock = new ManualTimeProvider(new(2026, 8, 29, 12, 0, 0, TimeSpan.Zero));
        var machine = new AlarmStateMachine(clock);
        var intent = machine.CreateIntent();

        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.False(machine.Confirm(intent));
        Assert.Equal(AlarmPhase.Stopped, machine.Phase);
    }

    [Fact]
    public void AlarmConfirmationCannotExtendTheServerIssuedExpiry()
    {
        var clock = new ManualTimeProvider(new(2026, 8, 29, 12, 0, 0, TimeSpan.Zero));
        var machine = new AlarmStateMachine(clock);
        var intent = machine.CreateIntent();
        clock.Advance(TimeSpan.FromSeconds(31));

        Assert.False(machine.Confirm(intent with { ExpiresAt = intent.ExpiresAt.AddHours(1) }));
        Assert.Equal(AlarmPhase.Stopped, machine.Phase);
    }

    private sealed class ManualTimeProvider(DateTimeOffset current) : TimeProvider
    {
        private DateTimeOffset _current = current;

        public override DateTimeOffset GetUtcNow() => _current;

        public void Advance(TimeSpan elapsed) => _current += elapsed;
    }
}
