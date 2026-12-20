using System.Net;
using CameraSecurityDashboard.Client.Services;
using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.State;

public sealed class DashboardClientState(
    IDashboardApi api,
    IInstallationPreferenceStore preferenceStore,
    TimeProvider? clock = null,
    IJSRuntime? js = null) : IAsyncDisposable
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private IAsyncDisposable? _liveConnection;
    private IDashboardMediaLease? _mediaLease;
    private CancellationTokenSource? _mediaExpiryCancellation;
    private CancellationTokenSource? _incidentFocusCancellation;
    private bool _disposed;
    private AlarmIntent? _pendingAlarmIntent;
    private DashboardLiveEvent? _focusedActivity;
    private DashboardLiveEvent? _pendingEqualActivity;
    private DateTimeOffset _focusHoldUntil;
    private string? _suspendedPinCameraId;
    private int _ringRestartAttempts;

    public event Action? Changed;

    public InstallationPreferences Preferences { get; private set; } =
        InstallationPreferences.CreateDefault("pending");

    public DashboardBootstrap? Bootstrap { get; private set; }

    /// <summary>The configured display name and icon; the default until a bootstrap has been received.</summary>
    public DashboardDisplay Display => Bootstrap?.Display ?? DashboardDisplay.Default;

    public ClientConnectionState ConnectionState { get; private set; } = ClientConnectionState.Loading;

    public long LastSequence { get; private set; }

    public string? FocusedCameraId { get; private set; }

    public string? MediaPath { get; private set; }

    public FocusReason FocusReason { get; private set; } = FocusReason.PreferredPrimary;

    public AlarmIntent? PendingAlarmIntent => _pendingAlarmIntent;

    public string? AlarmError { get; private set; }

    public bool AlarmRequestPending { get; private set; }

    public Guid? DeepLinkedIncidentId { get; private set; }

    public bool HasSuspendedPin => _suspendedPinCameraId is not null;

    public bool CanReturnToPinnedCamera => _suspendedPinCameraId is not null &&
        Preferences.Reconcile(Bootstrap?.Cameras ?? []).ActivePinCameraId == _suspendedPinCameraId;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        Preferences = await preferenceStore.LoadAsync(cancellationToken) ??
            InstallationPreferences.CreateDefault(Guid.NewGuid().ToString("N"));
        if (Preferences.Version != InstallationPreferences.CurrentVersion)
        {
            Preferences = InstallationPreferences.CreateDefault(Preferences.InstallationId);
        }

        if (!await RefreshBootstrapAsync(cancellationToken))
        {
            Changed?.Invoke();
            return;
        }
        // The bootstrap has been rendered (RefreshBootstrapAsync raised Changed); the live channel and the primary media
        // session are independent, so they start together instead of one after the other.
        await Task.WhenAll(ConnectLiveChannelAsync(cancellationToken), OpenPrimaryMediaAsync(cancellationToken));
        Changed?.Invoke();
    }

    private async Task ConnectLiveChannelAsync(CancellationToken cancellationToken)
    {
        if (_liveConnection is not null)
        {
            await _liveConnection.DisposeAsync();
            _liveConnection = null;
        }
        try
        {
            _liveConnection = await api.ConnectLiveAsync(ApplyLiveEventAsync, cancellationToken);
        }
        catch (HttpRequestException)
        {
            ConnectionState = ClientConnectionState.Resynchronizing;
        }
    }

    private async Task OpenPrimaryMediaAsync(CancellationToken cancellationToken)
    {
        if (FocusedCameraId is null) return;
        try
        {
            await ReplaceMediaLeaseAsync(FocusedCameraId, cancellationToken);
            Changed?.Invoke();
        }
        catch (HttpRequestException)
        {
            ConnectionState = ClientConnectionState.Resynchronizing;
        }
    }

    public async Task ApplyLiveSequenceAsync(long sequence)
    {
        ThrowIfDisposed();
        if (sequence <= LastSequence)
        {
            return;
        }

        if (LastSequence > 0 && sequence != LastSequence + 1)
        {
            ConnectionState = ClientConnectionState.Resynchronizing;
            Changed?.Invoke();
            _ = await RefreshBootstrapAsync(CancellationToken.None);
            return;
        }

        LastSequence = sequence;
        Changed?.Invoke();
    }

    public async Task ApplyLiveEventAsync(DashboardLiveEvent liveEvent)
    {
        ThrowIfDisposed();
        if (!await AcceptLiveSequenceAsync(liveEvent.Sequence))
        {
            return;
        }
        await ApplyActivityAsync(liveEvent.CameraId, liveEvent.Activity, liveEvent.OccurredAt);
    }

    public void SetBrowserOnline(bool online)
    {
        ThrowIfDisposed();
        if (!online)
        {
            ConnectionState = ClientConnectionState.Offline;
            if (Bootstrap is not null)
            {
                Bootstrap = Bootstrap with { Alarm = new(AlarmState.Unknown, Bootstrap.Alarm.FailedDevices) };
            }
            Changed?.Invoke();
        }
        else if (ConnectionState is ClientConnectionState.Offline)
        {
            ConnectionState = ClientConnectionState.Resynchronizing;
            Changed?.Invoke();
        }
    }

    public async Task SelectCameraAsync(string cameraId)
    {
        ThrowIfDisposed();
        if (Bootstrap?.Cameras.Any(camera => camera.Id == cameraId && camera.Enabled) is not true)
        {
            throw new ArgumentException("Camera is not available.", nameof(cameraId));
        }

        CancelIncidentFocus();
        await ReplaceMediaLeaseAsync(cameraId, CancellationToken.None);
        FocusedCameraId = cameraId;
        FocusReason = FocusReason.ManualSelection;
        Preferences = Preferences with { AudioEnabled = false };
        await preferenceStore.SaveAsync(Preferences);
        Changed?.Invoke();
    }

    public async Task SetAudioEnabledAsync(bool enabled)
    {
        ThrowIfDisposed();
        Preferences = Preferences with { AudioEnabled = enabled };
        await preferenceStore.SaveAsync(Preferences);
        Changed?.Invoke();
    }

    public async Task SavePreferencesAsync(InstallationPreferences preferences)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(preferences);
        if (preferences.Version != InstallationPreferences.CurrentVersion ||
            !preferences.InstallationId.Equals(Preferences.InstallationId, StringComparison.Ordinal))
        {
            throw new ArgumentException("This App preferences must retain their installation identity.", nameof(preferences));
        }

        Preferences = preferences;
        var reconciled = Preferences.Reconcile(Bootstrap?.Cameras ?? []);
        FocusedCameraId = reconciled.ActivePinCameraId ?? reconciled.ActivePrimaryCameraId;
        FocusReason = reconciled.ActivePinCameraId is null ? FocusReason.PreferredPrimary : FocusReason.ManualPin;
        await preferenceStore.SaveAsync(Preferences);
        Changed?.Invoke();
    }

    public async Task PinCameraAsync(string cameraId)
    {
        await SelectCameraAsync(cameraId);
        Preferences = Preferences with { PinnedCameraId = cameraId };
        FocusReason = FocusReason.ManualPin;
        await preferenceStore.SaveAsync(Preferences);
        Changed?.Invoke();
    }

    public async Task ClearPinAsync()
    {
        ThrowIfDisposed();
        Preferences = Preferences with { PinnedCameraId = null };
        _suspendedPinCameraId = null;
        DeepLinkedIncidentId = null;
        var reconciled = Preferences.Reconcile(Bootstrap?.Cameras ?? []);
        FocusedCameraId = reconciled.ActivePrimaryCameraId;
        FocusReason = FocusReason.PreferredPrimary;
        if (FocusedCameraId is not null)
        {
            await ReplaceMediaLeaseAsync(FocusedCameraId, CancellationToken.None);
        }
        await preferenceStore.SaveAsync(Preferences);
        Changed?.Invoke();
    }

    public async Task ApplyActivityAsync(string cameraId, SecurityActivityKind activity, DateTimeOffset occurredAt)
    {
        ThrowIfDisposed();
        var reconciled = Preferences.Reconcile(Bootstrap?.Cameras ?? []);
        if (reconciled.ActivePinCameraId is not null && DeepLinkedIncidentId is null)
        {
            return;
        }

        if (Bootstrap?.Cameras.Any(camera => camera.Id == cameraId && camera.Enabled) is not true)
        {
            return;
        }

        var candidate = new DashboardLiveEvent(LastSequence, cameraId, activity, occurredAt);
        if (_focusedActivity is not null)
        {
            if (occurredAt <= _focusedActivity.OccurredAt)
            {
                return;
            }
            if ((int)activity < (int)_focusedActivity.Activity)
            {
                return;
            }
            if ((int)activity == (int)_focusedActivity.Activity && _clock.GetUtcNow() < _focusHoldUntil)
            {
                _pendingEqualActivity = candidate;
                SchedulePendingEqualFocus();
                return;
            }
        }

        await PromoteActivityAsync(candidate);
    }

    public async Task<bool> FocusNotificationIncidentAsync(Guid incidentId)
    {
        ThrowIfDisposed();
        var incidents = Bootstrap?.RecentIncidents ?? [];
        var incident = incidents.FirstOrDefault(candidate => candidate.Id == incidentId);
        if (incident is null)
        {
            incident = (await api.GetIncidentsAsync(0, 100)).FirstOrDefault(candidate => candidate.Id == incidentId);
        }
        if (incident is null)
        {
            return false;
        }

        var cameras = Bootstrap?.Cameras ?? [];
        var best = (incident.Events ?? [])
            .Where(item => cameras.Any(camera => camera.Id == item.CameraId && camera.Enabled))
            .Select(item => new { Event = item, Activity = ParseActivity(item.Activity) })
            .OrderByDescending(item => (int)item.Activity)
            .ThenByDescending(item => item.Event.OccurredAt)
            .FirstOrDefault();
        var cameraId = best?.Event.CameraId ?? incident.CameraIds.FirstOrDefault(id =>
            cameras.Any(camera => camera.Id == id && camera.Enabled));
        if (cameraId is null)
        {
            return false;
        }

        _suspendedPinCameraId = Preferences.PinnedCameraId;
        CancelIncidentFocus();
        await ReplaceMediaLeaseAsync(cameraId, CancellationToken.None);
        FocusedCameraId = cameraId;
        FocusReason = FocusReason.NotificationDeepLink;
        DeepLinkedIncidentId = incidentId;
        Preferences = Preferences with { AudioEnabled = false };
        await preferenceStore.SaveAsync(Preferences);
        Changed?.Invoke();
        return true;
    }

    public async Task ReturnFromNotificationIncidentAsync()
    {
        ThrowIfDisposed();
        if (DeepLinkedIncidentId is null)
        {
            return;
        }
        var reconciled = Preferences.Reconcile(Bootstrap?.Cameras ?? []);
        var cameraId = reconciled.ActivePinCameraId ?? reconciled.ActivePrimaryCameraId;
        if (cameraId is not null)
        {
            await ReplaceMediaLeaseAsync(cameraId, CancellationToken.None);
        }
        FocusedCameraId = cameraId;
        FocusReason = reconciled.ActivePinCameraId is null ? FocusReason.PreferredPrimary : FocusReason.ManualPin;
        DeepLinkedIncidentId = null;
        _suspendedPinCameraId = null;
        Preferences = Preferences with { AudioEnabled = false };
        await preferenceStore.SaveAsync(Preferences);
        Changed?.Invoke();
    }

    public async Task HandleRingSessionExpiredAsync(string cameraId)
    {
        ThrowIfDisposed();
        var camera = Bootstrap?.Cameras.FirstOrDefault(candidate => candidate.Id == cameraId);
        if (camera?.Provider is not CameraProvider.Ring || FocusedCameraId != cameraId)
        {
            return;
        }

        var fallback = Preferences.Reconcile(Bootstrap!.Cameras).ActivePrimaryCameraId;
        if (fallback is not null)
        {
            await ReplaceMediaLeaseAsync(fallback, CancellationToken.None);
        }
        FocusedCameraId = fallback;
        FocusReason = FocusReason.AvailabilityFallback;
        Preferences = Preferences with { AudioEnabled = false };
        await preferenceStore.SaveAsync(Preferences);
        Changed?.Invoke();
    }

    public async Task RequestAlarmConfirmationAsync()
    {
        ThrowIfDisposed();
        if (AlarmRequestPending) return;
        if (Bootstrap?.Alarm.State is not AlarmState.Off || !Bootstrap.Capabilities.OperateAlarm ||
            !Bootstrap.HasEnabledSirens || ConnectionState is not ClientConnectionState.Online)
        {
            AlarmError = "Activation unavailable. Enable verified sirens in Global settings and refresh current server state.";
            Changed?.Invoke();
            return;
        }
        await RunAlarmRequestAsync(async () =>
        {
            _pendingAlarmIntent = await api.CreateAlarmIntentAsync();
            Bootstrap = Bootstrap with { Alarm = new(AlarmState.Confirming, []) };
        }, "Activation request", mayHaveCommanded: false);
    }

    public async Task ConfirmAlarmAsync()
    {
        ThrowIfDisposed();
        if (AlarmRequestPending) return;
        if (_pendingAlarmIntent is null || _pendingAlarmIntent.ExpiresAt <= _clock.GetUtcNow())
        {
            CancelAlarmConfirmation();
            AlarmError = "Confirmation expired. Request a new confirmation; no activation was sent.";
            Changed?.Invoke();
            return;
        }
        var intentId = _pendingAlarmIntent.Id;
        _pendingAlarmIntent = null; // Never retry an uncertain confirmation automatically.
        await RunAlarmRequestAsync(async () =>
        {
            var state = await api.ConfirmAlarmAsync(intentId);
            Bootstrap = Bootstrap! with { Alarm = new(state, []) };
        }, "Activation", mayHaveCommanded: true);
    }

    /// <summary>Leaves demo mode and refreshes the bootstrap so the setup state renders; false when the server refused.</summary>
    public async Task<bool> ExitDemoAsync()
    {
        ThrowIfDisposed();
        if (!await api.ExitDemoAsync())
        {
            return false;
        }

        // RefreshBootstrapAsync raises Changed, so the banner and setup state re-render from the new mode.
        _ = await RefreshBootstrapAsync(CancellationToken.None);
        return true;
    }

    public async Task StopAlarmAsync()
    {
        ThrowIfDisposed();
        // Stop must not wait behind an in-flight activation request.
        _pendingAlarmIntent = null;
        await RunAlarmRequestAsync(async () =>
        {
            var state = await api.StopAlarmAsync();
            Bootstrap = Bootstrap! with { Alarm = new(state, []) };
        }, "Stop", mayHaveCommanded: true);
    }

    private async Task RunAlarmRequestAsync(Func<Task> request, string operation, bool mayHaveCommanded)
    {
        AlarmError = null;
        AlarmRequestPending = true;
        Changed?.Invoke();
        try
        {
            await request();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or
            System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            _pendingAlarmIntent = null;
            if (Bootstrap is not null)
            {
                Bootstrap = Bootstrap with { Alarm = new(AlarmState.Unknown, Bootstrap.Alarm.FailedDevices) };
            }
            var reason = exception is HttpRequestException http ? http.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Session unavailable. Reopen Overwatch from Home Assistant.",
                HttpStatusCode.Forbidden => "Permission denied. An administrator must operate the alarm.",
                HttpStatusCode.Conflict => "Server state changed or no verified sirens are enabled. Refresh before trying again.",
                HttpStatusCode.TooManyRequests => "Too many requests. Wait before trying again.",
                _ => "Server unavailable. Check the connection.",
            } : "No valid server response. Check the connection.";
            AlarmError = $"{operation} failed. {reason} " + (mayHaveCommanded
                ? "Siren state is unknown; use Stop all sirens to reconcile."
                : "No activation confirmation was sent. Refresh to reconcile alarm state.");
        }
        finally
        {
            AlarmRequestPending = false;
            Changed?.Invoke();
        }
    }

    public void CancelAlarmConfirmation()
    {
        _pendingAlarmIntent = null;
        if (Bootstrap?.Alarm.State is AlarmState.Confirming)
        {
            Bootstrap = Bootstrap with { Alarm = new(AlarmState.Off, []) };
        }
        Changed?.Invoke();
    }

    private async Task<bool> RefreshBootstrapAsync(CancellationToken cancellationToken)
    {
        try
        {
            Bootstrap = await api.GetBootstrapAsync(cancellationToken);
            if (Bootstrap.IsDemo && Bootstrap.RecentIncidents.Count == 0)
            {
                // The demo shows how recent activity will look: invented incidents for the sample cameras, built here.
                Bootstrap = Bootstrap with
                {
                    RecentIncidents = [.. DemoIncidents.Build(DateTimeOffset.UtcNow, Bootstrap.Cameras).Take(5)],
                };
            }
            LastSequence = Bootstrap.StateSequence;
            if (js is not null && Bootstrap.Cameras.Count > 0)
            {
                await js.InvokeVoidAsync("watchfloorLive.configure", new { maxPlayers = Bootstrap.Cameras.Count });
            }
            var reconciled = Preferences.Reconcile(Bootstrap.Cameras);
            FocusedCameraId = reconciled.ActivePinCameraId ?? reconciled.ActivePrimaryCameraId;
            FocusReason = reconciled.ActivePinCameraId is null ? FocusReason.PreferredPrimary : FocusReason.ManualPin;
            ConnectionState = ClientConnectionState.Online;
            CancelIncidentFocus();
            Changed?.Invoke();
            return true;
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.Unauthorized)
        {
            // The Supervisor header chain was missing: the page was not opened from the Home Assistant sidebar.
            // This is not an outage, so it is not "offline", and there is nowhere to redirect to.
            ConnectionState = ClientConnectionState.NotSignedIn;
            Changed?.Invoke();
            return false;
        }
        catch (HttpRequestException)
        {
            ConnectionState = ClientConnectionState.Offline;
            Changed?.Invoke();
            return false;
        }
    }

    private async Task<bool> AcceptLiveSequenceAsync(long sequence)
    {
        if (sequence <= LastSequence)
        {
            return false;
        }
        if (LastSequence > 0 && sequence != LastSequence + 1)
        {
            ConnectionState = ClientConnectionState.Resynchronizing;
            Changed?.Invoke();
            _ = await RefreshBootstrapAsync(CancellationToken.None);
            return false;
        }
        LastSequence = sequence;
        return true;
    }

    private async Task PromoteActivityAsync(DashboardLiveEvent candidate)
    {
        _pendingEqualActivity = null;
        _incidentFocusCancellation?.Cancel();
        await ReplaceMediaLeaseAsync(candidate.CameraId, CancellationToken.None);
        FocusedCameraId = candidate.CameraId;
        FocusReason = candidate.Activity switch
        {
            SecurityActivityKind.Doorbell => FocusReason.Doorbell,
            SecurityActivityKind.Person => FocusReason.Person,
            SecurityActivityKind.Vehicle => FocusReason.Vehicle,
            _ => FocusReason.Motion,
        };
        _focusedActivity = candidate;
        _focusHoldUntil = _clock.GetUtcNow().AddSeconds(10);
        Preferences = Preferences with { AudioEnabled = false };
        await preferenceStore.SaveAsync(Preferences);
        Changed?.Invoke();
    }

    private void SchedulePendingEqualFocus()
    {
        _incidentFocusCancellation?.Cancel();
        _incidentFocusCancellation?.Dispose();
        _incidentFocusCancellation = new();
        _ = PromotePendingEqualAfterHoldAsync(_incidentFocusCancellation.Token);
    }

    private async Task PromotePendingEqualAfterHoldAsync(CancellationToken cancellationToken)
    {
        try
        {
            var delay = _focusHoldUntil - _clock.GetUtcNow();
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _clock, cancellationToken);
            }
            if (_pendingEqualActivity is { } pending && !cancellationToken.IsCancellationRequested)
            {
                await PromoteActivityAsync(pending);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void CancelIncidentFocus()
    {
        _incidentFocusCancellation?.Cancel();
        _incidentFocusCancellation?.Dispose();
        _incidentFocusCancellation = null;
        _focusedActivity = null;
        _pendingEqualActivity = null;
        _focusHoldUntil = default;
    }

    private static SecurityActivityKind ParseActivity(string activity) =>
        Enum.TryParse<SecurityActivityKind>(activity, true, out var parsed) ? parsed : SecurityActivityKind.Motion;

    private async Task ReplaceMediaLeaseAsync(string cameraId, CancellationToken cancellationToken)
    {
        _mediaExpiryCancellation?.Cancel();
        _mediaExpiryCancellation?.Dispose();
        _mediaExpiryCancellation = null;
        var replacement = await api.OpenMediaAsync(cameraId, cancellationToken);
        if (_mediaLease is not null) await _mediaLease.DisposeAsync();
        _mediaLease = replacement;
        MediaPath = _mediaLease.Path;
        _ringRestartAttempts = 0;
        var camera = Bootstrap?.Cameras.FirstOrDefault(candidate => candidate.Id == cameraId);
        if (camera?.Provider is CameraProvider.Ring)
        {
            _ = await api.ActivateMediaAsync(_mediaLease.Path, cancellationToken);
            _mediaExpiryCancellation = new CancellationTokenSource();
            _ = ExpireRingSessionAsync(cameraId, _mediaLease.ExpiresAt, _mediaExpiryCancellation.Token);
        }
        else
        {
            _mediaExpiryCancellation = new CancellationTokenSource();
            _ = RenewPersistentSessionAsync(cameraId, _mediaLease.ExpiresAt, _mediaExpiryCancellation.Token);
        }
    }

    private async Task RenewPersistentSessionAsync(string cameraId, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        try
        {
            var delay = expiresAt - _clock.GetUtcNow() - TimeSpan.FromSeconds(5);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, _clock, cancellationToken);
            for (var attempt = 0; attempt < 3 && !cancellationToken.IsCancellationRequested; attempt++)
            {
                try
                {
                    var expiry = MediaPath is null ? null : await api.RenewMediaAsync(MediaPath, cancellationToken);
                    if (expiry is null) throw new HttpRequestException("Media lease renewal could not be proven.");
                    if (_disposed || cancellationToken.IsCancellationRequested) return;
                    _ = RenewPersistentSessionAsync(cameraId, expiry.Value, cancellationToken);
                    Changed?.Invoke();
                    return;
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1 << attempt), _clock, cancellationToken);
                }
            }
            if (!cancellationToken.IsCancellationRequested) { ConnectionState = ClientConnectionState.Resynchronizing; Changed?.Invoke(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task ExpireRingSessionAsync(
        string cameraId,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        try
        {
            var delay = expiresAt - _clock.GetUtcNow();
            if (_focusedActivity?.CameraId == cameraId && delay > TimeSpan.FromSeconds(5)) delay -= TimeSpan.FromSeconds(5);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _clock, cancellationToken);
            }
            if (!cancellationToken.IsCancellationRequested)
            {
                if (_ringRestartAttempts == 0 && _focusedActivity?.CameraId == cameraId &&
                    _focusedActivity.OccurredAt >= _clock.GetUtcNow().AddSeconds(-60) && MediaPath is not null)
                {
                    _ringRestartAttempts++;
                    var expiry = await api.RestartMediaAsync(MediaPath, cancellationToken);
                    if (expiry is not null)
                    {
                        _ = ExpireRingSessionAsync(cameraId, expiry.Value, cancellationToken);
                        return;
                    }
                }
                await HandleRingSessionExpiredAsync(cameraId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _mediaExpiryCancellation?.Cancel();
        _mediaExpiryCancellation?.Dispose();
        _incidentFocusCancellation?.Cancel();
        _incidentFocusCancellation?.Dispose();
        if (_mediaLease is not null)
        {
            await _mediaLease.DisposeAsync();
        }

        if (_liveConnection is not null)
        {
            await _liveConnection.DisposeAsync();
        }

        Changed = null;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}

public enum ClientConnectionState
{
    Loading,
    Online,
    Resynchronizing,
    Offline,
    Error,
    NotSignedIn,
}

public enum FocusReason
{
    PreferredPrimary,
    ManualSelection,
    ManualPin,
    Doorbell,
    Person,
    Vehicle,
    Motion,
    AvailabilityFallback,
    NotificationDeepLink,
}
