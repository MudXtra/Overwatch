using CameraSecurityDashboard.Application.Configuration;

namespace CameraSecurityDashboard.Application.Tests;

/// <summary>
/// Mode selection uses durable evidence only: any existing configuration row (pre-demo builds seeded revision 0 on
/// every live boot, so even an unsaved row proves prior live execution) or any legacy camera option means live.
/// Home Assistant reachability and token presence are not inputs to this decision at all, so an outage can never
/// demote a configured install to demo.
/// </summary>
public sealed class DashboardModeDecisionTests
{
    [Fact]
    public void FreshInstallWithoutRowOptionsOrMarkerIsDemo() =>
        Assert.Equal(DashboardMode.Demo, DashboardModeDecision.Decide(null, hasLegacyCameraOptions: false, demoExitRecorded: false));

    [Fact]
    public void SeededRevisionZeroRowFromAPriorLiveBootStaysLive() =>
        Assert.Equal(DashboardMode.Live, DashboardModeDecision.Decide(0, hasLegacyCameraOptions: false, demoExitRecorded: false));

    [Theory]
    [InlineData(1L)]
    [InlineData(2L)]
    [InlineData(17L)]
    public void SavedConfigurationIsLive(long revision) =>
        Assert.Equal(DashboardMode.Live, DashboardModeDecision.Decide(revision, hasLegacyCameraOptions: false, demoExitRecorded: false));

    [Fact]
    public void ExplicitlyEmptySavedConfigurationIsLiveBecauseAnySaveBumpsTheRevision() =>
        Assert.Equal(DashboardMode.Live, DashboardModeDecision.Decide(1, hasLegacyCameraOptions: false, demoExitRecorded: false));

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    public void LegacyCameraOptionsAloneAreLive(long? revision) =>
        Assert.Equal(DashboardMode.Live, DashboardModeDecision.Decide(revision, hasLegacyCameraOptions: true, demoExitRecorded: false));

    [Fact]
    public void DemoExitOnAnUnconfiguredInstallIsSetup() =>
        Assert.Equal(DashboardMode.Setup, DashboardModeDecision.Decide(null, hasLegacyCameraOptions: false, demoExitRecorded: true));

    [Fact]
    public void DemoExitMarkerNeverOverridesASavedConfiguration() =>
        Assert.Equal(DashboardMode.Live, DashboardModeDecision.Decide(1, hasLegacyCameraOptions: false, demoExitRecorded: true));

    [Fact]
    public void DemoExitMarkerNeverDemotesASeededRevisionZeroRow() =>
        Assert.Equal(DashboardMode.Live, DashboardModeDecision.Decide(0, hasLegacyCameraOptions: false, demoExitRecorded: true));

    [Fact]
    public void DemoExitMarkerNeverOverridesLegacyCameraOptions() =>
        Assert.Equal(DashboardMode.Live, DashboardModeDecision.Decide(null, hasLegacyCameraOptions: true, demoExitRecorded: true));
}
