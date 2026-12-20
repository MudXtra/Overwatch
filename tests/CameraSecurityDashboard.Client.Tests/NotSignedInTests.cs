using System.Net;
using Bunit;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// A 401 from the API means the Supervisor header chain was missing: the page was not opened from the Home Assistant
/// sidebar. The client says so plainly. There is no login redirect any more.
/// </summary>
public sealed class NotSignedInTests
{
    private const string Message = "Open this panel from the Home Assistant sidebar";

    public static TheoryData<string> Bases => DocumentBases.All;

    [Fact]
    public async Task UnauthorizedBootstrapMovesToNotSignedInWithoutLiveConnectionOrMedia()
    {
        var api = new ScriptedDashboardApi(() => throw Status(HttpStatusCode.Unauthorized));
        await using var state = new DashboardClientState(api, new InMemoryPreferenceStore());

        await state.InitializeAsync();

        Assert.Equal(ClientConnectionState.NotSignedIn, state.ConnectionState);
        Assert.Null(state.Bootstrap);
        Assert.Equal(1, api.BootstrapCalls);
        Assert.Equal(0, api.LiveConnections);
        Assert.Equal(0, api.MediaOpens);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(null)]
    public async Task OtherFailuresKeepTheExistingOfflineState(HttpStatusCode? status)
    {
        var api = new ScriptedDashboardApi(() => throw new HttpRequestException("failed", null, status));
        await using var state = new DashboardClientState(api, new InMemoryPreferenceStore());

        await state.InitializeAsync();

        Assert.Equal(ClientConnectionState.Offline, state.ConnectionState);
    }

    [Fact]
    public async Task RetryAfterOpeningThePanelFromTheSidebarRecovers()
    {
        var signedIn = false;
        var api = new ScriptedDashboardApi(() => signedIn
            ? DashboardBootstrap.CreateFixture()
            : throw Status(HttpStatusCode.Unauthorized));
        await using var state = new DashboardClientState(api, new InMemoryPreferenceStore());
        await state.InitializeAsync();
        Assert.Equal(ClientConnectionState.NotSignedIn, state.ConnectionState);

        signedIn = true;
        await state.InitializeAsync();

        Assert.Equal(ClientConnectionState.Online, state.ConnectionState);
        Assert.NotNull(state.Bootstrap);
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task HomeShowsThePlainSidebarStateAndNeverNavigates(string baseAddress)
    {
        await using var context = Context(baseAddress, baseAddress, out var navigation);

        var cut = context.Render<Pages.Home>();

        cut.WaitForAssertion(() => Assert.Contains(Message, cut.Find("[data-not-signed-in]").TextContent, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll("[data-main-camera]"));
        Assert.Empty(navigation.Navigations);
        Assert.Equal(baseAddress, navigation.Uri);
        Assert.DoesNotContain(context.JSInterop.Invocations, invocation =>
            invocation.Identifier.Contains("Login", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task SettingsShowsThePlainSidebarStateAndNeverNavigates(string baseAddress)
    {
        await using var context = Context(baseAddress, baseAddress + "settings", out var navigation);

        var cut = context.Render<Pages.Settings>();

        cut.WaitForAssertion(() => Assert.Contains(Message, cut.Find("[data-not-signed-in]").TextContent, StringComparison.Ordinal));
        Assert.Empty(navigation.Navigations);
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task HistoryShowsThePlainSidebarStateAndNeverNavigates(string baseAddress)
    {
        await using var context = Context(baseAddress, baseAddress + "history", out var navigation);

        var cut = context.Render<Pages.History>();

        cut.WaitForAssertion(() => Assert.Contains(Message, cut.Find("[data-not-signed-in]").TextContent, StringComparison.Ordinal));
        Assert.Empty(navigation.Navigations);
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task ReturningFromANotificationIncidentNavigatesWithinTheDocumentBase(string baseAddress)
    {
        var incidentId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var bootstrap = DashboardBootstrap.CreateFixture(sequence: 10) with
        {
            RecentIncidents =
            [
                new IncidentSummary(incidentId, DateTimeOffset.UnixEpoch, null, "Doorbell", ["sample-camera-02", "sample-camera-01"], 2,
                    Events: [new("sample-camera-02", "Doorbell", DateTimeOffset.UnixEpoch)]),
            ],
        };
        var store = new InMemoryPreferenceStore();
        await store.SaveAsync(InstallationPreferences.CreateDefault("app-a") with { PinnedCameraId = "sample-camera-05" });
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        BrowserIsOnline(context);
        var navigation = new RecordingNavigationManager(baseAddress, $"{baseAddress}?incident={incidentId:D}");
        context.Services.AddSingleton<NavigationManager>(navigation);
        var api = new ScriptedDashboardApi(() => bootstrap);
        context.Services.AddSingleton<IDashboardApi>(api);
        context.Services.AddSingleton<DemoSetupApi>();
        context.Services.AddSingleton(new DashboardClientState(api, store, TimeProvider.System, context.JSInterop.JSRuntime));
        var cut = context.Render<Pages.Home>();
        cut.WaitForElement("[data-return-to-pin]");

        await cut.Find("[data-return-to-pin]").ClickAsync(new MouseEventArgs());

        Assert.Equal(new Uri(baseAddress), Assert.Single(navigation.Navigations));
    }

    private static BunitContext Context(string baseAddress, string currentUri, out RecordingNavigationManager navigation)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        BrowserIsOnline(context);
        navigation = new RecordingNavigationManager(baseAddress, currentUri);
        context.Services.AddSingleton<NavigationManager>(navigation);
        var js = context.JSInterop.JSRuntime;
        var http = new HttpClient(new DashboardSecurityHandler(
            js, new StubHttpHandler(_ => new(HttpStatusCode.Unauthorized)), new Uri(baseAddress)))
        {
            BaseAddress = new Uri(baseAddress),
        };
        var api = new HttpDashboardApi(http, js);
        context.Services.AddSingleton<IDashboardApi>(api);
        context.Services.AddSingleton<DemoSetupApi>();
        context.Services.AddSingleton<IInstallationPreferenceStore>(new InMemoryPreferenceStore());
        context.Services.AddSingleton(new DashboardClientState(api, new InMemoryPreferenceStore(), TimeProvider.System, js));
        return context;
    }

    // Loose JS interop answers false for navigator.onLine, which would (rightly) force the Offline state.
    private static void BrowserIsOnline(BunitContext context) =>
        context.JSInterop.Setup<bool>("watchfloorConnectivity.start", _ => true).SetResult(true);

    private static HttpRequestException Status(HttpStatusCode status) =>
        new($"Response status code does not indicate success: {(int)status} ({status}).", null, status);
}
