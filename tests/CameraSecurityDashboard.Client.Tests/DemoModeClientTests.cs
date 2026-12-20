using Bunit;
using CameraSecurityDashboard.Client.Layout;
using CameraSecurityDashboard.Client.Pages;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// The demo banner and setup state: everyone sees the banner in demo, only administrators get the exit control,
/// the exit asks for an inline confirmation before calling the server, and a setup-mode bootstrap replaces the
/// monitor with truthful guidance instead of sample content.
/// </summary>
public sealed class DemoModeClientTests
{
    private static readonly RenderFragment Body = builder => builder.AddMarkupContent(0, "<p data-body>page</p>");

    private static DashboardBootstrap DemoBootstrap(bool administrator = true) =>
        DashboardBootstrap.CreateFixture() with
        {
            Mode = "demo",
            Identity = administrator ? new("administrator-1", "administrator") : new("user-1", "user"),
        };

    [Fact]
    public async Task DemoBannerShowsWithExitControlForAdministrators()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        await using var state = new DashboardClientState(
            new ScriptedDashboardApi(() => DemoBootstrap()), new InMemoryPreferenceStore(), TimeProvider.System, context.JSInterop.JSRuntime);
        context.Services.AddSingleton(state);

        var cut = context.Render<MainLayout>(parameters => parameters.Add(layout => layout.Body, Body));
        await state.InitializeAsync();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Demo mode", cut.Find("[data-demo-banner]").TextContent, StringComparison.Ordinal);
            Assert.NotNull(cut.Find("[data-demo-exit]"));
        });
        Assert.Empty(cut.FindAll("[data-demo-exit-confirm]"));
    }

    [Fact]
    public async Task DemoBannerHidesTheExitControlFromNonAdministrators()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        await using var state = new DashboardClientState(
            new ScriptedDashboardApi(() => DemoBootstrap(administrator: false)), new InMemoryPreferenceStore(), TimeProvider.System, context.JSInterop.JSRuntime);
        context.Services.AddSingleton(state);

        var cut = context.Render<MainLayout>(parameters => parameters.Add(layout => layout.Body, Body));
        await state.InitializeAsync();

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-demo-banner]")));
        Assert.Empty(cut.FindAll("[data-demo-exit]"));
        Assert.Empty(cut.FindAll("[data-demo-exit-confirm]"));
    }

    [Fact]
    public async Task LiveModeShowsNoDemoBanner()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        await using var state = new DashboardClientState(
            new ScriptedDashboardApi(() => DashboardBootstrap.CreateFixture()), new InMemoryPreferenceStore(), TimeProvider.System, context.JSInterop.JSRuntime);
        context.Services.AddSingleton(state);

        var cut = context.Render<MainLayout>(parameters => parameters.Add(layout => layout.Body, Body));
        await state.InitializeAsync();

        cut.WaitForAssertion(() => Assert.Equal("page", cut.Find("[data-body]").TextContent));
        Assert.Empty(cut.FindAll("[data-demo-banner]"));
    }

    [Fact]
    public async Task DemoExitConfirmsInlineThenRefreshesIntoSetupWithoutTheBanner()
    {
        var mode = "demo";
        var api = new ScriptedDashboardApi(
            () => DemoBootstrap() with { Mode = mode },
            exitDemo: () =>
            {
                mode = "setup";
                return true;
            });
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        await using var state = new DashboardClientState(api, new InMemoryPreferenceStore(), TimeProvider.System, context.JSInterop.JSRuntime);
        context.Services.AddSingleton(state);

        var cut = context.Render<MainLayout>(parameters => parameters.Add(layout => layout.Body, Body));
        await state.InitializeAsync();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-demo-exit]")));

        // The first click only arms the inline confirmation; nothing is sent yet.
        cut.Find("[data-demo-exit]").Click();
        Assert.Equal(0, api.ExitDemoCalls);
        cut.Find("[data-demo-exit-confirm]").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(1, api.ExitDemoCalls);
            Assert.Empty(cut.FindAll("[data-demo-banner]"));
        });
    }

    [Fact]
    public async Task SetupModeReplacesTheMonitorWithGuidance()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        await using var state = new DashboardClientState(
            new ScriptedDashboardApi(() => DashboardBootstrap.CreateFixture() with { Mode = "setup", Cameras = [] }),
            new InMemoryPreferenceStore(), TimeProvider.System, context.JSInterop.JSRuntime);
        context.Services.AddSingleton(state);

        var cut = context.Render<Home>();

        cut.WaitForAssertion(() =>
        {
            var setupText = cut.Find("[data-setup-state]").TextContent;
            Assert.Contains("No cameras configured yet", setupText, StringComparison.Ordinal);
            // The copy names the one path that works today and promises nothing that does not exist yet.
            Assert.Contains("Ring stream entity option", setupText, StringComparison.Ordinal);
            Assert.Contains("later release", setupText, StringComparison.Ordinal);
            Assert.DoesNotContain("Saving a dashboard configuration", setupText, StringComparison.Ordinal);
            Assert.DoesNotContain("set your camera entities", setupText, StringComparison.Ordinal);
            Assert.Empty(cut.FindAll("[data-main-camera]"));
        });
    }
}
