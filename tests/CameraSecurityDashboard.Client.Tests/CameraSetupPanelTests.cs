using Bunit;
using CameraSecurityDashboard.Client.Features.Settings;
using CameraSecurityDashboard.Client.Features.Setup;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;
using Microsoft.AspNetCore.Components;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// The admin camera setup panel: truthful empty/loading/offline states, a guided add flow with validation next
/// to the fields, draft-preserving conflicts with explicit reload, dirty-switch guarding, honest Enabled and
/// event-role semantics, and activation only through an explicit confirmation that explains the replacement.
/// </summary>
public sealed class CameraSetupPanelTests
{
    private sealed class FakeSetupApi : IDashboardApi
    {
        public CameraInventoryState State { get; set; } = new(1, 1, "Legacy", false, []);

        public Func<EntityDiscoveryResult>? Discovery { get; set; }

        public Exception? SaveException { get; set; }

        /// <summary>When set, every save answers this result (with the server-named cameras substituted in).</summary>
        public InventorySaveResult? SaveResult { get; set; }

        public List<(long Revision, string Mode, IReadOnlyList<InventoryCameraView> Cameras)> Saves { get; } = [];

        public int InventoryReads { get; private set; }

        public Task<DashboardBootstrap> GetBootstrapAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(DashboardBootstrap.CreateFixture());

        public Task<IAsyncDisposable> ConnectLiveAsync(
            Func<DashboardLiveEvent, Task> onEvent, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IDashboardMediaLease> OpenMediaAsync(string cameraId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CameraInventoryState> GetCameraInventoryAsync(CancellationToken cancellationToken = default)
        {
            InventoryReads++;
            return Task.FromResult(State);
        }

        public Task<InventorySaveResult> SaveCameraInventoryAsync(
            long revision,
            string monitoringMode,
            IReadOnlyList<InventoryCameraView> cameras,
            CancellationToken cancellationToken = default)
        {
            if (SaveException is not null)
            {
                throw SaveException;
            }

            Saves.Add((revision, monitoringMode, cameras));
            var named = cameras.Select((camera, index) =>
                camera with { Id = camera.Id ?? $"camera-{index:d8}" }).ToArray();
            var result = SaveResult is { } scripted
                ? scripted with { Cameras = named }
                : new InventorySaveResult(revision + 1, revision + 1, true, monitoringMode, true, named)
                {
                    SessionLimitedLiveCameraIds = State.SessionLimitedLiveCameraIds,
                };
            State = new(result.Revision, result.ActiveRevision, result.MonitoringMode, result.HasInventory, result.Cameras)
            {
                SessionLimitedLiveCameraIds = result.SessionLimitedLiveCameraIds,
            };
            return Task.FromResult(result);
        }

        public Task<InventoryImportResult> ImportLegacyCamerasAsync(long revision, CancellationToken cancellationToken = default)
        {
            var imported = new[]
            {
                new InventoryCameraView("sample-camera-01", "Sample Camera 01", 0, true, "camera.sample_camera_01_snapshots",
                    "camera.sample_camera_01_fluent", "binary_sensor.sample_camera_01_motion", null, null, null),
            };
            State = new(revision + 1, revision + 1, "Legacy", true, imported);
            return Task.FromResult(new InventoryImportResult(revision + 1, true, imported));
        }

        public Task<EntityDiscoveryResult> DiscoverEntitiesAsync(
            string? role = null, string? search = null, CancellationToken cancellationToken = default) =>
            Discovery is null ? throw new DiscoveryUnavailableException() : Task.FromResult(Discovery());
    }

    private static InventoryCameraView Camera(string id, string name, int order, bool enabled = true) =>
        new(id, name, order, enabled, $"camera.{id.Replace('-', '_')}_snap", null, null, null, null, null);

    private static async Task<(BunitContext Context, IRenderedComponent<CameraSetupPanel> Panel, FakeSetupApi Api)>
        RenderAsync(FakeSetupApi? api = null, string mode = "live")
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        api ??= new FakeSetupApi();
        var panel = context.Render<CameraSetupPanel>(parameters => parameters
            .Add(component => component.Api, api)
            .Add(component => component.Mode, mode));
        await Task.Yield();
        panel.WaitForAssertion(() => Assert.Empty(panel.FindAll("[data-setup-loading]")));
        return (context, panel, api);
    }

