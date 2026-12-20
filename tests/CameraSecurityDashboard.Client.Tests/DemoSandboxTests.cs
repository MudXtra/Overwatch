using Bunit;
using CameraSecurityDashboard.Client.Pages;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>The in-browser demo: sample cameras, incidents and discovery that never reach the server or Home Assistant.</summary>
public sealed class DemoSandboxTests
{
    private static readonly CameraDescriptor[] Sample =
    [
        new("demo-entrance", "Demo Entrance", CameraProvider.Demo, false, true),
        new("demo-camera-02", "Demo Camera 02", CameraProvider.Demo, false, true),
    ];

    [Fact]
    public async Task SandboxCameraEditsStayInMemoryAndFollowTheRevisionRules()
    {
        var api = new DemoSetupApi();
        api.EnsureSeeded(Sample);
        var state = await api.GetCameraInventoryAsync();
        Assert.Equal(2, state.Cameras.Count);

        var added = state.Cameras[0] with { Id = null, DisplayName = "Demo Porch" };
        var saved = await api.SaveCameraInventoryAsync(state.Revision, "Inventory", [.. state.Cameras, added]);
        Assert.Equal(3, saved.Cameras.Count);
        Assert.All(saved.Cameras, camera => Assert.False(string.IsNullOrEmpty(camera.Id)));
        Assert.True(saved.Revision > state.Revision);

        await Assert.ThrowsAsync<ConfigurationRevisionConflictException>(() =>
            api.SaveCameraInventoryAsync(state.Revision, "Inventory", [.. state.Cameras]));

        // A re-seed keeps the user's edits; a fresh instance (a reload) starts from the samples again.
        api.EnsureSeeded(Sample);
        Assert.Equal(3, (await api.GetCameraInventoryAsync()).Cameras.Count);
        var fresh = new DemoSetupApi();
        fresh.EnsureSeeded(Sample);
        Assert.Equal(2, (await fresh.GetCameraInventoryAsync()).Cameras.Count);
    }

    [Fact]
    public async Task SandboxDiscoveryOnlyReturnsSampleEntities()
    {
        var result = await new DemoSetupApi().DiscoverEntitiesAsync("motion", "entrance");

        Assert.NotEmpty(result.Entities);
        Assert.All(result.Entities, entity =>
        {
            Assert.StartsWith("binary_sensor.demo_", entity.EntityId, StringComparison.Ordinal);
            Assert.Contains("entrance", entity.EntityId, StringComparison.Ordinal);
        });
        var cameras = await new DemoSetupApi().DiscoverEntitiesAsync("snapshot");
        Assert.All(cameras.Entities, entity => Assert.StartsWith("camera.demo_", entity.EntityId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SandboxNeverCallsTheServerForAnythingElse()
    {
        var api = new DemoSetupApi();
        await Assert.ThrowsAsync<NotSupportedException>(() => api.GetBootstrapAsync());
        await Assert.ThrowsAsync<NotSupportedException>(() => api.OpenMediaAsync("demo-entrance"));
        await Assert.ThrowsAsync<NotSupportedException>(() => api.ImportLegacyCamerasAsync(1));
    }

    [Fact]
    public void SampleIncidentsAreInventedForTheSampleCamerasOnly()
    {
        var incidents = DemoIncidents.Build(DateTimeOffset.UtcNow, Sample);

        Assert.NotEmpty(incidents);
        Assert.All(incidents, incident => Assert.All(incident.CameraIds, id => Assert.Contains(Sample, camera => camera.Id == id)));
        Assert.Empty(DemoIncidents.Build(DateTimeOffset.UtcNow, []));
    }

    [Fact]
    public async Task DemoPageShowsSampleTabsAndNeverTouchesTheServerApi()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var server = new ScriptedDashboardApi(() => DashboardBootstrap.CreateFixture());
        await using var state = new DashboardClientState(
            server, new InMemoryPreferenceStore(), TimeProvider.System, context.JSInterop.JSRuntime);
        context.Services.AddSingleton(state);
        context.Services.AddSingleton<IDashboardApi>(server);
        context.Services.AddSingleton<DemoSetupApi>();

        await state.InitializeAsync();
        var opensBefore = server.MediaOpens;
        var cut = context.Render<Demo>();

        cut.WaitForAssertion(() => Assert.Contains("Demo Entrance", cut.Find("[data-demo-monitor]").TextContent, StringComparison.Ordinal));
        cut.Find("[data-demo-tab='history']").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-history-incident]")));
        Assert.Empty(cut.FindAll("[data-incident-snapshot]"));
        cut.Find("[data-demo-tab='cameras']").Click();
        cut.WaitForAssertion(() => Assert.Contains("Demo Entrance", cut.Markup, StringComparison.Ordinal));
        Assert.Equal(opensBefore, server.MediaOpens);
    }
}
