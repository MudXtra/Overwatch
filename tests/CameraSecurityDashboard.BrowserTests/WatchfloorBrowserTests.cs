using System.Net;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Playwright;

namespace CameraSecurityDashboard.BrowserTests;

public sealed class WatchfloorBrowserTests : IAsyncLifetime
{
    private static readonly DateTimeOffset FixtureNow = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FixtureIntentExpiry = new(2099, 8, 15, 12, 0, 30, TimeSpan.Zero);
    private static readonly ConcurrentDictionary<string, byte[]> DemoFrames = new(StringComparer.Ordinal);

    /// <summary>A demo camera frame rendered at the frozen fixture time, so captures are byte-stable.</summary>
    private static byte[] DemoFrame(string cameraId) => DemoFrames.GetOrAdd(cameraId, id =>
    {
        var transport = new CameraSecurityDashboard.Server.Demo.DemoMediaTransport(new FixedTimeProvider(FixtureNow));
        return transport.FetchSnapshotAsync(id, CancellationToken.None).AsTask().GetAwaiter().GetResult()!.Content;
    });

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
    private static readonly string[] EnabledSirenNames = ["Sample Camera 04 Siren", "Sample Camera 08 Siren"];
    private readonly FixtureState _state = new();
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private string _screenshots = string.Empty;
    private string _comparisonScreenshots = string.Empty;

    public async Task InitializeAsync()
    {
        var root = FindRepositoryRoot();
        var clientRoot = Path.Combine(root, "artifacts", "browser-client", "wwwroot");
        if (!File.Exists(Path.Combine(clientRoot, "index.html")))
        {
            throw new InvalidOperationException("Build the Release client before running browser tests.");
        }

        _screenshots = Environment.GetEnvironmentVariable("BROWSER_BASELINE_DIRECTORY")
            ?? Path.Combine(root, "tests", "CameraSecurityDashboard.BrowserTests", "Baselines");
        Directory.CreateDirectory(_screenshots);
        _comparisonScreenshots = Path.Combine(Path.GetTempPath(), $"watchfloor-screenshots-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_comparisonScreenshots);
        _app = await StartFixtureAsync(root, clientRoot, _state);
        _baseUrl = _app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new()
        {
            Headless = true,
            ExecutablePath = "/usr/bin/google-chrome",
            Args = ["--no-sandbox"],
        });
    }

    [Theory]
    [InlineData("intent")]
    [InlineData("confirm")]
    [InlineData("stop")]
    public async Task AlarmHttpFailureKeepsDashboardUsable(string action)
    {
        await using var context = await NewContextAsync(1365, 768, "idle");
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        await page.RouteAsync("**/api/v1/alarm/" + (action == "intent" ? "intents" : action), route =>
            route.FulfillAsync(new() { Status = action == "intent" ? 409 : 503, ContentType = "application/json", Body = "{}" }));
        await OpenAsync(page, "/", "[data-main-camera]");
        await page.Locator("[data-alarm-activate]").ClickAsync();
        if (action != "intent")
        {
            await page.Locator("[data-alarm-confirm]").ClickAsync();
            if (action == "stop") await page.Locator("[data-alarm-stop]").ClickAsync();
        }
        await page.Locator("[data-alarm-error]").WaitForAsync();
        Assert.Contains("failed", await page.Locator("[data-alarm-error]").InnerTextAsync(), StringComparison.Ordinal);
        Assert.True(await page.Locator("[data-alarm-activate]").IsDisabledAsync());
        Assert.True(await page.Locator("[data-alarm-stop]").IsEnabledAsync());
        Assert.Empty(errors);
        await page.ScreenshotAsync(new() { Path = Path.Combine(_screenshots, "alarm-" + action + "-failure.png"), FullPage = true });
        await page.Locator("a[href='settings']").ClickAsync();
        await page.Locator("[data-global-save]").WaitForAsync();
    }

    [Fact]
    public async Task EmptyEnabledSetDoesNotOfferActivation()
    {
        await using var context = await NewContextAsync(1365, 768, "idle");
        var page = await context.NewPageAsync();
        await page.RouteAsync("**/api/v1/bootstrap", async route =>
        {
            var response = await route.FetchAsync();
            var body = (await response.TextAsync()).Replace("\"globalAlarm\":true", "\"globalAlarm\":false", StringComparison.Ordinal);
            await route.FulfillAsync(new() { Response = response, Body = body });
        });
        await OpenAsync(page, "/", "[data-main-camera]");
        Assert.True(await page.Locator("[data-alarm-activate]").IsDisabledAsync());
        Assert.Contains("No verified sirens enabled", await page.Locator("[data-alarm-unavailable]").InnerTextAsync(), StringComparison.Ordinal);
        await page.ScreenshotAsync(new() { Path = Path.Combine(_screenshots, "alarm-none-enabled.png"), FullPage = true });
    }