    [Fact]
    public async Task EmptyLiveInventoryOffersImportAndGuidedAdd()
    {
        var (context, panel, _) = await RenderAsync();
        await using var _1 = context;

        Assert.NotNull(panel.Find("[data-setup-empty]"));
        Assert.NotNull(panel.Find("[data-setup-import]"));
        Assert.NotNull(panel.Find("[data-setup-add]"));
        Assert.Contains("REV 1", panel.Find("[data-setup-revision]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuidedAddValidatesTheDisplaySourceNextToTheFieldBeforeAnySave()
    {
        var (context, panel, api) = await RenderAsync();
        await using var _1 = context;

        panel.Find("[data-setup-add]").Click();
        panel.Find("[data-setup-name]").Change("Porch");
        panel.Find("[data-setup-save]").Click();

        Assert.Contains("snapshot or a live", panel.Find("[data-setup-error-source]").TextContent, StringComparison.Ordinal);
        Assert.Empty(api.Saves);

        panel.Find("[data-setup-snapshot]").Change("camera.porch_snap");
        panel.Find("[data-setup-save]").Click();
        panel.WaitForAssertion(() =>
        {
            var save = Assert.Single(api.Saves);
            Assert.Equal(1, save.Revision);
            Assert.Equal("Legacy", save.Mode);
            var camera = Assert.Single(save.Cameras);
            Assert.Null(camera.Id);
            Assert.Equal("Porch", camera.DisplayName);
            Assert.Equal("camera.porch_snap", camera.SnapshotEntityId);
            Assert.Contains("REV 2", panel.Find("[data-setup-revision]").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MalformedEntityReferencesAreFieldErrors()
    {
        var (context, panel, api) = await RenderAsync();
        await using var _1 = context;

        panel.Find("[data-setup-add]").Click();
        panel.Find("[data-setup-name]").Change("Porch");
        panel.Find("[data-setup-snapshot]").Change("light.porch");
        panel.Find("[data-setup-save]").Click();

        Assert.Contains("camera.", panel.Find("[data-setup-error-snapshot]").TextContent, StringComparison.Ordinal);
        Assert.Empty(api.Saves);
    }

    [Fact]
    public async Task SwitchingCamerasWithUnsavedEditsAsksBeforeDiscarding()
    {
        var api = new FakeSetupApi
        {
            State = new(3, 3, "Legacy", true, [Camera("porch", "Porch", 0), Camera("gate", "Gate", 1)]),
        };
        var (context, panel, _) = await RenderAsync(api);
        await using var _1 = context;

        panel.Find("[data-setup-camera='porch']").Click();
        panel.Find("[data-setup-name]").Change("Porch Renamed");
        panel.Find("[data-setup-camera='gate']").Click();

        Assert.NotNull(panel.Find("[data-setup-dirty]"));
        Assert.Equal("Porch Renamed", panel.Find("[data-setup-name]").GetAttribute("value"));

        panel.Find("[data-setup-dirty-stay]").Click();
        Assert.Empty(panel.FindAll("[data-setup-dirty]"));
        Assert.Equal("Porch Renamed", panel.Find("[data-setup-name]").GetAttribute("value"));

        panel.Find("[data-setup-camera='gate']").Click();
        panel.Find("[data-setup-dirty-discard]").Click();
        Assert.Equal("Gate", panel.Find("[data-setup-name]").GetAttribute("value"));
    }

    [Fact]
    public async Task StaleRevisionConflictKeepsTheDraftAndReloadsOnlyExplicitly()
    {
        var api = new FakeSetupApi
        {
            State = new(3, 3, "Legacy", true, [Camera("porch", "Porch", 0)]),
            SaveException = new ConfigurationRevisionConflictException(),
        };
        var (context, panel, _) = await RenderAsync(api);
        await using var _1 = context;

        panel.Find("[data-setup-camera='porch']").Click();
        panel.Find("[data-setup-name]").Change("Porch Renamed");
        panel.Find("[data-setup-save]").Click();

        panel.WaitForAssertion(() =>
        {
            Assert.Contains("newer", panel.Find("[data-setup-conflict]").TextContent, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Porch Renamed", panel.Find("[data-setup-name]").GetAttribute("value"));
        });

        api.SaveException = null;
        api.State = new(4, 4, "Legacy", true, [Camera("porch", "Porch Updated Elsewhere", 0)]);
        panel.Find("[data-setup-reload]").Click();
        panel.WaitForAssertion(() =>
        {
            Assert.Empty(panel.FindAll("[data-setup-conflict]"));
            Assert.Contains("REV 4", panel.Find("[data-setup-revision]").TextContent, StringComparison.Ordinal);
            Assert.Contains("Porch Updated Elsewhere", panel.Find("[data-setup-list]").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task OfflineDiscoveryIsTruthfulAndManualEntriesStayMarkedUnvalidated()
    {
        var (context, panel, api) = await RenderAsync();
        await using var _1 = context;

        panel.Find("[data-setup-add]").Click();
        panel.Find("[data-setup-discover]").Click();
        panel.WaitForAssertion(() => Assert.Contains("Home Assistant unavailable; discovery not refreshed",
            panel.Find("[data-setup-offline]").TextContent, StringComparison.Ordinal));

        panel.Find("[data-setup-name]").Change("Porch");
        panel.Find("[data-setup-snapshot]").Change("camera.unknown_entity");
        Assert.Contains("not found in the last discovery refresh",
            panel.Find("[data-setup-unvalidated-snapshot]").TextContent, StringComparison.Ordinal);

        panel.Find("[data-setup-save]").Click();
        panel.WaitForAssertion(() => Assert.Single(api.Saves));
    }

    [Fact]
    public async Task DiscoveryPopulatesRoleFilteredSuggestions()
    {
        var api = new FakeSetupApi
        {
            Discovery = () => new EntityDiscoveryResult(
            [
                new("camera.porch_live", "Porch Live", "camera", true, null),
                new("binary_sensor.porch_motion", "Porch Motion", "binary_sensor", true, "motion"),
            ], false),
        };
        var (context, panel, _) = await RenderAsync(api);
        await using var _1 = context;

        panel.Find("[data-setup-add]").Click();
        panel.Find("[data-setup-discover]").Click();
        panel.WaitForAssertion(() =>
        {
            Assert.Contains("camera.porch_live", panel.Find("#setup-cameras-options").InnerHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("binary_sensor.porch_motion",
                panel.Find("#setup-cameras-options").InnerHtml, StringComparison.Ordinal);
            Assert.Contains("binary_sensor.porch_motion", panel.Find("#setup-sensors-options").InnerHtml, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task ActivationNeedsAnExplicitConfirmationThatExplainsTheReplacement()
    {
        var api = new FakeSetupApi
        {
            State = new(3, 3, "Legacy", true, [Camera("porch", "Porch", 0)]),
        };
        var (context, panel, _) = await RenderAsync(api);
        await using var _1 = context;

        panel.Find("[data-setup-activate]").Click();
        var dialog = panel.Find("[data-setup-activate-confirm]");
        Assert.Contains("replace", dialog.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("siren", dialog.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unchanged", dialog.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(api.Saves);

        panel.Find("[data-setup-activate-confirm-button]").Click();
        panel.WaitForAssertion(() =>
        {
            var save = Assert.Single(api.Saves);
            Assert.Equal("Inventory", save.Mode);
        });
    }

    [Fact]
    public async Task SetupModeActivationExplainsTheRequiredRestart()
    {
        var api = new FakeSetupApi { State = new(0, 0, "Legacy", false, []) };
        var (context, panel, _) = await RenderAsync(api, mode: "setup");
        await using var _1 = context;

        panel.Find("[data-setup-add]").Click();
        panel.Find("[data-setup-name]").Change("Porch");
        panel.Find("[data-setup-snapshot]").Change("camera.porch_snap");
        panel.Find("[data-setup-activate]").Click();
        panel.Find("[data-setup-activate-confirm-button]").Click();

        panel.WaitForAssertion(() => Assert.Contains("Restart",
            panel.Find("[data-setup-restart-note]").TextContent, StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnabledAndEventSemanticsAreLabelledHonestly()
    {
        var api = new FakeSetupApi
        {
            State = new(3, 3, "Legacy", true, [Camera("porch", "Porch", 0)]),
        };
        var (context, panel, _) = await RenderAsync(api);
        await using var _1 = context;

        panel.Find("[data-setup-camera='porch']").Click();
        Assert.Contains("does not revoke", panel.Find("[data-setup-enablement-note]").TextContent, StringComparison.Ordinal);
        Assert.Contains("event ingestion", panel.Find("[data-setup-events-note]").TextContent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    public async Task ListRendersEveryConfiguredCameraWithoutHiddenCeilings(int count)
    {
        var cameras = Enumerable.Range(0, count)
            .Select(index => Camera($"camera-{index:d2}", $"Camera {index:d2}", index, enabled: index % 3 != 0))
            .ToArray();
        var api = new FakeSetupApi { State = new(2, 2, "Legacy", count > 0, cameras) };
        var (context, panel, _) = await RenderAsync(api);
        await using var _1 = context;

        if (count == 0)
        {
            Assert.NotNull(panel.Find("[data-setup-empty]"));
        }
        else
        {
            Assert.Equal(count, panel.FindAll("[data-setup-camera]").Count);
        }
    }

    [Fact]
    public async Task PendingActivationRendersSavedAndActiveRevisionsAndNeverClaimsActive()
    {
        var api = new FakeSetupApi
        {
            State = new(3, 3, "Inventory", true, [Camera("porch", "Porch", 0)]),
            SaveResult = new InventorySaveResult(4, 3, false, "Inventory", true, []),
        };
        var (context, panel, _) = await RenderAsync(api);
        await using var _1 = context;

        // Saved and active agree, so no divergence status is shown.
        Assert.Empty(panel.FindAll("[data-setup-active-revision]"));

        panel.Find("[data-setup-save]").Click();
        panel.WaitForAssertion(() =>
        {
            var divergence = panel.Find("[data-setup-active-revision]");
            Assert.Contains("Saved rev 4", divergence.TextContent, StringComparison.Ordinal);
            Assert.Contains("active rev 3", divergence.TextContent, StringComparison.Ordinal);
            Assert.Equal("status", divergence.GetAttribute("role"));
            var status = panel.Find("[data-setup-status]").TextContent;
            Assert.Contains("pending", status, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("saved and active", status, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task ExplicitEmptyInventorySaveUsesTheServersPresenceAnswer()
    {
        var api = new FakeSetupApi
        {
            State = new(3, 3, "Inventory", true, [Camera("porch", "Porch", 0)]),
            SaveResult = new InventorySaveResult(4, 4, true, "Inventory", true, []),
        };
        var (context, panel, _) = await RenderAsync(api);
        await using var _1 = context;

        panel.Find("[data-setup-camera='porch']").Click();
        panel.Find("[data-setup-remove]").Click();
        panel.Find("[data-setup-save]").Click();

        // The server says the explicitly saved empty inventory is present, so the panel never falls back to
        // offering the import path as if no inventory existed.
        panel.WaitForAssertion(() =>
        {
            Assert.Contains("REV 4", panel.Find("[data-setup-revision]").TextContent, StringComparison.Ordinal);
            Assert.Empty(panel.FindAll("[data-setup-import]"));
            Assert.Contains("then save.", panel.Find("[data-setup-empty]").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task SetupModeExplainsBrowserOnlyDraftsAndOffersActivationInsteadOfSave()
    {
        var api = new FakeSetupApi { State = new(0, 0, "Legacy", false, []) };
        var (context, panel, _) = await RenderAsync(api, mode: "setup");
        await using var _1 = context;

        // No Save control pretends to persist a draft; the explanation and the explicit activation remain.
        Assert.Empty(panel.FindAll("[data-setup-save]"));
        Assert.Contains("browser", panel.Find("[data-setup-draft-note]").TextContent, StringComparison.Ordinal);
        Assert.NotNull(panel.Find("[data-setup-activate]"));
        Assert.Contains("activate", panel.Find("[data-setup-empty]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ActivationDialogNamesOnlyApplicableSessionLimitedLiveLosses()
    {
        var ring = new InventoryCameraView("sample-camera-02", "Sample Camera 02", 0, true, "camera.ring_snap", null, null, null, null, null);
        var sixth = new InventoryCameraView("sample-camera-06", "Sample Camera 06", 1, true, "camera.sample_camera_06_snap", "camera.sample_camera_06_live", null, null, null, null);
        var first = new InventoryCameraView("sample-camera-01", "Sample Camera 01", 2, true, "camera.sample_01_snap", null, null, null, null, null);
        var api = new FakeSetupApi
        {
            State = new(2, 2, "Legacy", true, [ring, sixth, first])
            {
                SessionLimitedLiveCameraIds = ["sample-camera-02", "sample-camera-06"],
            },
        };
        var (context, panel, _) = await RenderAsync(api);
        await using var _1 = context;

        panel.Find("[data-setup-activate]").Click();
        var loss = panel.Find("[data-setup-live-loss]").TextContent;
        Assert.Contains("Sample Camera 02", loss, StringComparison.Ordinal);
        // A camera the admin bound a live entity to, and a camera that was never session-limited, are not losses.
        Assert.DoesNotContain("Sample Camera 06", loss, StringComparison.Ordinal);
        Assert.DoesNotContain("Sample Camera 01", loss, StringComparison.Ordinal);
        panel.Find("[data-setup-activate-cancel]").Click();

        // Binding a live entity to the remaining session-limited camera clears the warning entirely.
        panel.Find("[data-setup-camera='sample-camera-02']").Click();
        panel.Find("[data-setup-live]").Change("camera.ring_live");
        panel.Find("[data-setup-activate]").Click();
        Assert.Empty(panel.FindAll("[data-setup-live-loss]"));
    }

    [Fact]
    public async Task SettingsViewReplacesLegacyCameraCheckboxesOnceInventoryOwnsEnablement()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var preferences = InstallationPreferences.CreateDefault("fixture");
        var view = context.Render<SettingsView>(parameters => parameters
            .Add(component => component.Preferences, preferences)
            .Add(component => component.Cameras, CameraCatalog.Default)
            .Add(component => component.Capabilities, DashboardCapabilities.Administrator)
            .Add(component => component.GlobalConfiguration, new GlobalConfiguration(5, ["sample-camera-01"], ["sample-camera-04"]))
            .Add(component => component.InventoryModeActive, true)
            .Add(component => component.CameraManagement, (RenderFragment)(builder =>
                builder.AddMarkupContent(0, "<p data-fixture-manager>manager</p>"))));

        Assert.DoesNotContain(view.FindAll("fieldset input[type=checkbox]"), input =>
            input.Parent?.TextContent.Contains("enabled", StringComparison.Ordinal) is true &&
            input.Parent?.TextContent.Contains("Siren", StringComparison.Ordinal) is false);
        Assert.Contains("camera editor", view.Find("[data-inventory-note]").TextContent, StringComparison.Ordinal);
        Assert.Contains(view.FindAll("label"), label =>
            label.TextContent.Contains("Siren", StringComparison.Ordinal));
        Assert.NotNull(view.Find("[data-fixture-manager]"));
    }
}
