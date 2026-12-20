using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;

namespace CameraSecurityDashboard.Client.Tests;

public sealed class DashboardClientStateTests
{
    [Fact]
    public async Task SequenceGapForcesFreshBootstrapInsteadOfGuessing()
    {
        var api = new FakeDashboardApi();
        await using var state = new DashboardClientState(api, new MemoryPreferenceStore());
        await state.InitializeAsync();

        await state.ApplyLiveSequenceAsync(12);

        Assert.Equal(2, api.BootstrapCalls);
        Assert.Equal(20, state.LastSequence);
        Assert.Equal(ClientConnectionState.Online, state.ConnectionState);
    }

    [Fact]
    public async Task ChangingMainCameraAutomaticallyRemutesAudio()
    {
        await using var state = new DashboardClientState(new FakeDashboardApi(), new MemoryPreferenceStore());
        await state.InitializeAsync();
        await state.SetAudioEnabledAsync(true);

        await state.SelectCameraAsync("sample-camera-05");

        Assert.False(state.Preferences.AudioEnabled);
        Assert.Equal("sample-camera-05", state.FocusedCameraId);
        Assert.Equal(FocusReason.ManualSelection, state.FocusReason);
    }

    [Fact]
    public async Task BrowserOfflineImmediatelyDisablesActivationTruthWithoutDiscardingShellState()
    {
        await using var state = new DashboardClientState(new FakeDashboardApi(), new MemoryPreferenceStore());
        await state.InitializeAsync();

        state.SetBrowserOnline(false);

        Assert.Equal(ClientConnectionState.Offline, state.ConnectionState);
        Assert.NotNull(state.Bootstrap);
        Assert.Equal(AlarmState.Unknown, state.Bootstrap.Alarm.State);
        await state.RequestAlarmConfirmationAsync();
        Assert.NotNull(state.AlarmError);
    }

    [Fact]
    public async Task DisposeReleasesLiveConnectionAndMediaLeaseExactlyOnce()
    {
        var api = new FakeDashboardApi();
        var state = new DashboardClientState(api, new MemoryPreferenceStore());
        await state.InitializeAsync();

        await state.DisposeAsync();
        await state.DisposeAsync();

        Assert.Equal(1, api.Connection.DisposeCalls);
        Assert.Equal(1, api.Lease.DisposeCalls);
    }

    [Fact]
    public async Task AlarmRequiresIntentThenConfirmationAndStopIsImmediate()
    {
        var api = new FakeDashboardApi();
        await using var state = new DashboardClientState(api, new MemoryPreferenceStore());
        await state.InitializeAsync();

        await state.RequestAlarmConfirmationAsync();
        Assert.Equal(1, api.IntentCalls);
        Assert.Equal(0, api.ConfirmCalls);
        Assert.Equal(AlarmState.Confirming, state.Bootstrap!.Alarm.State);
        Assert.Equal(["Sample Camera 04 Siren", "Sample Camera 08 Siren"],
            state.PendingAlarmIntent!.EnabledSirens);

        await state.ConfirmAlarmAsync();
        Assert.Equal(1, api.ConfirmCalls);
        Assert.Equal(AlarmState.Active, state.Bootstrap.Alarm.State);

        await state.StopAlarmAsync();
        Assert.Equal(1, api.StopCalls);
        Assert.Equal(AlarmState.Off, state.Bootstrap.Alarm.State);
    }

    [Fact]
    public async Task EffectiveCameraDisableSuspendsAndRestoreReactivatesLocalIntent()
    {
        var disabled = DashboardBootstrap.CreateFixture() with
        {
            Cameras = CameraCatalog.Default.Select(camera => camera.Id == "sample-camera-01"
                ? camera with { Enabled = false }
                : camera).ToArray(),
        };
        var api = new FakeDashboardApi(disabled, DashboardBootstrap.CreateFixture(sequence: 20));
        await using var state = new DashboardClientState(api, new MemoryPreferenceStore());

        await state.InitializeAsync();
        Assert.Equal("sample-camera-01", state.Preferences.PreferredPrimaryCameraId);
        Assert.Equal("sample-camera-03", state.FocusedCameraId);

        await state.ApplyLiveSequenceAsync(12);
        Assert.Equal("sample-camera-01", state.FocusedCameraId);
        Assert.Equal("sample-camera-01", state.Preferences.PreferredPrimaryCameraId);
    }

