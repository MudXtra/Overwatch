using Bunit;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using CameraSecurityDashboard.Client.Features.History;
using CameraSecurityDashboard.Client.Features.Monitor;
using CameraSecurityDashboard.Client.Features.Settings;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;

namespace CameraSecurityDashboard.Client.Tests;

public sealed class DashboardViewTests
{
    [Fact]
    public void MonitorRendersDominantTruthfulSurfaceOrderedRailAndFiveIncidents()
    {
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("watchfloorLive.start", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.stop", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.audio", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.configure", _ => true);
        var bootstrap = DashboardBootstrap.CreateFixture() with
        {
            RecentIncidents = Enumerable.Range(1, 7)
                .Select(index => new IncidentSummary(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-index), null,
                    "person", ["sample-camera-01"], index))
                .ToArray(),
        };

        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, bootstrap)
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a"))
            .Add(component => component.FocusedCameraId, "sample-camera-01")
            .Add(component => component.MediaPath, "/api/v1/media/sessions/session")
            .Add(component => component.FocusReason, FocusReason.PreferredPrimary));

        Assert.Equal("Sample Camera 01", cut.Find("[data-main-camera]").TextContent.Trim());
        Assert.Equal("RECONNECTING", cut.Find("[data-media-state]").TextContent.Trim());
        Assert.Equal(CameraCatalog.Default.Select(camera => camera.Name),
            cut.FindAll("[data-camera-tile]").Select(element => element.GetAttribute("aria-label")));
        Assert.Equal(5, cut.FindAll("[data-recent-incident]").Count);
    }

    [Fact]
    public void SecondaryRailRendersIndependentLiveAndSnapshotSurfaces()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, DashboardBootstrap.CreateFixture())
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a"))
            .Add(component => component.FocusedCameraId, "sample-camera-05"));
        Assert.Equal(7, cut.FindAll("[data-secondary-media]").Count);
        Assert.Single(cut.FindAll("[data-secondary-mode='Live']"));
        Assert.Equal(6, cut.FindAll("[data-secondary-mode='Snapshot']").Count);
        Assert.Empty(cut.FindAll("[data-secondary-media][data-camera-id='sample-camera-05']"));
    }

    [Fact]
    public async Task SecondarySurfaceRejectsStaleLiveTruthAndDisposesOnOffline()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = context.Render<SecondaryMediaSurface>(parameters => parameters
            .Add(component => component.Camera, CameraCatalog.Default.Single(camera => camera.Id == "sample-camera-01"))
            .Add(component => component.Mode, CameraDisplayMode.Live)
            .Add(component => component.ConnectionState, ClientConnectionState.Online));
        await cut.Instance.ObserveMedia("live", 11, "hls");
        Assert.Contains("RECONNECTING", cut.Find("[data-secondary-state]").TextContent, StringComparison.Ordinal);
        await cut.Instance.ObserveMedia("snapshot", 120, "snapshot");
        Assert.Contains("SNAPSHOT", cut.Find("[data-secondary-state]").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("LIVE", cut.Find("[data-secondary-state]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecondaryOfflineTransitionRendersAndRejectsQueuedPlayerTruth()
    {
        using var handler = new HeldMediaCleanupHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test/") };
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<IDashboardApi>(services => new HttpDashboardApi(http, services.GetRequiredService<IJSRuntime>()));
        var cut = context.Render<SecondaryMediaSurface>(parameters => parameters
            .Add(component => component.Camera, CameraCatalog.Default.Single(camera => camera.Id == "sample-camera-01"))
            .Add(component => component.Mode, CameraDisplayMode.Live)
            .Add(component => component.ConnectionState, ClientConnectionState.Online));
        await cut.Instance.ObserveMedia("snapshot", 2, "snapshot");
        cut.Render(parameters => parameters.Add(component => component.ConnectionState, ClientConnectionState.Offline));
        await handler.CleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            cut.WaitForAssertion(() => Assert.Contains("OFFLINE", cut.Find("[data-secondary-state]").TextContent, StringComparison.Ordinal));
            await cut.Instance.ObserveMedia("live", 0, "hls");
            Assert.Contains("OFFLINE", cut.Find("[data-secondary-state]").TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("LIVE", cut.Find("[data-secondary-state]").TextContent, StringComparison.Ordinal);
        }
        finally { handler.Release.TrySetResult(); }
    }

    [Fact]
    public async Task SecondaryOfflineCleanupFailureRetainsOwnershipWithoutRendererFailure()
    {
        using var handler = new HeldMediaCleanupHandler { FailCleanup = true };
        handler.Release.TrySetResult();
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test/") };
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<IDashboardApi>(services => new HttpDashboardApi(http, services.GetRequiredService<IJSRuntime>()));
        var cut = context.Render<SecondaryMediaSurface>(parameters => parameters
            .Add(component => component.Camera, CameraCatalog.Default.Single(camera => camera.Id == "sample-camera-01"))
            .Add(component => component.Mode, CameraDisplayMode.Live)
            .Add(component => component.ConnectionState, ClientConnectionState.Online));
        await cut.Instance.ObserveMedia("snapshot", 2, "snapshot");
        cut.Render(parameters => parameters.Add(component => component.ConnectionState, ClientConnectionState.Offline));
        await handler.CleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cut.WaitForAssertion(() => Assert.Contains("OFFLINE", cut.Find("[data-secondary-state]").TextContent, StringComparison.Ordinal));
        Assert.False(context.Renderer.UnhandledException.IsCompleted);
        Assert.DoesNotContain(context.JSInterop.Invocations, invocation => invocation.Identifier == "watchfloorMedia.untrack");
    }

    private sealed class HeldMediaCleanupHandler : HttpMessageHandler
    {
        public bool FailCleanup { get; init; }
        public TaskCompletionSource CleanupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        path = "/api/v1/media/sessions/fixture",
                        expiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                    })
                };
            Assert.Equal(HttpMethod.Delete, request.Method);
            CleanupStarted.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (FailCleanup) throw new HttpRequestException("Synthetic offline DELETE failure.");
            return new(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task MonitorRendersProductionSnapshotAndFailsTruthfully()
    {
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("watchfloorLive.start", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.stop", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.audio", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.configure", _ => true);
        var bootstrap = DashboardBootstrap.CreateFixture() with
        {
            Health = new("healthy", "unknown", "unknown", "unknown", "unknown"),
        };
        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, bootstrap)
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a"))
            .Add(component => component.FocusedCameraId, "sample-camera-01")
            .Add(component => component.MediaPath, "/api/v1/media/sessions/session/content"));

        Assert.Equal("RECONNECTING", cut.Find("[data-media-state]").TextContent.Trim());
        Assert.Null(cut.Find("[data-snapshot-media]").GetAttribute("src"));
        await cut.Instance.ObserveMedia("snapshot", 3, "snapshot");
        Assert.Equal("SNAPSHOT", cut.Find("[data-media-state]").TextContent.Trim());
        await cut.Instance.ObserveMedia("live", 11, "hls");
        Assert.Equal("RECONNECTING", cut.Find("[data-media-state]").TextContent.Trim());
        Assert.True(cut.Find("video").HasAttribute("hidden"));

        await cut.Find("[data-snapshot-media]").TriggerEventAsync("onerror", EventArgs.Empty);
        Assert.Equal("OFFLINE", cut.Find("[data-media-state]").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-snapshot-media]"));
    }

    [Fact]
    public void UnknownAlarmDisablesActivationButKeepsImmediateStopAvailable()
    {
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("watchfloorLive.start", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.stop", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.audio", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.configure", _ => true);
        var bootstrap = DashboardBootstrap.CreateFixture() with
        {
            Alarm = new(AlarmState.Unknown, ["Sample Camera 08 Siren"]),
        };

        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, bootstrap)
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a"))
            .Add(component => component.FocusedCameraId, "sample-camera-01"));

        Assert.True(cut.Find("[data-alarm-activate]").HasAttribute("disabled"));
        Assert.False(cut.Find("[data-alarm-stop]").HasAttribute("disabled"));
        Assert.Contains("Unknown", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HistoryExposesSevenDayFiltersPagingAndSafeSnapshotDetails()
    {
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("watchfloorLive.start", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.stop", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.audio", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.configure", _ => true);
        var incidents = new[]
        {
            new IncidentSummary(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow,
                "doorbell", ["sample-camera-02", "sample-camera-01"], 3, "opaque-snapshot-id"),
        };

        var cut = context.Render<HistoryView>(parameters => parameters
            .Add(component => component.Incidents, incidents)
            .Add(component => component.Page, 0)
            .Add(component => component.HasNextPage, true));

        Assert.Contains("Past 7 days", cut.Markup);
        Assert.NotEmpty(cut.FindAll("[data-history-filter]"));
        // Relative to the document base so the snapshot resolves below the Ingress prefix as well as at the root.
        Assert.Equal($"api/v1/incidents/{incidents[0].Id:D}/snapshots/opaque-snapshot-id",
            cut.Find("[data-incident-snapshot]").GetAttribute("src"));
        Assert.True(cut.Find("[data-history-previous]").HasAttribute("disabled"));
        Assert.False(cut.Find("[data-history-next]").HasAttribute("disabled"));
    }

    [Fact]
    public async Task HistoryReplacesFailedSnapshotWithTruthfulUnavailableState()
    {
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("watchfloorLive.start", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.stop", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.audio", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.configure", _ => true);
        var incident = new IncidentSummary(
            Guid.NewGuid(), DateTimeOffset.UtcNow, null, "person", ["sample-camera-01"], 1, "opaque-snapshot-id");
        var cut = context.Render<HistoryView>(parameters => parameters
            .Add(component => component.Incidents, [incident]));

        await cut.Find("[data-incident-snapshot]").TriggerEventAsync("onerror", EventArgs.Empty);

        Assert.Empty(cut.FindAll("[data-incident-snapshot]"));
        Assert.Contains("No snapshot available", cut.Find("[data-snapshot-unavailable]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void MonitorConfirmationNamesOnlyServerReturnedSirensAndKeepsStopSeparate()
    {
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("watchfloorLive.start", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.stop", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.audio", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.configure", _ => true);
        context.JSInterop.SetupVoid("watchfloorDialog.show", _ => true);
        var intent = new AlarmIntent(Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(20),
            ["Sample Camera 04 Siren", "Sample Camera 08 Siren"]);

        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, (DashboardBootstrap.CreateFixture() with
            {
                Alarm = new(AlarmState.Confirming, []),
            }))
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a"))
            .Add(component => component.FocusedCameraId, "sample-camera-01")
            .Add(component => component.PendingAlarmIntent, intent));

        var confirmation = cut.Find("[data-alarm-confirmation]");
        Assert.Contains("Sample Camera 04 Siren", confirmation.TextContent, StringComparison.Ordinal);
        Assert.Contains("Sample Camera 08 Siren", confirmation.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("sample-camera-04", confirmation.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain(confirmation, cut.Find("[data-alarm-stop]").ParentElement!.Children);
        Assert.Equal("DIALOG", confirmation.TagName);
        Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "watchfloorDialog.show");
    }

    [Fact]
    public void MonitorOffersExplicitReturnWithoutClearingSuspendedPinIntent()
    {
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("watchfloorLive.start", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.stop", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.audio", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.configure", _ => true);
        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, DashboardBootstrap.CreateFixture())
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a") with { PinnedCameraId = "sample-camera-05" })
            .Add(component => component.FocusedCameraId, "sample-camera-02")
            .Add(component => component.HasSuspendedPin, true)
            .Add(component => component.CanReturnToPinnedCamera, true));

        Assert.Equal("Return to pinned camera", cut.Find("[data-return-to-pin]").TextContent.Trim());
        Assert.False(cut.Find("[data-return-to-pin]").HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettingsSeparatesGlobalFromThisAppAndHonorsRole(bool administrator)
    {
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("watchfloorLive.start", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.stop", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.audio", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.configure", _ => true);

        var cut = context.Render<SettingsView>(parameters => parameters
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a"))
            .Add(component => component.Cameras, CameraCatalog.Default)
            .Add(component => component.Capabilities, administrator
                ? DashboardCapabilities.Administrator
                : new(true, true, true, true, false, false, false, false))
            .Add(component => component.GlobalConfiguration, administrator
                ? new GlobalConfiguration(4, CameraCatalog.Default.Select(camera => camera.Id).ToArray(),
                    ["sample-camera-04", "sample-camera-08"])
                : null));

        Assert.Contains("This App", cut.Markup);
        Assert.Contains("Global", cut.Markup);
        Assert.Equal(!administrator, cut.Find("[data-global-save]").HasAttribute("disabled"));
        Assert.Equal(!administrator, cut.Find("[data-audit-access]").HasAttribute("disabled"));
        Assert.NotEmpty(cut.FindAll("[data-camera-move-up]"));
        Assert.NotEmpty(cut.FindAll("[data-camera-move-down]"));
    }

    [Fact]
    public void SettingsShowsTruthfulOwnPushOutcomeAndPreservesDisabledCameraPosition()
    {
        using var context = new BunitContext();
        context.JSInterop.SetupVoid("watchfloorLive.start", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.stop", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.audio", _ => true);
        context.JSInterop.SetupVoid("watchfloorLive.configure", _ => true);
        var cameras = CameraCatalog.Default.Select(camera => camera.Id == "sample-camera-02"
            ? camera with { Enabled = false }
            : camera).ToArray();
        var push = new PushInstallation(
            Guid.NewGuid(), "app-a", "Sample Display", DateTimeOffset.UtcNow, "unavailable", false);

        var cut = context.Render<SettingsView>(parameters => parameters
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a"))
            .Add(component => component.Cameras, cameras)
            .Add(component => component.PushInstallations, [push]));

        Assert.Contains("Sample Camera 02", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Disabled globally — local position preserved", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Last delivery: unavailable", cut.Find("[data-push-installation]").TextContent, StringComparison.Ordinal);
        Assert.Single(cut.FindAll("[data-push-test]"));
        Assert.Single(cut.FindAll("[data-push-revoke]"));
    }

    [Theory]
    [InlineData(AlarmState.Off, true, true, false)]
    [InlineData(AlarmState.Off, false, false, false)]
    [InlineData(AlarmState.Active, true, false, true)]
    [InlineData(AlarmState.Active, false, false, false)]
    public void AlarmControlsAreDisabledWithoutOperateAlarmCapability(AlarmState alarmState, bool operateAlarm, bool activateEnabled, bool stopEnabled)
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var bootstrap = DashboardBootstrap.CreateFixture() with
        {
            Alarm = new AlarmPresentationState(alarmState, []),
            Capabilities = DashboardCapabilities.Administrator with { OperateAlarm = operateAlarm },
        };

        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, bootstrap)
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a")));

        Assert.Equal(activateEnabled, !cut.Find("[data-alarm-activate]").HasAttribute("disabled"));
        Assert.Equal(stopEnabled, !cut.Find("[data-alarm-stop]").HasAttribute("disabled"));
    }
    [Theory]
    [InlineData("offline", "Offline: activation needs a live connection to the dashboard.")]
    [InlineData("not-admin", "Administrators only.")]
    [InlineData("no-sirens", "No verified sirens enabled. Sirens are held until an administrator enables them in Global settings after the attended safety test.")]
    [InlineData("pending", "Waiting for the server…")]
    [InlineData("active", "Alarm already active.")]
    [InlineData("unknown", "Alarm state unknown: waiting for the server.")]
    public void EveryDisabledActivationCauseHasOneDescribedReasonLine(string cause, string reason)
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var bootstrap = DashboardBootstrap.CreateFixture() with
        {
            Alarm = new AlarmPresentationState(cause switch
            {
                "active" => AlarmState.Active,
                "unknown" => AlarmState.Unknown,
                _ => AlarmState.Off,
            }, []),
            Capabilities = DashboardCapabilities.Administrator with { OperateAlarm = cause != "not-admin" },
            HasEnabledSirens = cause != "no-sirens",
        };

        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, bootstrap)
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a"))
            .Add(component => component.AlarmRequestPending, cause == "pending")
            .Add(component => component.ConnectionState,
                cause == "offline" ? ClientConnectionState.Offline : ClientConnectionState.Online));

        var button = cut.Find("[data-alarm-activate]");
        var line = cut.Find("[data-alarm-activate-reason]");
        Assert.True(button.HasAttribute("disabled"));
        Assert.Equal(reason, line.TextContent);
        Assert.Equal(line.Id, button.GetAttribute("aria-describedby"));
    }

    [Fact]
    public void EnabledActivationHasNoReasonLineAndNoDescription()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, DashboardBootstrap.CreateFixture() with
            {
                Alarm = new AlarmPresentationState(AlarmState.Off, []),
                Capabilities = DashboardCapabilities.Administrator,
                HasEnabledSirens = true,
            })
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a")));

        Assert.False(cut.Find("[data-alarm-activate]").HasAttribute("disabled"));
        Assert.Empty(cut.FindAll("[data-alarm-activate-reason]"));
        Assert.False(cut.Find("[data-alarm-activate]").HasAttribute("aria-describedby"));
    }

    [Fact]
    public void NoEnabledSirensDisablesActivationAndExplainsWhy()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, DashboardBootstrap.CreateFixture() with { HasEnabledSirens = false })
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a")));
        Assert.True(cut.Find("[data-alarm-activate]").HasAttribute("disabled"));
        Assert.Contains("No verified sirens enabled", cut.Find("[data-alarm-unavailable]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void AlarmFailureIsAccessibleAndStopRemainsAvailable()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, DashboardBootstrap.CreateFixture() with { Alarm = new(AlarmState.Unknown, []) })
            .Add(component => component.AlarmError, "Stop failed. Siren state is unknown; use Stop all sirens to reconcile.")
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a")));
        Assert.Contains("Stop failed", cut.Find("[role=alert][data-alarm-error]").TextContent, StringComparison.Ordinal);
        Assert.True(cut.Find("[data-alarm-activate]").HasAttribute("disabled"));
        Assert.False(cut.Find("[data-alarm-stop]").HasAttribute("disabled"));
    }
}