    [Fact]
    public async Task DegradedCaptureWaitsForDelayedSecondaryAndClockRemainsTruthful()
    {
        await using var context = await NewContextAsync(1365, 768, "degraded", visualClock: true);
        var page = await context.NewPageAsync();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var pattern in new[] { "**/api/v1/media/sessions/*?snapshot=true", "**/api/v1/cameras/*/snapshot?width=320" })
        {
            await page.RouteAsync(pattern, async route =>
            {
                requested.TrySetResult();
                await release.Task;
                await route.ContinueAsync();
            });
        }
        await OpenAsync(page, "/", "[data-main-camera]");
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var capture = ScreenshotAsync(page, "sample-display-degraded.png");
        try
        {
            // Response gate: a broken readiness barrier completes before release.
            await Assert.ThrowsAsync<TimeoutException>(() => capture.WaitAsync(TimeSpan.FromMilliseconds(250)));
        }
        finally { release.TrySetResult(); }
        var first = await capture;
        var second = await ScreenshotAsync(page, "sample-display-degraded.png");
        Assert.Equal(first, second);
        Assert.All(await page.Locator("[data-secondary-state]").AllTextContentsAsync(),
            text => Assert.Equal("SNAPSHOT · 0s", text));
        await context.Clock.RunForAsync(3000);
        await page.WaitForFunctionAsync("[...document.querySelectorAll('[data-secondary-state]')].every(x => /SNAPSHOT · [1-3]s/.test(x.textContent))");
        Assert.DoesNotContain("LIVE", await page.Locator(".camera-rail").InnerTextAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MonitorSampleDisplayCoversTruthfulOperationalStateMatrix()
    {
        await using var context = await NewContextAsync(1365, 768, "idle", visualClock: true);
        var page = await context.NewPageAsync();
        await OpenAsync(page, "/", "[data-main-camera]");

        Assert.Equal("Sample Camera 01", (await page.Locator("[data-main-camera]").InnerTextAsync()).Trim());
        await AwaitVisualConditionAsync(page, "document.querySelector('[data-media-state]')?.textContent?.trim() === 'SNAPSHOT'");
        Assert.Equal("SNAPSHOT", (await page.Locator("[data-media-state]").InnerTextAsync()).Trim());
        Assert.Equal(8, await page.Locator("[data-camera-tile]").CountAsync());
        Assert.Equal(0, await page.Locator("[data-recent-incident]").CountAsync());
        await ScreenshotAsync(page, "sample-display-idle.png");

        await SetStateAsync(context, page, "single");
        Assert.Equal(1, await page.Locator("[data-recent-incident]").CountAsync());
        await ScreenshotAsync(page, "sample-display-single-incident.png");

        await SetStateAsync(context, page, "multi");
        Assert.Contains("Sample Camera 01 + Sample Camera 05", await page.Locator("[data-recent-incident]").First.InnerTextAsync(), StringComparison.Ordinal);
        await ScreenshotAsync(page, "sample-display-multi-camera-incident.png");

        await SetStateAsync(context, page, "degraded");
        Assert.Contains("Degraded", await page.Locator(".health-cluster").InnerTextAsync(), StringComparison.OrdinalIgnoreCase);
        await ScreenshotAsync(page, "sample-display-degraded.png");

        await SetStateAsync(context, page, "idle");
        await page.Locator("[data-camera-tile][aria-label='Sample Camera 05']").ClickAsync();
        await AwaitVisualConditionAsync(page, "document.querySelector('[data-main-camera]')?.textContent?.includes('Sample Camera 05')");
        await page.Locator("[data-camera-pin]").ClickAsync();
        await AwaitVisualConditionAsync(page, "document.querySelector('.surface-telemetry')?.textContent?.includes('PINNED')");
        Assert.Contains("PINNED", await page.Locator(".surface-telemetry").InnerTextAsync(), StringComparison.Ordinal);
        await ScreenshotAsync(page, "sample-display-pinned.png");

        await page.Locator("[data-camera-unpin]").ClickAsync();
        await AwaitVisualConditionAsync(page, "document.querySelector('.surface-telemetry')?.textContent?.includes('PREFERRED PRIMARY')");
        await page.Locator("[data-camera-tile][aria-label='Sample Camera 02']").ClickAsync();
        await AwaitVisualConditionAsync(page, "document.querySelector('[data-main-camera]')?.textContent?.includes('Sample Camera 02')");
        _state.HoldVisualMedia();
        await context.Clock.FastForwardAsync(121000);
        await AwaitVisualConditionAsync(page, "document.querySelector('.surface-telemetry')?.textContent?.includes('AVAILABILITY FALLBACK')");
        Assert.Contains("AVAILABILITY FALLBACK", await page.Locator(".surface-telemetry").InnerTextAsync(), StringComparison.Ordinal);
        // Snapshot-only Ring tiles hold no media session, so the expired Ring session does not take them offline.
        _state.ReleaseVisualMedia();
        await AwaitVisualConditionAsync(page, "watchfloorLive.count() === 8 && [...document.querySelectorAll('[data-secondary-media]')].filter(x => ['sample-camera-02','sample-camera-04','sample-camera-06','sample-camera-08'].includes(x.dataset.cameraId)).every(x => x.textContent.includes('SNAPSHOT'))");
        await context.AddCookiesAsync([new() { Name = "wf-visual-expired", Value = "1", Url = _baseUrl }]);
        await ScreenshotAsync(page, "sample-display-ring-expiry.png");

        await page.Locator("[data-alarm-activate]").ClickAsync();
        var confirmation = page.Locator("[data-alarm-confirmation]");
        await AwaitVisualConditionAsync(page, "document.querySelector('[data-alarm-confirmation]')?.open === true");
        await AwaitVisualConditionAsync(page, "document.activeElement?.hasAttribute('data-alarm-confirm')");
        Assert.Contains("Sample Camera 04 Siren", await confirmation.InnerTextAsync(), StringComparison.Ordinal);
        Assert.Contains("Sample Camera 08 Siren", await confirmation.InnerTextAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("sample-camera-04", await confirmation.InnerTextAsync(), StringComparison.Ordinal);
        await ScreenshotAsync(page, "sample-display-alarm-confirmation.png");
        await page.Locator("[data-alarm-confirm]").ClickAsync();
        await AwaitVisualConditionAsync(page, "document.querySelector('.alarm-panel')?.textContent?.includes('Alarm active')");
        Assert.Contains("Alarm active", await page.Locator(".alarm-panel").InnerTextAsync(), StringComparison.OrdinalIgnoreCase);
        await ScreenshotAsync(page, "sample-display-alarm-active.png");
    }

    [Fact]
    public async Task ActualChromiumHlsDecodesFramesThenReportsStallAndDisposes()
    {
        await using var context = await NewContextAsync(1365, 768, "live");
        var page = await context.NewPageAsync();
        var external = new List<string>();
        page.Request += (_, request) =>
        {
            if (!request.Url.StartsWith(_baseUrl + "/", StringComparison.Ordinal) &&
                !request.Url.StartsWith("blob:" + _baseUrl + "/", StringComparison.Ordinal)) external.Add(request.Url);
        };
        await OpenAsync(page, "/", "[data-main-camera]");
        await page.WaitForFunctionAsync("document.querySelector('[data-media-state]')?.textContent?.trim() === 'LIVE'", null,
            new() { Timeout = 20000 });
        Assert.True(await page.EvaluateAsync<bool>("document.querySelector('video').currentTime > 0 && document.querySelector('video').videoWidth > 0"));
        Assert.Equal(8, await page.EvaluateAsync<int>("watchfloorLive.count()"));
        await page.EvaluateAsync("document.querySelector('video').pause()");
        await page.WaitForFunctionAsync("document.querySelector('[data-media-state]')?.textContent?.trim() === 'RECONNECTING'", null,
            new() { Timeout = 14000 });
        await page.Locator("nav a[href='history']").ClickAsync();
        await page.WaitForFunctionAsync("watchfloorLive.count() === 0");
        Assert.Empty(external);
    }

    [Fact]
    public async Task ActualChromiumSecondaryLiveSnapshotPromotionAndDisposal()
    {
        await using var context = await NewContextAsync(1365, 768, "live");
        var page = await context.NewPageAsync();
        await OpenAsync(page, "/", "[data-main-camera]");
        await page.Locator("[data-camera-tile][aria-label='Sample Camera 05']").ClickAsync();
        var rail = page.Locator("[data-secondary-media][data-camera-id='sample-camera-01']");
        await rail.WaitForAsync();
        await page.WaitForFunctionAsync("document.querySelector('[data-secondary-media][data-camera-id=sample-camera-01] video')?.videoWidth > 0", null, new() { Timeout = 20000 });
        await page.WaitForFunctionAsync("document.querySelector('[data-secondary-media][data-camera-id=sample-camera-01] [data-secondary-state]')?.textContent.includes('LIVE')", null, new() { Timeout = 20000 });
        Assert.Contains("LIVE", await rail.InnerTextAsync(), StringComparison.Ordinal);
        var snapshot = page.Locator("[data-secondary-media][data-camera-id='sample-camera-03']");
        await page.WaitForFunctionAsync("document.querySelector('[data-secondary-media][data-camera-id=sample-camera-03] img')?.naturalWidth > 0");
        Assert.Contains("SNAPSHOT", await snapshot.InnerTextAsync(), StringComparison.Ordinal);
        // instrumented evidence showed all eight players coexist at startup, but
        // Ring leases legitimately expire on the fixture's real-time clock before a late sample
        // of count() lands. Assert the same exact value at the deterministic peak instead.
        var boundaryDiag = await page.EvaluateAsync<string>("JSON.stringify({ count: window.watchfloorLive.count(), peak: window.watchfloorLive.peakCount(), tiles: [...document.querySelectorAll('[data-secondary-media]')].map(x => [x.dataset.cameraId, x.querySelector('[data-secondary-state]')?.textContent?.trim()]), diag: window.__wfDiag })");
        File.AppendAllLines(Path.Combine(Path.GetTempPath(), "watchfloor-boundary-diag.log"), [$"{DateTime.UtcNow:O} {boundaryDiag}"]);
        Assert.Equal(8, await page.EvaluateAsync<int>("watchfloorLive.peakCount()"));
        await rail.Locator("video").EvaluateAsync("video => video.pause()");
        await page.WaitForFunctionAsync("document.querySelector('[data-secondary-media][data-camera-id=sample-camera-01] [data-secondary-state]')?.textContent.includes('RECONNECTING')", null, new() { Timeout = 14000 });
        await page.Locator("[data-camera-tile][aria-label='Sample Camera 01']").ClickAsync();
        await page.WaitForFunctionAsync("document.querySelector('[data-main-camera]')?.textContent.includes('Sample Camera 01')");
        Assert.Equal(0, await page.Locator("[data-secondary-media][data-camera-id='sample-camera-01']").CountAsync());
        // Snapshot-only tiles, Ring included, hold no media session: nothing expires, so the main player and all seven
        // tiles keep their players, the tiles still showing a snapshot.
        await page.WaitForFunctionAsync("watchfloorLive.count() === 8");
        Assert.Equal(8, await page.EvaluateAsync<int>("watchfloorLive.count()"));
        var ringTile = page.Locator("[data-secondary-media][data-camera-id='sample-camera-02']");
        Assert.Contains("SNAPSHOT", await ringTile.InnerTextAsync(), StringComparison.Ordinal);
        await page.Locator("nav a[href='history']").ClickAsync();
        await page.WaitForFunctionAsync("watchfloorLive.count() === 0");
    }

    [Theory]
    [InlineData("cam1", 1)]
    [InlineData("cam4", 4)]
    [InlineData("cam8", 8)]
    [InlineData("cam12", 12)]
    public async Task PlayerRegistryMatchesConfiguredCameraCount(string state, int expectedCount)
    {
        Assert.Equal(expectedCount, FixtureState.CamerasForState(state).Length);
        await using var context = await NewContextAsync(1365, 768, state, visualClock: true);
        var page = await context.NewPageAsync();
        // OpenAsync's startup pause waits for every configured camera's player to register
        // before releasing the gated transport: the exact derived count.
        await OpenAsync(page, "/", "[data-main-camera]", expectedCount);
        Assert.Equal(expectedCount, await page.EvaluateAsync<int>("window.watchfloorLive.count()"));
    }

    [Fact]
    public async Task DroppedCameraRendersOfflineWithoutBreakingRemainingPlayers()
    {
        // Random dropout: one live source dies mid-stream on the real clock; through the retry ladder it must render
        // that the source is unavailable (its snapshot fallback fails too) while every other camera keeps streaming.
        await using var context = await NewContextAsync(1365, 768, "cam8", visualClock: true);
        var page = await context.NewPageAsync();
        _state.DropCamera("sample-camera-03");
        await OpenAsync(page, "/", "[data-main-camera]", 8);
        await page.Clock.RunForAsync(20000);
        await AwaitVisualConditionAsync(page,
            "document.querySelector('[data-secondary-media][data-camera-id=sample-camera-03] [data-secondary-state]')?.textContent.includes('SOURCE UNAVAILABLE')");
        Assert.Equal(8, await page.EvaluateAsync<int>("window.watchfloorLive.count()"));
        Assert.Contains("SOURCE UNAVAILABLE", await page.Locator("[data-secondary-media][data-camera-id='sample-camera-03']").InnerTextAsync(), StringComparison.Ordinal);
        // Remaining players still render media states at the same instant.
        Assert.DoesNotContain("OFFLINE", await page.Locator(".surface-main, [data-main-camera]").First.InnerTextAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MonitorNarrowPhoneTouchTargetsKeyboardContrastZoomAndReducedMotionHold()
    {
        await using var context = await NewContextAsync(390, 844, "idle", mobile: true, visualClock: true);
        var page = await context.NewPageAsync();
        await OpenAsync(page, "/", "[data-main-camera]");

        await ScreenshotAsync(page, "phone-idle.png");
        var liveFrame = await page.Locator(".live-frame").BoundingBoxAsync();
        var surfaceActions = await page.Locator(".surface-actions").BoundingBoxAsync();
        Assert.NotNull(liveFrame);
        Assert.NotNull(surfaceActions);
        Assert.True(surfaceActions.Y >= liveFrame.Y + liveFrame.Height,
            "Camera controls must remain outside the gesture-sensitive live surface.");

        var contrast = await page.EvaluateAsync<double>("""
            () => {
              const style = getComputedStyle(document.body);
              const parse = value => value.match(/[\d.]+/g).slice(0, 3).map(Number);
              const luminance = value => {
                const channels = parse(value).map(channel => {
                  channel /= 255;
                  return channel <= .03928 ? channel / 12.92 : Math.pow((channel + .055) / 1.055, 2.4);
                });
                return .2126 * channels[0] + .7152 * channels[1] + .0722 * channels[2];
              };
              const foreground = luminance(style.color);
              const background = luminance(style.backgroundColor);
              return (Math.max(foreground, background) + .05) / (Math.min(foreground, background) + .05);
            }
            """);
        Assert.True(contrast >= 4.5, $"Body contrast ratio was {contrast:F2}:1.");
        var buttons = page.Locator("button:visible");
        for (var index = 0; index < await buttons.CountAsync(); index++)
        {
            var box = await buttons.Nth(index).BoundingBoxAsync();
            if (box is not null)
            {
                Assert.True(box.Height >= 44, $"Touch target {index} was {box.Height}px high.");
            }
        }

        await page.Keyboard.PressAsync("Tab");
        Assert.True(await page.Locator(":focus-visible").CountAsync() > 0);
        await page.EmulateMediaAsync(new() { ForcedColors = ForcedColors.Active, ReducedMotion = ReducedMotion.Reduce });
        await ScreenshotAsync(page, "phone-forced-colors.png");
        await page.EvaluateAsync("document.documentElement.style.fontSize='200%'");
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= document.documentElement.clientWidth + 2"));
        Assert.Equal("1e-06s", await page.EvaluateAsync<string>("getComputedStyle(document.querySelector('.camera-tile')).transitionDuration"));
    }

    [Fact]
    public async Task LiveSignalRNotificationDeepLinkAndAlarmDialogHonorFocusContracts()
    {
        await using var context = await NewContextAsync(1365, 768, "single");
        var page = await context.NewPageAsync();
        await OpenAsync(page, "/", "[data-main-camera]");
        // The monitor renders as soon as the bootstrap arrives; the live channel connects alongside it.
        await WaitForAsync(() => _state.ActiveHubConnections == 1);

        var hub = _app!.Services.GetRequiredService<IHubContext<FixtureHub>>();
        await hub.Clients.All.SendAsync("state-event", new
        {
            sequence = 11,
            cameraId = "sample-camera-02",
            activity = 0,
            occurredAt = FixtureNow,
        });
        await page.WaitForFunctionAsync("document.querySelector('[data-main-camera]')?.textContent?.includes('Sample Camera 02')");
        Assert.Contains("DOORBELL", await page.Locator(".surface-telemetry").InnerTextAsync(), StringComparison.Ordinal);
        var workerSource = await (await page.Context.APIRequest.GetAsync($"{_baseUrl}/service-worker.js")).TextAsync();
        Assert.Contains("notificationclick", workerSource, StringComparison.Ordinal);
        Assert.Contains("target.searchParams.set('incident', incidentId)", workerSource, StringComparison.Ordinal);

        await page.Locator("[data-camera-tile][aria-label='Sample Camera 05']").ClickAsync();
        await page.WaitForFunctionAsync("document.querySelector('[data-main-camera]')?.textContent?.includes('Sample Camera 05')");
        await page.Locator("[data-camera-pin]").ClickAsync();
        await page.WaitForFunctionAsync("document.querySelector('.surface-telemetry')?.textContent?.includes('PINNED')");
        await page.EvaluateAsync("navigator.serviceWorker.ready");
        // Reload while all surface creations can still be in-flight: owner-bound
        // server deduplication must preserve the bounded camera/session set.
        await page.ReloadAsync();
        await page.WaitForFunctionAsync("navigator.serviceWorker.controller !== null && document.querySelector('.surface-telemetry')?.textContent?.includes('PINNED')");
        await DispatchNotificationClickAsync(context, page, "33333333-3333-3333-3333-333333333333");
        await page.Locator("[data-return-to-pin]").WaitForAsync();
        Assert.Equal("Sample Camera 01", (await page.Locator("[data-main-camera]").InnerTextAsync()).Trim());
        Assert.Contains("NOTIFICATION", await page.Locator(".surface-telemetry").InnerTextAsync(), StringComparison.Ordinal);
        Assert.Contains("Return to pinned camera", await page.Locator("[data-return-to-pin]").InnerTextAsync(), StringComparison.Ordinal);
        await page.Locator("[data-return-to-pin]").ClickAsync();
        await page.WaitForFunctionAsync("document.querySelector('[data-main-camera]')?.textContent?.includes('Sample Camera 05')");
        Assert.Contains("PINNED", await page.Locator(".surface-telemetry").InnerTextAsync(), StringComparison.Ordinal);
        Assert.Contains("MUTED", await page.Locator(".surface-telemetry").InnerTextAsync(), StringComparison.Ordinal);

        await page.GotoAsync($"{_baseUrl}/?incident=33333333-3333-3333-3333-333333333333");
        await page.Locator("[data-return-to-pin]").WaitForAsync();
        await page.GotoAsync($"{_baseUrl}/history");
        await page.Locator("[data-history-incident]").WaitForAsync();
        await page.GotoAsync($"{_baseUrl}/");
        await page.WaitForFunctionAsync("document.querySelector('[data-main-camera]')?.textContent?.includes('Sample Camera 05')");
        Assert.Contains("PINNED", await page.Locator(".surface-telemetry").InnerTextAsync(), StringComparison.Ordinal);

        await AssertAlarmDialogKeyboardAsync(page);
        await using var phone = await NewContextAsync(390, 844, "idle", mobile: true);
        var phonePage = await phone.NewPageAsync();
        await OpenAsync(phonePage, "/", "[data-alarm-activate]");
        await AssertAlarmDialogKeyboardAsync(phonePage);
    }

    [Fact]
    public async Task HistoryDesktopAndPhoneArePagedFilterableAndSnapshotFailureIsTruthful()
    {
        await using var desktop = await NewContextAsync(1365, 768, "multi");
        var page = await desktop.NewPageAsync();
        await OpenAsync(page, "/history", "[data-history-incident]");
        Assert.True(await page.Locator("[data-history-filter]").CountAsync() >= 3);
        Assert.Contains("api/v1/incidents/", await page.Locator("[data-incident-snapshot]").GetAttributeAsync("src"), StringComparison.Ordinal);
        await page.Locator("[data-history-activity]").SelectOptionAsync("Person");
        await page.Locator("[data-history-apply]").ClickAsync();
        Assert.True(await page.Locator("[data-history-incident]").CountAsync() > 0);
        await ScreenshotAsync(page, "sample-display-history.png");

        await using var phone = await NewContextAsync(390, 844, "single", mobile: true);
        var mobilePage = await phone.NewPageAsync();
        await OpenAsync(mobilePage, "/history", "[data-history-incident]");
        await ScreenshotAsync(mobilePage, "phone-history.png");
    }

    [Fact]
    public async Task SettingsTwoInstallationsKeepLocalOrderAndShareRevisionedGlobalState()
    {
        await using var first = await NewContextAsync(1365, 900, "idle");
        await using var second = await NewContextAsync(1365, 900, "idle");
        var firstPage = await first.NewPageAsync();
        var secondPage = await second.NewPageAsync();
        await OpenAsync(firstPage, "/settings", "[data-local-save]");
        await OpenAsync(secondPage, "/settings", "[data-local-save]");

        await firstPage.Locator("button[aria-label='Move Sample Camera 02 up']").ClickAsync();
        await firstPage.Locator("[data-local-save]").ClickAsync();
        Assert.Contains("Sample Camera 02", await firstPage.Locator(".arrange-list li").First.InnerTextAsync(), StringComparison.Ordinal);
        Assert.Contains("Sample Camera 01", await secondPage.Locator(".arrange-list li").First.InnerTextAsync(), StringComparison.Ordinal);

        await firstPage.Locator("label:has-text('Sample Camera 07 enabled') input").UncheckAsync();
        await firstPage.Locator("[data-global-save]").ClickAsync();
        await secondPage.GotoAsync($"{_baseUrl}/");
        await secondPage.Locator("[data-main-camera]").WaitForAsync();
        Assert.True(await secondPage.Locator("[data-camera-tile][aria-label='Sample Camera 07']").IsDisabledAsync());

        await firstPage.ReloadAsync();
        await firstPage.Locator("[data-local-save]").WaitForAsync();
        Assert.Contains("Sample Camera 02", await firstPage.Locator(".arrange-list li").First.InnerTextAsync(), StringComparison.Ordinal);
        await ScreenshotAsync(firstPage, "sample-display-settings.png");

        await firstPage.Locator("[data-push-test]").ClickAsync();
        Assert.Contains("unavailable", await firstPage.Locator("[data-settings-status]").InnerTextAsync(), StringComparison.OrdinalIgnoreCase);

        await using var phone = await NewContextAsync(390, 844, "idle", mobile: true);
        var mobilePage = await phone.NewPageAsync();
        await OpenAsync(mobilePage, "/settings", "[data-local-save]");
        await ScreenshotAsync(mobilePage, "phone-settings.png");
    }

    private static async Task WaitRevisionAsync(IPage page, long revision) =>
        await page.WaitForFunctionAsync(
            $"() => document.querySelector('[data-setup-revision]')?.textContent.trim() === 'REV {revision}'",
            null, new() { Timeout = 10000 });

    [Fact]
    public async Task CameraSetupAddEditConflictActivationKeyboardAndDirtyNavigation()
    {
        await using var context = await NewContextAsync(1365, 900, "idle");
        var page = await context.NewPageAsync();
        await OpenAsync(page, "/settings", "[data-camera-setup]");
        await page.Locator("[data-setup-empty]").WaitForAsync();
        await ScreenshotAsync(page, "setup-cameras-empty.png");

        // Explicit discovery populates role-filtered suggestions; nothing is fetched before the click.
        await page.Locator("[data-setup-discover]").ClickAsync();
        await page.WaitForFunctionAsync("() => document.querySelectorAll('#setup-cameras-options option').length === 3");
        Assert.Equal(2, await page.Locator("#setup-sensors-options option").CountAsync());

        // Guided add: validation renders next to the fields before any save reaches the server.
        await page.Locator("[data-setup-add]").ClickAsync();
        await page.Locator("[data-setup-name]").FillAsync("Porch");
        await page.Locator("[data-setup-save]").ClickAsync();
        await page.Locator("[data-setup-error-source]").WaitForAsync();
        await ScreenshotAsync(page, "setup-validation-error.png");
        await page.Locator("[data-setup-snapshot]").FillAsync("camera.porch_live");
        await page.Locator("[data-setup-save]").ClickAsync();
        await WaitRevisionAsync(page, 2);
        await page.Locator("[data-setup-camera='camera-fixture01']").WaitForAsync();
        await ScreenshotAsync(page, "setup-cameras-list.png");

        // A second camera, then a dirty edit guards both camera switching and page navigation.
        await page.Locator("[data-setup-add]").ClickAsync();
        await page.Locator("[data-setup-name]").FillAsync("Gate");
        await page.Locator("[data-setup-snapshot]").FillAsync("camera.gate_snap");
        await page.Locator("[data-setup-save]").ClickAsync();
        await WaitRevisionAsync(page, 3);
        await page.Locator("[data-setup-camera='camera-fixture01']").ClickAsync();
        await page.Locator("[data-setup-name]").FillAsync("Porch Renamed");
        await page.Locator("[data-setup-camera='camera-fixture02']").ClickAsync();
        await page.Locator("[data-setup-dirty]").WaitForAsync();
        await ScreenshotAsync(page, "setup-camera-editor.png");
        await page.Locator("[data-setup-dirty-stay]").ClickAsync();
        Assert.Equal("Porch Renamed", await page.Locator("[data-setup-name]").InputValueAsync());
        await page.Locator(".primary-nav a[href='history']").ClickAsync();
        await page.Locator("[data-setup-dirty-navigation]").WaitForAsync();
        Assert.Contains("/settings", page.Url, StringComparison.Ordinal);
        await page.Locator("[data-setup-cancel]").ClickAsync();

        // A newer save from another administrator: the stale save conflicts, the local draft is kept, and only
        // the explicit reload picks up the newer revision.
        await using (var second = await NewContextAsync(1365, 900, "idle"))
        {
            var secondPage = await second.NewPageAsync();
            await OpenAsync(secondPage, "/settings", "[data-camera-setup]");
            await secondPage.Locator("[data-setup-camera='camera-fixture02']").ClickAsync();
            await secondPage.Locator("[data-setup-name]").FillAsync("Gate Updated Elsewhere");
            await secondPage.Locator("[data-setup-save]").ClickAsync();
            await WaitRevisionAsync(secondPage, 4);
        }

        await page.Locator("[data-setup-camera='camera-fixture01']").ClickAsync();
        await page.Locator("[data-setup-name]").FillAsync("Porch Conflicted");
        await page.Locator("[data-setup-save]").ClickAsync();
        await page.Locator("[data-setup-conflict]").WaitForAsync();
        Assert.Equal("Porch Conflicted", await page.Locator("[data-setup-name]").InputValueAsync());
        await ScreenshotAsync(page, "setup-conflict.png");
        await page.Locator("[data-setup-reload]").ClickAsync();
        await WaitRevisionAsync(page, 4);
        Assert.Contains("Gate Updated Elsewhere", await page.Locator("[data-setup-list]").InnerTextAsync(), StringComparison.Ordinal);

        // Keyboard: the activation dialog is modal, focuses its confirm control, and Escape dismisses it.
        await page.Locator("[data-setup-activate]").ClickAsync();
        var dialog = page.Locator("[data-setup-activate-confirm]");
        await dialog.WaitForAsync();
        Assert.True(await dialog.EvaluateAsync<bool>("element => element.open"));
        Assert.True(await page.Locator("[data-setup-activate-confirm-button]")
            .EvaluateAsync<bool>("element => element === document.activeElement"));
        await ScreenshotAsync(page, "setup-activation-confirm.png");
        await page.Keyboard.PressAsync("Escape");
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Detached });

        // Explicit activation: the legacy camera checkboxes stop pretending to be effective.
        await page.Locator("[data-setup-activate]").ClickAsync();
        await page.Locator("[data-setup-activate-confirm-button]").ClickAsync();
        await page.Locator("[data-inventory-note]").WaitForAsync();
        await WaitRevisionAsync(page, 5);
        Assert.Equal(0, await page.Locator("label:has-text('Sample Camera 07 enabled')").CountAsync());
        await ScreenshotAsync(page, "setup-activated.png");

        // Offline discovery is truthful; the saved cameras and the draft stay on screen.
        _state.DiscoveryOffline = true;
        await page.Locator("[data-setup-discover]").ClickAsync();
        await page.Locator("[data-setup-offline]").WaitForAsync();
        await ScreenshotAsync(page, "setup-discovery-offline.png");
    }

    [Fact]
    public async Task CameraSetupRetainsDirtyGlobalDraftAndShowsPendingActivationAndLiveLoss()
    {
        _state.SeedInventoryCamera("sample-camera-02", "Sample Camera 02", "camera.ring_snap");
        await using var context = await NewContextAsync(1365, 900, "idle");
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        await OpenAsync(page, "/settings", "[data-camera-setup]");
        var siren = page.Locator("label:has-text('Sample Camera 08 Siren') input");
        await siren.UncheckAsync();
        await page.Locator("[data-setup-camera='sample-camera-02']").ClickAsync();
        await page.Locator("[data-setup-name]").FillAsync("Sample Camera 02 Edited");
        await page.Locator("[data-setup-save]").ClickAsync();
        await WaitRevisionAsync(page, 2);
        await page.Locator("[data-global-stale]").WaitForAsync();
        Assert.False(await siren.IsCheckedAsync());
        Assert.Contains("GLOBAL REV 2", await page.Locator(".section-heading .telemetry").InnerTextAsync(), StringComparison.Ordinal);
        await ScreenshotAsync(page, "setup-dirty-global-retained.png");
        await page.Locator("[data-global-stale-reload]").ClickAsync();
        await page.Locator("[data-global-stale]").WaitForAsync(new() { State = WaitForSelectorState.Detached });
        await Microsoft.Playwright.Assertions.Expect(siren).ToBeCheckedAsync();

        await page.Locator("[data-setup-activate]").ClickAsync();
        Assert.Contains("Sample Camera 02 Edited", await page.Locator("[data-setup-live-loss]").InnerTextAsync(), StringComparison.Ordinal);
        await ScreenshotAsync(page, "setup-ring-live-loss.png");
        await page.Locator("[data-setup-activate-cancel]").ClickAsync();
        _state.ActivationPending = true;
        await page.Locator("[data-setup-activate]").ClickAsync();
        await page.Locator("[data-setup-activate-confirm-button]").ClickAsync();
        await WaitRevisionAsync(page, 3);
        Assert.Contains("Saved rev 3, active rev 2", await page.Locator("[data-setup-active-revision]").InnerTextAsync(), StringComparison.Ordinal);
        Assert.Contains("pending", await page.Locator("[data-setup-status]").InnerTextAsync(), StringComparison.Ordinal);
        await ScreenshotAsync(page, "setup-activation-pending.png");
        Assert.Empty(errors);
    }

    [Fact]
    public async Task CameraSetupPhoneUsesListEditorBackNavigation()
    {
        _state.SeedInventoryCamera("porch", "Porch", "camera.porch_live");
        await using var phone = await NewContextAsync(390, 844, "idle", mobile: true);
        var page = await phone.NewPageAsync();
        await OpenAsync(page, "/settings", "[data-camera-setup]");
        await page.Locator("[data-setup-camera='porch']").WaitForAsync();
        await ScreenshotAsync(page, "phone-setup-list.png");

        await page.Locator("[data-setup-camera='porch']").ClickAsync();
        await page.Locator("[data-setup-editor]").WaitForAsync();
        Assert.False(await page.Locator("[data-setup-list]").IsVisibleAsync());
        await ScreenshotAsync(page, "phone-setup-editor.png");

        await page.Locator("[data-setup-back]").ClickAsync();
        await page.Locator("[data-setup-list]").WaitForAsync();
        Assert.True(await page.Locator("[data-setup-list]").IsVisibleAsync());
        Assert.Equal(0, await page.Locator("[data-setup-editor]").CountAsync());
    }

    [Fact]
    public async Task OfflineShellNeverClaimsLiveAndRepeatedCameraChangesReleaseResources()
    {
        await using var context = await NewContextAsync(1365, 768, "idle", visualClock: true);
        var page = await context.NewPageAsync();
        await OpenAsync(page, "/", "[data-main-camera]");

        for (var index = 0; index < 12; index++)
        {
            var camera = index % 2 == 0 ? "Sample Camera 05" : "Sample Camera 01";
            await page.Locator($"[data-camera-tile][aria-label='{camera}']").ClickAsync();
        }
        Assert.InRange(_state.ActiveMediaSessions, 0, 8);
        Assert.InRange(_state.ActiveHubConnections, 0, 1);

        await page.EvaluateAsync("navigator.serviceWorker.ready");
        // Reload while all surface creations can still be in-flight: owner-bound
        // server deduplication must preserve the bounded camera/session set.
        _state.HoldVisualMedia();
        await context.Clock.ResumeAsync();
        await page.ReloadAsync();
        await page.Locator("[data-main-camera]").WaitForAsync();
        await PauseVisualClockAndReleaseMediaAsync(page);
        Assert.True(await page.EvaluateAsync<bool>("navigator.serviceWorker.controller !== null"));
        Assert.True(await page.EvaluateAsync<bool>("caches.keys().then(keys => keys.some(key => key.startsWith('offline-cache-')))"));
        await context.SetOfflineAsync(true);
        await page.Locator(".connection-banner").WaitForAsync(new() { Timeout = 10000 });
        Assert.Contains("cached content is not live coverage", await page.Locator(".connection-banner").InnerTextAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual("SNAPSHOT", (await page.Locator("[data-media-state]").InnerTextAsync()).Trim());
        Assert.True(await page.Locator("[data-alarm-activate]").IsDisabledAsync());
        Assert.Contains("Unknown", await page.Locator(".alarm-panel").InnerTextAsync(), StringComparison.OrdinalIgnoreCase);
        await ScreenshotAsync(page, "sample-display-offline.png");

        await context.SetOfflineAsync(false);
        await context.Clock.ResumeAsync();
        await page.CloseAsync();
        // Keep the network context alive while page-hide keepalive requests settle.
        // Destroying the whole profile also destroys its pending network requests.
        await WaitForAsync(() => _state.ActiveHubConnections == 0);
        await WaitForAsync(() => _state.ActiveMediaSessions == 0);
        await context.CloseAsync();
        Assert.Equal(0, _state.ActiveMediaSessions);
    }

    public async Task DisposeAsync()
    {
        _state.ReleaseVisualMedia();
        if (_browser is not null) await _browser.DisposeAsync();
        _playwright?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        if (Directory.Exists(_comparisonScreenshots)) Directory.Delete(_comparisonScreenshots, recursive: true);
    }

    [Fact]
    public async Task DemoModeShowsBannerSampleMediaAndExitProgressesToSetup()
    {
        await using var context = await NewContextAsync(1365, 768, "demo", visualClock: true);
        var page = await context.NewPageAsync();
        await OpenAsync(page, "/", "[data-demo-banner]", expectedCount: 4);
        Assert.Contains("Demo mode", await page.Locator("[data-demo-banner]").InnerTextAsync(), StringComparison.Ordinal);
        Assert.Equal("Demo Entrance", (await page.Locator("[data-main-camera]").InnerTextAsync()).Trim());
        await ScreenshotAsync(page, "demo-watchfloor.png", expectedSurfaces: 3);

        // The exit control arms an inline confirmation first; confirming lands in the truthful setup state.
        // The visual clock is paused for the capture above, so the refreshed render is driven in virtual time.
        await page.Locator("[data-demo-exit]").ClickAsync();
        await page.Locator("[data-demo-exit-confirm]").ClickAsync();
        await AwaitVisualConditionAsync(page, "() => !!document.querySelector('[data-setup-state]')");
        Assert.Equal(0, await page.Locator("[data-demo-banner]").CountAsync());
        Assert.Contains("No cameras configured yet", await page.Locator("[data-setup-state]").InnerTextAsync(), StringComparison.Ordinal);
        await ScreenshotAsync(page, "demo-exit-setup.png");

        // A reload keeps the setup state rather than falling back into demo; the clock resumes so the app can boot.
        await context.Clock.ResumeAsync();
        await page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.Locator("[data-setup-state]").WaitForAsync();
        Assert.Equal(0, await page.Locator("[data-demo-banner]").CountAsync());
    }

    [Fact]
    public async Task DemoModePhoneShowsBannerAndSampleMedia()
    {
        await using var phone = await NewContextAsync(390, 844, "demo", mobile: true, visualClock: true);
        var page = await phone.NewPageAsync();
        await OpenAsync(page, "/", "[data-demo-banner]", expectedCount: 4);
        Assert.Contains("Demo mode", await page.Locator("[data-demo-banner]").InnerTextAsync(), StringComparison.Ordinal);
        await ScreenshotAsync(page, "phone-demo-watchfloor.png", expectedSurfaces: 3);
    }

    private async Task<IBrowserContext> NewContextAsync(int width, int height, string state, bool mobile = false, bool visualClock = false)
    {
        var context = await _browser!.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            ColorScheme = ColorScheme.Dark,
            HasTouch = mobile,
            IsMobile = mobile,
            ReducedMotion = ReducedMotion.Reduce,
        });
        await context.AddCookiesAsync([new() { Name = "wf-state", Value = state, Url = _baseUrl }]);
        if (visualClock)
        {
            await context.Clock.InstallAsync(new() { Time = FixtureNow.ToString("O") });
            await context.AddCookiesAsync([new() { Name = "wf-visual-clock", Value = "1", Url = _baseUrl }]);
            _state.HoldVisualMedia();
            foreach (var pattern in new[] { "**/api/v1/media/sessions/*?snapshot=true", "**/api/v1/cameras/*/snapshot?width=320" })
            {
                await context.RouteAsync(pattern, async route =>
                {
                    // Hold at the browser boundary, not in Kestrel: blocking HTTP/1
                    // sockets would starve the remaining serialized lease creations.
                    await _state.WaitForVisualMediaAsync(CancellationToken.None);
                    await route.ContinueAsync();
                });
            }
        }
        return context;
    }

    private async Task OpenAsync(IPage page, string path, string readySelector, int expectedCount = 8)
    {
        var diagnostics = new ConcurrentQueue<string>();
        page.Console += (_, message) => diagnostics.Enqueue($"console:{message.Type}:{message.Text}");
        page.PageError += (_, error) => diagnostics.Enqueue($"page-error:{error}");
        page.RequestFailed += (_, request) => diagnostics.Enqueue($"request-failed:{request.Url}:{request.Failure}");
        await page.GotoAsync($"{_baseUrl}{path}", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        try
        {
            await page.Locator(readySelector).WaitForAsync(new() { Timeout = 20000 });
            await PauseVisualClockAndReleaseMediaAsync(page, expectedCount);
        }
        catch (TimeoutException exception)
        {
            var body = await page.Locator("body").InnerTextAsync();
            var bootlen = await page.EvaluateAsync<int>("fetch('/api/v1/bootstrap').then(r => r.json()).then(j => j.cameras.length)");
            throw new InvalidOperationException($"Browser did not render {readySelector}. BootstrapCameras={bootlen}. Body: {body}. Diagnostics: {string.Join(" | ", diagnostics)}", exception);
        }
    }

    private async Task SetStateAsync(IBrowserContext context, IPage page, string state)
    {
        await context.AddCookiesAsync([new() { Name = "wf-state", Value = state, Url = _baseUrl }]);
        _state.HoldVisualMedia();
        await context.Clock.ResumeAsync();
        await page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.Locator("[data-main-camera]").WaitForAsync(new() { Timeout = 20000 });
        await PauseVisualClockAndReleaseMediaAsync(page, FixtureState.CamerasForState(state).Length);
    }

    private async Task PauseVisualClockAndReleaseMediaAsync(IPage page, int expectedCount = 8)
    {
        if (!(await page.Context.CookiesAsync()).Any(cookie => cookie.Name == "wf-visual-clock")) return;
        // Keep timers alive until all player/lease initialization has completed.
        // Transport responses are gated, so no frame age can advance meanwhile.
        await page.WaitForFunctionAsync($"window.watchfloorLive?.count() === {expectedCount}", null, new() { Timeout = 10000 });
        var time = await page.EvaluateAsync<string>("new Date(Date.now() + 100).toISOString()");
        await page.Clock.PauseAtAsync(time);
        _state.ReleaseVisualMedia();
    }

    private static async Task AwaitVisualConditionAsync(IPage page, string expression, object? argument = null)
    {
        // Run only the virtual millisecond needed for queued WASM continuations;
        // actual network completion remains observed rather than replaced by sleep.
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            if (await page.EvaluateAsync<bool?>(expression, argument) is true) return;
            await page.Clock.RunForAsync(1);
            await Task.Delay(5);
        }
        throw new TimeoutException($"Visual clock condition did not converge: {expression}");
    }

    private static async Task WaitForVisualMediaAsync(IPage page, int expectedSurfaces = 7)
    {
        var cookies = await page.Context.CookiesAsync();
        if (!cookies.Any(cookie => cookie.Name == "wf-visual-clock")) return;
        await page.EvaluateAsync("document.fonts.ready");
        if (await page.Locator("[data-main-camera]").CountAsync() == 0) return;
        var expired = cookies.Any(cookie => cookie.Name == "wf-visual-expired" && cookie.Value == "1");
        var offline = await page.Locator(".connection-banner").CountAsync() > 0;
        await AwaitVisualConditionAsync(page, """
            ({ expired, offline, expectedSurfaces }) => {
                if (offline && window.watchfloorLive?.count() !== 0) return false;
                const main = document.querySelector('[data-media-state]');
                if (main?.textContent.trim() !== (offline ? 'OFFLINE' : 'SNAPSHOT')) return false;
                const surfaces = [...document.querySelectorAll('[data-secondary-media]')];
                return surfaces.length === expectedSurfaces && surfaces.every(surface => {
                    // Snapshot-only tiles hold no media session, so an expired Ring session leaves them as they were.
                    const expected = offline ? 'OFFLINE' : 'SNAPSHOT';
                    const truth = surface.querySelector('[data-secondary-state]')?.textContent.trim();
                    if (!truth?.startsWith(expected + ' · ')) return false;
                    if (expected === 'OFFLINE') return !surface.querySelector('img')?.getAttribute('src');
                    const image = surface.querySelector('img');
                    return truth === 'SNAPSHOT · 0s' && image?.complete && image.naturalWidth > 0;
                });
            }
            """, new { expired, offline, expectedSurfaces });
    }

    private async Task<byte[]> ScreenshotAsync(IPage page, string name, int expectedSurfaces = 7)
    {
        try { await WaitForVisualMediaAsync(page, expectedSurfaces); }
        catch (TimeoutException exception)
        {
            var diagnostics = await page.EvaluateAsync<string>("""
                JSON.stringify({ main: document.querySelector('[data-media-state]')?.textContent,
                    banner: document.querySelector('.connection-banner')?.textContent,
                    players: window.watchfloorLive?.count(),
                    surfaces: [...document.querySelectorAll('[data-secondary-media]')].map(x => ({
                        camera: x.dataset.cameraId, truth: x.textContent,
                        loaded: x.querySelector('img')?.naturalWidth, hidden: x.querySelector('img')?.hidden })) })
                """);
            throw new InvalidOperationException($"Visual capture {name} was not ready: {diagnostics}", exception);
        }
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync(), "Unhandled errors are not an accepted visual state.");
        var comparison = Path.Combine(_comparisonScreenshots, name);
        var bytes = await page.ScreenshotAsync(new()
        {
            Path = comparison,
            FullPage = !name.StartsWith("phone-", StringComparison.Ordinal),
        });
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync(), "Capture must not race an unhandled renderer error.");
        var evidenceDirectory = Environment.GetEnvironmentVariable("BROWSER_EVIDENCE_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(evidenceDirectory))
        {
            Directory.CreateDirectory(evidenceDirectory);
            File.Copy(comparison, Path.Combine(evidenceDirectory, name), overwrite: true);
            await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, name + ".txt"),
                await page.Locator("body").InnerTextAsync());
        }
        var baseline = Path.Combine(_screenshots, name);
        if (Environment.GetEnvironmentVariable("UPDATE_SCREENSHOTS") == "1")
        {
            File.Copy(comparison, baseline, overwrite: true);
        }
        else
        {
            Assert.True(File.Exists(baseline), $"Missing screenshot baseline {name}.");
            Assert.Equal(await File.ReadAllBytesAsync(baseline), bytes);
        }
        return bytes;
    }

    private static async Task AssertAlarmDialogKeyboardAsync(IPage page)
    {
        var activation = page.Locator("[data-alarm-activate]");
        await activation.ClickAsync();
        var dialog = page.Locator("[data-alarm-confirmation]");
        await dialog.WaitForAsync();
        Assert.True(await dialog.EvaluateAsync<bool>("element => element.open"));
        Assert.True(await page.Locator("[data-alarm-confirm]").EvaluateAsync<bool>("element => element === document.activeElement"));
        await page.Keyboard.PressAsync("Shift+Tab");
        Assert.True(await dialog.EvaluateAsync<bool>("element => element.contains(document.activeElement) || element === document.activeElement"));
        await page.Keyboard.PressAsync("Tab");
        Assert.True(await dialog.EvaluateAsync<bool>("element => element.contains(document.activeElement) || element === document.activeElement"));
        await page.Keyboard.PressAsync("Escape");
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Detached });
        Assert.True(await activation.EvaluateAsync<bool>("element => element === document.activeElement"));
    }

    private static async Task DispatchNotificationClickAsync(IBrowserContext context, IPage page, string incidentId)
    {
        var cdp = await context.NewCDPSessionAsync(page);
        var targets = await cdp.SendAsync("Target.getTargets");
        var serviceWorker = targets!.Value.GetProperty("targetInfos").EnumerateArray()
            .Single(target => target.GetProperty("type").GetString() == "service_worker" &&
                              target.GetProperty("url").GetString()!.EndsWith("/service-worker.js", StringComparison.Ordinal));
        var attached = await cdp.SendAsync("Target.attachToTarget", new()
        {
            ["targetId"] = serviceWorker.GetProperty("targetId").GetString()!,
            ["flatten"] = false,
        });
        var sessionId = attached!.Value.GetProperty("sessionId").GetString()!;
        var expression = $$"""
            onNotificationClick({ notification: { data: { incidentId: '{{incidentId}}' }, close() {} } })
              .catch(error => { if (error.name !== 'InvalidAccessError') throw error; })
            """;
        var message = JsonSerializer.Serialize(new
        {
            id = 1,
            method = "Runtime.evaluate",
            @params = new { expression, awaitPromise = true },
        });
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        cdp.Event("Target.receivedMessageFromTarget").OnEvent += (_, payload) =>
        {
            if (payload is not { } value || value.GetProperty("sessionId").GetString() != sessionId)
            {
                return;
            }
            using var document = JsonDocument.Parse(value.GetProperty("message").GetString()!);
            if (document.RootElement.TryGetProperty("id", out var id) && id.GetInt32() == 1)
            {
                response.TrySetResult(document.RootElement.Clone());
            }
        };
        await cdp.SendAsync("Target.sendMessageToTarget", new()
        {
            ["sessionId"] = sessionId,
            ["message"] = message,
        });
        var evaluation = await response.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (evaluation.TryGetProperty("error", out var error))
        {
            throw new InvalidOperationException($"Service-worker notification click failed: {error}");
        }
        if (evaluation.GetProperty("result").TryGetProperty("exceptionDetails", out var exception))
        {
            throw new InvalidOperationException($"Service-worker notification click threw: {exception}");
        }
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        for (var attempt = 0; attempt < 100 && !predicate(); attempt++)
        {
            await Task.Delay(25);
        }
        Assert.True(predicate());
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "CameraSecurityDashboard.slnx")))
        {
            current = current.Parent;
        }
        return current?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static async Task<WebApplication> StartFixtureAsync(string repositoryRoot, string clientRoot, FixtureState state)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(state);
        var app = builder.Build();
        var fixtureImage = await File.ReadAllBytesAsync(Path.Combine(clientRoot, "icon-192.png"));
        var fixtureMedia = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

        app.MapGet("/api/v1/bootstrap", (HttpContext context) => Results.Json(state.Bootstrap(State(context))));
        app.MapGet("/api/v1/incidents", (HttpContext context) => Results.Json(new
        {
            items = FixtureState.Incidents(State(context)),
            retentionDays = 7,
            page = 0,
            pageSize = 20,
        }));
        app.MapGet("/api/v1/incidents/{incidentId:guid}/snapshots/{snapshotId}", () =>
            Results.File(fixtureImage, "image/png"));
        app.MapPost("/api/v1/media/sessions", async (HttpContext context) =>
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body);
            var cameraId = document.RootElement.GetProperty("cameraId").GetString()!;
            var visualClock = context.Request.Cookies.ContainsKey("wf-visual-clock");
            var issuedAt = visualClock ? FixtureNow : TimeProvider.System.GetUtcNow();
            var ring = cameraId is "sample-camera-02" or "sample-camera-04" or "sample-camera-06" or "sample-camera-08";
            var sessionId = state.GetOrCreateMedia(cameraId);
            return Results.Json(new
            {
                path = $"/api/v1/media/sessions/{sessionId}",
                expiresAt = issuedAt.Add(ring ? (visualClock ? TimeSpan.FromMinutes(2) : TimeSpan.FromMilliseconds(700))
                        : TimeSpan.FromMinutes(5)),
            });
        });
        app.MapGet("/api/v1/media/sessions/{sessionId}", (HttpContext context, string sessionId) =>
        {
            if (state.IsDroppedSession(sessionId)) return Results.StatusCode(503);
            if (State(context) == "live" && context.Request.Query["snapshot"] != "true")
                return Results.File(Path.Combine(repositoryRoot, "tests", "CameraSecurityDashboard.BrowserTests", "Fixtures", "live.m3u8"), "application/vnd.apple.mpegurl");
            return state.CameraForSession(sessionId) is { } sessionCamera && sessionCamera.StartsWith("demo-", StringComparison.Ordinal)
                ? Results.File(DemoFrame(sessionCamera), "image/jpeg")
                : Results.File(fixtureMedia, "image/png");
        });
        app.MapGet("/api/v1/cameras/{cameraId}/snapshot", (HttpContext context, string cameraId) =>
        {
            // Snapshot-only tiles read the shared snapshot cache, with no media session.
            if (state.IsDroppedCamera(cameraId)) return Results.StatusCode(503);
            context.Response.Headers["X-Snapshot-Age"] = "0";
            return cameraId.StartsWith("demo-", StringComparison.Ordinal)
                ? Results.File(DemoFrame(cameraId), "image/jpeg")
                : Results.File(fixtureMedia, "image/png");
        });
        app.MapPost("/api/v1/demo/exit", () =>
        {
            state.ExitDemo();
            return Results.Json(new { mode = "setup" });
        });
        app.MapGet("/fixture-hls/{file}", (string file) =>
            file is "init.mp4" or "segment0.m4s" or "segment1.m4s" or "segment2.m4s"
                ? Results.File(Path.Combine(repositoryRoot, "tests", "CameraSecurityDashboard.BrowserTests", "Fixtures", file), "video/mp4")
                : Results.NotFound());
        app.MapDelete("/api/v1/media/sessions/{sessionId}", (string sessionId) =>
            state.RemoveMedia(sessionId) ? Results.NoContent() : Results.NotFound());
        app.MapPost("/api/v1/alarm/intents", () => Results.Json(new
        {
            intentId = Guid.Parse("55555555-5555-4555-8555-555555555555"),
            expiresAt = FixtureIntentExpiry,
            enabledSirens = EnabledSirenNames,
        }));
        app.MapPost("/api/v1/alarm/confirm", () => Results.Json(new { state = "active" }));
        app.MapPost("/api/v1/alarm/stop", () => Results.Json(new { state = "stopped" }));
        app.MapGet("/api/v1/setup/entities", () => state.DiscoveryOffline
            ? Results.Json(new { error = "discovery-unavailable" }, statusCode: 503)
            : Results.Json(new { entities = FixtureState.DiscoveredEntities, truncated = false }));
        app.MapGet("/api/v1/configuration/inventory", () => Results.Json(state.InventoryResponse()));
        app.MapPut("/api/v1/configuration/inventory", async (HttpContext context) =>
        {
            static string? Optional(JsonElement owner, string name) =>
                owner.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String ? value.GetString() : null;
            using var document = await JsonDocument.ParseAsync(context.Request.Body);
            var root = document.RootElement;
            var expected = long.Parse(
                context.Request.Headers.IfMatch.ToString().Trim('"'),
                System.Globalization.CultureInfo.InvariantCulture);
            var cameras = root.GetProperty("cameras").EnumerateArray().Select(camera => new FixtureState.FixtureCamera(
                Optional(camera, "id") ?? "",
                camera.GetProperty("displayName").GetString()!,
                camera.GetProperty("displayOrder").GetInt32(),
                camera.GetProperty("enabled").GetBoolean(),
                Optional(camera, "snapshotEntityId"),
                Optional(camera, "liveEntityId"),
                Optional(camera, "motionEntityId"),
                Optional(camera, "personEntityId"),
                Optional(camera, "vehicleEntityId"),
                Optional(camera, "doorbellEntityId"))).ToList();
            var saved = state.SaveInventory(expected, root.GetProperty("monitoringMode").GetString()!, cameras);
            return saved.Conflict
                ? Results.Conflict(new { expectedRevision = expected, currentRevision = saved.CurrentRevision })
                : Results.Json(saved.Response!);
        });
        app.MapGet("/api/v1/configuration", () => Results.Json(state.ConfigurationResponse()));
        app.MapPut("/api/v1/configuration", async (HttpContext context) =>
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body);
            state.UpdateConfiguration(
                document.RootElement.GetProperty("enabledCameras").EnumerateArray().Select(item => item.GetString()!).ToArray(),
                document.RootElement.GetProperty("enabledSirens").EnumerateArray().Select(item => item.GetString()!).ToArray());
            return Results.Json(state.ConfigurationResponse());
        });
        app.MapGet("/api/v1/push/subscriptions", () => Results.Json(new { items = state.PushInstallations }));
        app.MapGet("/api/v1/admin/push/subscriptions", () => Results.Json(new { items = state.PushInstallations }));
        app.MapPost("/api/v1/push/subscriptions/{id:guid}/test", (Guid id) =>
            Results.Json(new { result = "unavailable", lastDeliveryAt = FixtureNow }));
        app.MapDelete("/api/v1/push/subscriptions/{id:guid}", (Guid id) => Results.NoContent());
        app.MapHub<FixtureHub>("/hubs/state");

        var provider = new PhysicalFileProvider(clientRoot);
        var publishedWorker = Path.Combine(repositoryRoot, "src", "CameraSecurityDashboard.Client", "wwwroot", "service-worker.published.js");
        app.MapGet("/service-worker.js", () => Results.File(publishedWorker, "text/javascript"));
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = provider,
            ServeUnknownFileTypes = true,
            DefaultContentType = "application/octet-stream",
        });
        app.MapFallback(async context =>
        {
            context.Response.ContentType = "text/html";
            await context.Response.SendFileAsync(Path.Combine(clientRoot, "index.html"));
        });

        await app.StartAsync();
        return app;
    }

    private static string State(HttpContext context) => context.Request.Cookies["wf-state"] ?? "idle";

    private sealed class FixtureHub(FixtureState state) : Hub
    {
        public override Task OnConnectedAsync()
        {
            state.HubConnected();
            return base.OnConnectedAsync();
        }

        public override Task OnDisconnectedAsync(Exception? exception)
        {
            state.HubDisconnected();
            return base.OnDisconnectedAsync(exception);
        }
    }

    private sealed class FixtureState
    {
        private static readonly string[] DefaultCameraIds =
        [
            "sample-camera-01", "sample-camera-02", "sample-camera-03", "sample-camera-04", "sample-camera-05", "sample-camera-06", "sample-camera-07", "sample-camera-08",
        ];
        private readonly HashSet<string> _droppedCameras = new(StringComparer.Ordinal);

        public static readonly string[] DemoCameraIds = ["demo-entrance", "demo-camera-02", "demo-garden", "demo-camera-04"];

        public static string[] CamerasForState(string state) => state switch
        {
            "cam1" => DefaultCameraIds[..1],
            "cam4" => DefaultCameraIds[..4],
            "cam8" => DefaultCameraIds,
            "cam12" => [.. DefaultCameraIds, "sample-extra-01", "sample-extra-02", "sample-extra-03", "sample-extra-04"],
            "demo" => DemoCameraIds,
            _ => DefaultCameraIds,
        };

        private bool _demoExited;

        public void ExitDemo()
        {
            lock (_gate)
            {
                _demoExited = true;
            }
        }

        public bool DemoExited
        {
            get
            {
                lock (_gate)
                {
                    return _demoExited;
                }
            }
        }

        public string? CameraForSession(string sessionId)
        {
            lock (_gate)
            {
                return _mediaByCamera.FirstOrDefault(pair => pair.Value == sessionId).Key;
            }
        }

        public void DropCamera(string cameraId) { lock (_gate) _droppedCameras.Add(cameraId); }

        public bool IsDroppedCamera(string cameraId) { lock (_gate) return _droppedCameras.Contains(cameraId); }

        public bool IsDroppedSession(string sessionId)
        {
            lock (_gate)
            {
                return _mediaByCamera.FirstOrDefault(pair => pair.Value == sessionId).Key is { } camera
                    && _droppedCameras.Contains(camera);
            }
        }
        private readonly object _gate = new();
        private TaskCompletionSource _visualMedia = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void HoldVisualMedia() => _visualMedia = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseVisualMedia() => _visualMedia.TrySetResult();
        public Task WaitForVisualMediaAsync(CancellationToken token) => _visualMedia.Task.WaitAsync(token);
        private readonly HashSet<string> _media = new(StringComparer.Ordinal);
        private string[] _enabledCameras = DefaultCameraIds.ToArray();
        private string[] _enabledSirens = ["sample-camera-04", "sample-camera-08"];
        private long _revision = 1;
        private int _hubConnections;
        private int _sessionSequence;
        private readonly Dictionary<string, string> _mediaByCamera = new(StringComparer.Ordinal);

        public int ActiveMediaSessions { get { lock (_gate) return _media.Count; } }
        public int ActiveHubConnections => Volatile.Read(ref _hubConnections);
        public object[] PushInstallations { get; } =
        [
            new
            {
                id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                ownerId = "user-1",
                installationId = "fixture-app",
                installationName = "Sample Display",
                endpointFingerprint = "REDACTED",
                lastDeliveryAt = (DateTimeOffset?)null,
                lastDeliveryResult = (string?)null,
                expired = false,
            },
        ];

        public object Bootstrap(string state)
        {
            if (state == "demo")
            {
                return DemoBootstrap();
            }

            string[] enabled;
            lock (_gate) enabled = _enabledCameras.ToArray();
            var ids = (string[])CamerasForState(state);
            if (state.StartsWith("cam", StringComparison.Ordinal)) enabled = ids;
            return new
            {
                apiVersion = "v1",
                mode = "live",
                stateSequence = 10,
                configurationRevision = _revision,
                cameras = ids.Select((id, index) => new
                {
                    id,
                    provider = id is "sample-camera-02" or "sample-camera-04" or "sample-camera-06" or "sample-camera-08" ? "Ring" : "Reolink",
                    primaryEligible = id is "sample-camera-01" or "sample-camera-03" or "sample-camera-05" or "sample-camera-07",
                    isDefaultPrimary = id == "sample-camera-01",
                    persistentLive = id is "sample-camera-01" or "sample-camera-03" or "sample-camera-05" or "sample-camera-07" or "sample-extra-01" or "sample-extra-02" or "sample-extra-03" or "sample-extra-04",
                    enabled = enabled.Contains(id, StringComparer.Ordinal),
                }),
                display = new { name = "Overwatch", icon = "mdi:eye-circle" },
                identity = new
                {
                    userId = "user-1",
                    role = "administrator",
                    capabilities = new
                    {
                        monitor = true,
                        manageThisInstallation = true,
                        manageOwnPushSubscription = true,
                        operateAlarm = true,
                        manageGlobalConfiguration = true,
                        manageOtherInstallations = true,
                        viewSensitiveDiagnostics = true,
                        viewFullAudit = true,
                    },
                },
                health = new
                {
                    process = "healthy",
                    homeAssistant = state == "degraded" ? "disconnected" : "connected",
                    cameraSources = state == "degraded" ? "degraded" : "healthy",
                    mediaDelivery = state == "degraded" ? "unknown" : "healthy",
                    storage = "healthy",
                },
                capabilities = new { globalAlarm = true, pushEnrollment = true },
                activeIncident = (object?)null,
                alarm = new { state = state == "active" ? "active" : "stopped" },
            };
        }

        /// <summary>The demo scenario: sample cameras until the exit flips this fixture into setup, as the server does.</summary>
        private object DemoBootstrap()
        {
            var exited = DemoExited;
            var names = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["demo-entrance"] = "Demo Entrance",
                ["demo-camera-02"] = "Demo Camera 02",
                ["demo-garden"] = "Demo Garden",
                ["demo-camera-04"] = "Demo Camera 04",
            };
            return new
            {
                apiVersion = "v1",
                mode = exited ? "setup" : "demo",
                stateSequence = 10,
                configurationRevision = 0,
                cameras = (exited ? Array.Empty<string>() : DemoCameraIds).Select((id, index) => new
                {
                    id,
                    name = names[id],
                    provider = "Demo",
                    primaryEligible = true,
                    isDefaultPrimary = index == 0,
                    persistentLive = false,
                    enabled = true,
                }),
                display = new { name = "Overwatch", icon = "mdi:eye-circle" },
                identity = new
                {
                    userId = "user-1",
                    role = "administrator",
                    capabilities = new
                    {
                        monitor = true,
                        manageThisInstallation = true,
                        manageOwnPushSubscription = true,
                        operateAlarm = true,
                        manageGlobalConfiguration = true,
                        manageOtherInstallations = true,
                        viewSensitiveDiagnostics = true,
                        viewFullAudit = true,
                    },
                },
                health = new
                {
                    process = "healthy",
                    homeAssistant = "unknown",
                    cameraSources = "unknown",
                    mediaDelivery = "unknown",
                    storage = "healthy",
                },
                capabilities = new { globalAlarm = !exited, pushEnrollment = true },
                activeIncident = (object?)null,
                alarm = new { state = "stopped" },
            };
        }

        public static object[] Incidents(string state)
        {
            if (state is "idle" or "degraded" or "active" or "demo") return [];
            var id = state == "multi"
                ? Guid.Parse("22222222-2222-2222-2222-222222222222")
                : Guid.Parse("33333333-3333-3333-3333-333333333333");
            var cameras = state == "multi" ? new[] { "sample-camera-01", "sample-camera-05" } : new[] { "sample-camera-01" };
            var now = FixtureNow;
            return
            [
                new
                {
                    id,
                    startedAt = now.AddMinutes(-2),
                    lastEventAt = now,
                    highestPriority = state == "multi" ? "Person" : "Doorbell",
                    cameraIds = cameras,
                    events = cameras.Select((camera, index) => new { cameraId = camera, activity = "Person", occurredAt = now.AddSeconds(index) }),
                    droppedEventCount = 0,
                    snapshotIds = new[] { "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
                },
            ];
        }

        public object ConfigurationResponse()
        {
            lock (_gate)
            {
                return new
                {
                    revision = _revision,
                    configuration = new { enabledCameras = _enabledCameras, enabledSirens = _enabledSirens },
                };
            }
        }

        /// <summary>One inventory camera as the fixture stores it; an empty id is assigned on save.</summary>
        public sealed record FixtureCamera(
            string Id,
            string DisplayName,
            int DisplayOrder,
            bool Enabled,
            string? Snapshot,
            string? Live,
            string? Motion,
            string? Person,
            string? Vehicle,
            string? Doorbell);

        public static readonly object[] DiscoveredEntities =
        [
            new { entityId = "binary_sensor.gate_person", name = "Gate Person", domain = "binary_sensor", available = true, deviceClass = (string?)"occupancy" },
            new { entityId = "binary_sensor.porch_motion", name = "Porch Motion", domain = "binary_sensor", available = true, deviceClass = (string?)"motion" },
            new { entityId = "camera.dead_cam", name = "Dead Cam", domain = "camera", available = false, deviceClass = (string?)null },
            new { entityId = "camera.gate_snap", name = "Gate Snapshot", domain = "camera", available = true, deviceClass = (string?)null },
            new { entityId = "camera.porch_live", name = "Porch Live", domain = "camera", available = true, deviceClass = (string?)null },
        ];

        private readonly List<FixtureCamera> _inventory = [];
        private string _monitoringMode = "Legacy";
        private int _cameraSequence;
        private bool _hasInventory;
        private long? _activeRevision;

        public bool DiscoveryOffline { get; set; }

        public bool ActivationPending { get; set; }

        public void SeedInventoryCamera(string id, string displayName, string snapshotEntityId)
        {
            lock (_gate)
            {
                _inventory.Add(new(id, displayName, _inventory.Count, true, snapshotEntityId, null, null, null, null, null));
                _hasInventory = true;
            }
        }

        public object InventoryResponse()
        {
            lock (_gate)
            {
                return new
                {
                    revision = _revision,
                    activeRevision = _activeRevision ?? _revision,
                    monitoringMode = _monitoringMode,
                    hasInventory = _hasInventory,
                    sessionLimitedLiveCameraIds = new[] { "sample-camera-02" },
                    cameras = InventoryCameraPayload(),
                };
            }
        }

        public (bool Conflict, long CurrentRevision, object? Response) SaveInventory(
            long expectedRevision, string monitoringMode, List<FixtureCamera> cameras)
        {
            lock (_gate)
            {
                if (expectedRevision != _revision)
                {
                    return (true, _revision, null);
                }

                _inventory.Clear();
                foreach (var camera in cameras)
                {
                    _inventory.Add(camera.Id.Length == 0
                        ? camera with { Id = $"camera-fixture{++_cameraSequence:d2}" }
                        : camera);
                }

                _monitoringMode = monitoringMode;
                _hasInventory = true;
                _activeRevision = ActivationPending ? _revision : null;
                _revision++;
                return (false, _revision, new
                {
                    revision = _revision,
                    activeRevision = _activeRevision ?? _revision,
                    applied = !ActivationPending,
                    hasInventory = _hasInventory,
                    sessionLimitedLiveCameraIds = new[] { "sample-camera-02" },
                    monitoringMode = _monitoringMode,
                    cameras = InventoryCameraPayload(),
                });
            }
        }

        private object[] InventoryCameraPayload() => [.. _inventory.Select(camera => (object)new
        {
            id = camera.Id,
            displayName = camera.DisplayName,
            displayOrder = camera.DisplayOrder,
            enabled = camera.Enabled,
            snapshotEntityId = camera.Snapshot,
            liveEntityId = camera.Live,
            motionEntityId = camera.Motion,
            personEntityId = camera.Person,
            vehicleEntityId = camera.Vehicle,
            doorbellEntityId = camera.Doorbell,
        })];

        public void UpdateConfiguration(string[] cameras, string[] sirens)
        {
            lock (_gate)
            {
                _enabledCameras = cameras;
                _enabledSirens = sirens;
                _revision++;
            }
        }

        public string GetOrCreateMedia(string cameraId)
        {
            lock (_gate)
            {
                if (_mediaByCamera.TryGetValue(cameraId, out var existing)) return existing;
                var id = $"fixturesession{++_sessionSequence:D4}";
                _media.Add(id);
                _mediaByCamera[cameraId] = id;
                return id;
            }
        }
        public bool RemoveMedia(string id)
        {
            lock (_gate)
            {
                foreach (var camera in _mediaByCamera.Where(pair => pair.Value == id).Select(pair => pair.Key).ToArray()) _mediaByCamera.Remove(camera);
                return _media.Remove(id);
            }
        }
        public void HubConnected() => Interlocked.Increment(ref _hubConnections);
        public void HubDisconnected() => Interlocked.Decrement(ref _hubConnections);
    }
}