    [Fact]
    public async Task ManualPinBlocksUnsolicitedIncidentFocus()
    {
        var api = new FakeDashboardApi();
        await using var state = new DashboardClientState(api, new MemoryPreferenceStore());
        await state.InitializeAsync();
        await state.PinCameraAsync("sample-camera-05");

        await api.PushAsync(new(11, "sample-camera-02", SecurityActivityKind.Doorbell, DateTimeOffset.UtcNow));

        Assert.Equal("sample-camera-05", state.FocusedCameraId);
        Assert.Equal(FocusReason.ManualPin, state.FocusReason);
    }

    [Fact]
    public async Task RingExpiryFallsBackToPersistentPrimaryAndRemutes()
    {
        await using var state = new DashboardClientState(new FakeDashboardApi(), new MemoryPreferenceStore());
        await state.InitializeAsync();
        await state.SelectCameraAsync("sample-camera-02");
        await state.SetAudioEnabledAsync(true);

        await state.HandleRingSessionExpiredAsync("sample-camera-02");

        Assert.Equal("sample-camera-01", state.FocusedCameraId);
        Assert.Equal(FocusReason.AvailabilityFallback, state.FocusReason);
        Assert.False(state.Preferences.AudioEnabled);
    }

    [Fact]
    public async Task ProductionLiveCallbackCarriesTypedEventsThroughPriorityHoldGapAndRemute()
    {
        var now = new DateTimeOffset(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        var api = new FakeDashboardApi();
        await using var state = new DashboardClientState(api, new MemoryPreferenceStore(), clock);
        await state.InitializeAsync();

        await api.PushAsync(new(11, "sample-camera-03", SecurityActivityKind.Person, now));
        await state.SetAudioEnabledAsync(true);
        await api.PushAsync(new(12, "sample-camera-05", SecurityActivityKind.Vehicle, now.AddSeconds(1)));
        Assert.Equal("sample-camera-03", state.FocusedCameraId);

        await api.PushAsync(new(13, "sample-camera-05", SecurityActivityKind.Person, now.AddSeconds(2)));
        Assert.Equal("sample-camera-03", state.FocusedCameraId);
        clock.Advance(TimeSpan.FromSeconds(10));
        await WaitForAsync(() => state.FocusedCameraId == "sample-camera-05");
        Assert.False(state.Preferences.AudioEnabled);

        await state.SetAudioEnabledAsync(true);
        await api.PushAsync(new(14, "sample-camera-02", SecurityActivityKind.Doorbell, now.AddSeconds(11)));
        Assert.Equal("sample-camera-02", state.FocusedCameraId);
        Assert.Equal(FocusReason.Doorbell, state.FocusReason);
        Assert.False(state.Preferences.AudioEnabled);

        await api.PushAsync(new(16, "sample-camera-07", SecurityActivityKind.Doorbell, now.AddSeconds(12)));
        Assert.Equal(2, api.BootstrapCalls);
        Assert.Equal(20, state.LastSequence);
        Assert.NotEqual("sample-camera-07", state.FocusedCameraId);
    }

    [Fact]
    public async Task NotificationDeepLinkSuspendsAndRestoresEligiblePinWithoutAutoplayingAudio()
    {
        var incidentId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var bootstrap = DashboardBootstrap.CreateFixture(sequence: 10) with
        {
            RecentIncidents =
            [
                new IncidentSummary(incidentId, DateTimeOffset.UnixEpoch, null, "Doorbell",
                    ["sample-camera-02", "sample-camera-01"], 2, Events:
                    [
                        new("sample-camera-01", "Person", DateTimeOffset.UnixEpoch),
                        new("sample-camera-02", "Doorbell", DateTimeOffset.UnixEpoch.AddSeconds(1)),
                    ]),
            ],
        };
        var store = new MemoryPreferenceStore();
        var api = new FakeDashboardApi(bootstrap);
        await using var state = new DashboardClientState(api, store);
        await state.InitializeAsync();
        await state.PinCameraAsync("sample-camera-05");
        await state.SetAudioEnabledAsync(true);

        Assert.True(await state.FocusNotificationIncidentAsync(incidentId));
        Assert.Equal("sample-camera-02", state.FocusedCameraId);
        Assert.Equal("sample-camera-05", state.Preferences.PinnedCameraId);
        Assert.True(state.CanReturnToPinnedCamera);
        Assert.False(state.Preferences.AudioEnabled);

        await state.ReturnFromNotificationIncidentAsync();
        Assert.Equal("sample-camera-05", state.FocusedCameraId);
        Assert.Equal(FocusReason.ManualPin, state.FocusReason);
        Assert.Null(state.DeepLinkedIncidentId);
        Assert.False(state.Preferences.AudioEnabled);
    }

    private sealed class FakeDashboardApi(params DashboardBootstrap[] bootstraps) : IDashboardApi
    {
        public int BootstrapCalls { get; private set; }
        public FakeAsyncResource Connection { get; } = new();
        public FakeAsyncResource Lease { get; } = new();
        public int IntentCalls { get; private set; }
        public int ConfirmCalls { get; private set; }
        public int StopCalls { get; private set; }

        public Task<DashboardBootstrap> GetBootstrapAsync(CancellationToken cancellationToken = default)
        {
            BootstrapCalls++;
            if (bootstraps.Length > 0)
            {
                return Task.FromResult(bootstraps[Math.Min(BootstrapCalls - 1, bootstraps.Length - 1)]);
            }
            var sequence = BootstrapCalls == 1 ? 10 : 20;
            return Task.FromResult(DashboardBootstrap.CreateFixture(sequence));
        }

        private Func<DashboardLiveEvent, Task>? _onEvent;

        public Task<IAsyncDisposable> ConnectLiveAsync(Func<DashboardLiveEvent, Task> onEvent, CancellationToken cancellationToken = default)
        {
            _onEvent = onEvent;
            return Task.FromResult<IAsyncDisposable>(Connection);
        }

        public Task PushAsync(DashboardLiveEvent liveEvent) =>
            (_onEvent ?? throw new InvalidOperationException("Live callback was not connected."))(liveEvent);

        public Task<IDashboardMediaLease> OpenMediaAsync(string cameraId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IDashboardMediaLease>(Lease);

        public Task<AlarmIntent> CreateAlarmIntentAsync(CancellationToken cancellationToken = default)
        {
            IntentCalls++;
            return Task.FromResult(new AlarmIntent(
                Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddSeconds(30),
                ["Sample Camera 04 Siren", "Sample Camera 08 Siren"]));
        }

        public Task<AlarmState> ConfirmAlarmAsync(Guid intentId, CancellationToken cancellationToken = default)
        {
            ConfirmCalls++;
            return Task.FromResult(AlarmState.Active);
        }

        public Task<AlarmState> StopAlarmAsync(CancellationToken cancellationToken = default)
        {
            StopCalls++;
            return Task.FromResult(AlarmState.Off);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        private readonly List<ManualTimer> _timers = [];
        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan duration)
        {
            _now += duration;
            foreach (var timer in _timers.ToArray())
            {
                timer.FireIfDue(_now);
            }
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private TimeSpan _period;
            private DateTimeOffset? _dueAt;
            private bool _disposed;

            public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Change(dueTime, period);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed) return false;
                _period = period;
                _dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : _owner.GetUtcNow() + dueTime;
                return true;
            }

            public void FireIfDue(DateTimeOffset now)
            {
                if (_disposed || _dueAt is null || now < _dueAt) return;
                _dueAt = _period == Timeout.InfiniteTimeSpan ? null : now + _period;
                _callback(_state);
            }

            public void Dispose()
            {
                _disposed = true;
                _owner._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        for (var attempt = 0; attempt < 100 && !predicate(); attempt++)
        {
            await Task.Delay(10);
        }
        Assert.True(predicate());
    }

    private sealed class FakeAsyncResource : IDashboardMediaLease
    {
        public int DisposeCalls { get; private set; }

        public string Path => "/api/v1/media/sessions/fake";

        public DateTimeOffset ExpiresAt => DateTimeOffset.UtcNow.AddMinutes(5);

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MemoryPreferenceStore : IInstallationPreferenceStore
    {
        private InstallationPreferences? _preferences;

        public ValueTask<InstallationPreferences?> LoadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_preferences);

        public ValueTask SaveAsync(InstallationPreferences preferences, CancellationToken cancellationToken = default)
        {
            _preferences = preferences;
            return ValueTask.CompletedTask;
        }
    }
}
