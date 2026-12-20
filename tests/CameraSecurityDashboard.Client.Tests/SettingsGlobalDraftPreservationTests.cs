using Bunit;
using CameraSecurityDashboard.Client.Pages;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;
using Microsoft.Extensions.DependencyInjection;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// R1 pass 3 correction 1: the real Settings page (not an isolated panel) must preserve unsaved Global edits
/// across a camera inventory mutation. A dirty siren toggle survives the inventory save, is marked stale against
/// the newer revision, and is resolved only by the admin's explicit choice — save against the newer revision or
/// discard and reload. The page header renders the server's current global revision, not the stale draft's.
/// </summary>
public sealed class SettingsGlobalDraftPreservationTests
{
    private sealed class NullPreferenceStore : IInstallationPreferenceStore
    {
        public ValueTask<InstallationPreferences?> LoadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<InstallationPreferences?>(null);

        public ValueTask SaveAsync(InstallationPreferences preferences, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    /// <summary>
    /// One durable row behind both surfaces, as on the real server: an inventory save advances the same
    /// revision the global configuration reads, without touching the enable lists or sirens.
    /// </summary>
    private sealed class SharedRevisionApi : IDashboardApi
    {
        public long Revision { get; set; } = 3;

        public string[] EnabledCameras { get; set; } = ["sample-camera-01"];

        public string[] EnabledSirens { get; set; } = ["sample-camera-04"];

        public List<GlobalConfiguration> GlobalSaves { get; } = [];

        /// <summary>
        /// Enforces the server's legacy write contract once inventory mode is active: the inventory owns camera
        /// enablement, so a legacy candidate whose camera list differs from the effective set is refused with
        /// the 409 the HTTP client maps to a conflict.
        /// </summary>
        public bool EnforceInventoryWriteContract { get; set; }

        public List<GlobalConfiguration> RefusedByContract { get; } = [];

        public CameraInventoryState Inventory { get; set; } = new(3, 3, "Legacy", false, []);

        public Task<DashboardBootstrap> GetBootstrapAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(DashboardBootstrap.CreateFixture());

        public Task<IAsyncDisposable> ConnectLiveAsync(
            Func<DashboardLiveEvent, Task> onEvent, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("fixture: no live channel");

        public Task<IDashboardMediaLease> OpenMediaAsync(string cameraId, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("fixture: no media");

        public Task<GlobalConfiguration> GetConfigurationAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GlobalConfiguration(Revision, [.. EnabledCameras], [.. EnabledSirens]));

        public Task<GlobalConfiguration> UpdateConfigurationAsync(
            GlobalConfiguration configuration, CancellationToken cancellationToken = default)
        {
            if (configuration.Revision != Revision)
            {
                throw new ConfigurationRevisionConflictException();
            }

            if (EnforceInventoryWriteContract && Inventory.InventoryModeActive &&
                !configuration.EnabledCameras.OrderBy(id => id, StringComparer.Ordinal)
                    .SequenceEqual(EnabledCameras.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
            {
                RefusedByContract.Add(configuration);
                throw new ConfigurationRevisionConflictException();
            }

            GlobalSaves.Add(configuration);
            EnabledCameras = [.. configuration.EnabledCameras];
            EnabledSirens = [.. configuration.EnabledSirens];
            Revision++;
            return GetConfigurationAsync(cancellationToken);
        }

        public Task<CameraInventoryState> GetCameraInventoryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Inventory with { Revision = Revision, ActiveRevision = Revision });

        public Task<InventorySaveResult> SaveCameraInventoryAsync(
            long revision,
            string monitoringMode,
            IReadOnlyList<InventoryCameraView> cameras,
            CancellationToken cancellationToken = default)
        {
            if (revision != Revision)
            {
                throw new ConfigurationRevisionConflictException();
            }

            Revision++;
            var named = cameras.Select((camera, index) =>
                camera with { Id = camera.Id ?? $"camera-{index:d8}" }).ToArray();
            Inventory = new(Revision, Revision, monitoringMode, true, named);
            if (EnforceInventoryWriteContract && Inventory.InventoryModeActive)
            {
                // Inventory owns enablement: the effective enabled set follows the saved cameras.
                EnabledCameras = [.. named.Where(camera => camera.Enabled).Select(camera => camera.Id!)];
            }

            return Task.FromResult(new InventorySaveResult(Revision, Revision, true, monitoringMode, true, named));
        }

        public Task<EntityDiscoveryResult> DiscoverEntitiesAsync(
            string? role = null, string? search = null, CancellationToken cancellationToken = default) =>
            throw new DiscoveryUnavailableException();
    }

    private static async Task<(BunitContext Context, IRenderedComponent<Settings> Page, SharedRevisionApi Api)> RenderAsync()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new SharedRevisionApi();
        context.Services.AddSingleton<IDashboardApi>(api);
        context.Services.AddSingleton<DemoSetupApi>();
        context.Services.AddSingleton(new DashboardClientState(api, new NullPreferenceStore()));
        var page = context.Render<Settings>();
        await Task.Yield();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-global-save]")));
        return (context, page, api);
    }

    private static AngleSharp.Dom.IElement SirenCheckbox(IRenderedComponent<Settings> page, string name) =>
        page.FindAll("label").Single(label =>
            label.TextContent.Contains(name, StringComparison.Ordinal)).QuerySelector("input")!;

    private static void SaveCameraDraft(IRenderedComponent<Settings> page, string name)
    {
        page.Find("[data-setup-add]").Click();
        page.Find("[data-setup-name]").Change(name);
        page.Find("[data-setup-snapshot]").Change("camera.porch_snap");
        page.Find("[data-setup-save]").Click();
    }

    [Fact]
    public async Task UnsavedSirenToggleSurvivesTheInventorySaveAndSavesOnlyExplicitly()
    {
        var (context, page, api) = await RenderAsync();
        await using var _1 = context;

        // An unsaved Global edit: enable the second siren. Nothing is saved yet.
        SirenCheckbox(page, "Sample Camera 08 Siren").Change(true);
        Assert.True(SirenCheckbox(page, "Sample Camera 08 Siren").HasAttribute("checked"));
        Assert.Empty(api.GlobalSaves);

        // The admin saves a camera draft in the embedded real setup panel; the shared revision advances 3 -> 4.
        SaveCameraDraft(page, "Porch");
        page.WaitForAssertion(() =>
        {
            // The dirty siren toggle is retained — never silently replaced by the fresh baseline.
            Assert.True(SirenCheckbox(page, "Sample Camera 08 Siren").HasAttribute("checked"));
            // The retained draft is marked stale with the explicit choices, and the header shows the server's
            // current revision from the re-read baseline, not the stale draft's anchor.
            Assert.NotEmpty(page.FindAll("[data-global-stale]"));
            Assert.Contains("GLOBAL REV 4", page.Find(".section-heading .telemetry").TextContent, StringComparison.Ordinal);
        });
        Assert.Empty(api.GlobalSaves);

        // Explicit resolution: save the retained edits against the newer revision.
        page.Find("[data-global-stale-save]").Click();
        page.WaitForAssertion(() =>
        {
            var saved = Assert.Single(api.GlobalSaves);
            Assert.Equal(4, saved.Revision);
            Assert.Contains("sample-camera-08", saved.EnabledSirens, StringComparer.Ordinal);
            Assert.Contains("sample-camera-04", saved.EnabledSirens, StringComparer.Ordinal);
            Assert.Empty(page.FindAll("[data-global-stale]"));
            Assert.True(SirenCheckbox(page, "Sample Camera 08 Siren").HasAttribute("checked"));
            Assert.Contains("GLOBAL REV 5", page.Find(".section-heading .telemetry").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task StaleDraftReloadDiscardsTheEditsOnlyThroughTheExplicitChoice()
    {
        var (context, page, api) = await RenderAsync();
        await using var _1 = context;

        SirenCheckbox(page, "Sample Camera 08 Siren").Change(true);
        SaveCameraDraft(page, "Porch");
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-global-stale]")));
        Assert.True(SirenCheckbox(page, "Sample Camera 08 Siren").HasAttribute("checked"));

        page.Find("[data-global-stale-reload]").Click();
        page.WaitForAssertion(() =>
        {
            Assert.Empty(page.FindAll("[data-global-stale]"));
            // The explicit reload adopted the server state, which never held the toggle.
            Assert.False(SirenCheckbox(page, "Sample Camera 08 Siren").HasAttribute("checked"));
        });
        Assert.Empty(api.GlobalSaves);
    }

    [Fact]
    public async Task CleanGlobalBaselineRefreshesWithoutAStaleBanner()
    {
        var (context, page, _) = await RenderAsync();
        await using var _1 = context;

        SaveCameraDraft(page, "Porch");
        page.WaitForAssertion(() =>
        {
            Assert.Empty(page.FindAll("[data-global-stale]"));
            Assert.Contains("GLOBAL REV 4", page.Find(".section-heading .telemetry").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task InventoryModeStaleSirenSaveAdoptsTheInventoryOwnedCameraSetAndSucceedsOnce()
    {
        var context = new BunitContext();
        await using var _1 = context;
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new SharedRevisionApi
        {
            EnforceInventoryWriteContract = true,
            Inventory = new(3, 3, "Inventory", true,
            [
                new InventoryCameraView("sample-camera-01", "Sample Camera 01", 0, true, "camera.sample_camera_01_snap", null, null, null, null, null),
            ]),
        };
        context.Services.AddSingleton<IDashboardApi>(api);
        context.Services.AddSingleton<DemoSetupApi>();
        context.Services.AddSingleton(new DashboardClientState(api, new NullPreferenceStore()));
        var page = context.Render<Settings>();
        await Task.Yield();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-global-save]")));

        // Probe flow: toggle the Sample Camera 08 siren, add an enabled Porch camera, Save cameras, Save my edits.
        SirenCheckbox(page, "Sample Camera 08 Siren").Change(true);
        SaveCameraDraft(page, "Porch");
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-global-stale]")));
        Assert.Empty(api.GlobalSaves);

        page.Find("[data-global-stale-save]").Click();
        page.WaitForAssertion(() =>
        {
            var saved = Assert.Single(api.GlobalSaves);
            Assert.Contains("sample-camera-08", saved.EnabledSirens, StringComparer.Ordinal);
            Assert.Equal(api.EnabledCameras.OrderBy(id => id), saved.EnabledCameras.OrderBy(id => id));
            Assert.Empty(page.FindAll("[data-global-stale]"));
            Assert.True(SirenCheckbox(page, "Sample Camera 08 Siren").HasAttribute("checked"));
        });
        Assert.Empty(api.RefusedByContract);
        Assert.Equal(2, api.EnabledCameras.Length);
    }
}
