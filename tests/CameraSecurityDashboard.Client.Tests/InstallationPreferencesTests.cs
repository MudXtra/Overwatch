using CameraSecurityDashboard.Client.State;

namespace CameraSecurityDashboard.Client.Tests;

public sealed class InstallationPreferencesTests
{
    private static readonly string[] ExpectedOrder =
    [
        "sample-camera-01", "sample-camera-02", "sample-camera-03", "sample-camera-04",
        "sample-camera-05", "sample-camera-06", "sample-camera-07", "sample-camera-08",
    ];

    [Fact]
    public void NewInstallationUsesCanonicalOrderAndSampleCamera01Primary()
    {
        var preferences = InstallationPreferences.CreateDefault("installation-a");

        Assert.Equal(InstallationPreferences.CurrentVersion, preferences.Version);
        Assert.Equal(ExpectedOrder, preferences.CameraOrder);
        Assert.Equal("sample-camera-01", preferences.PreferredPrimaryCameraId);
        Assert.False(preferences.AudioEnabled);
    }

    [Theory]
    [InlineData("sample-camera-02")]
    [InlineData("sample-camera-04")]
    [InlineData("sample-camera-06")]
    [InlineData("sample-camera-08")]
    public void RingCameraCannotBecomeSavedPrimary(string cameraId)
    {
        var preferences = InstallationPreferences.CreateDefault("installation-a");

        Assert.Throws<ArgumentException>(() => preferences.WithPreferredPrimary(cameraId, CameraCatalog.Default));
    }

    [Fact]
    public void ReconciliationPreservesDormantPrimaryAndPinIntent()
    {
        var preferences = InstallationPreferences.CreateDefault("installation-a") with
        {
            PreferredPrimaryCameraId = "sample-camera-07",
            PinnedCameraId = "sample-camera-02",
        };
        var cameras = CameraCatalog.Default
            .Select(camera => camera.Id is "sample-camera-07" or "sample-camera-02" ? camera with { Enabled = false } : camera)
            .ToArray();

        var result = preferences.Reconcile(cameras);

        Assert.Equal("sample-camera-01", result.ActivePrimaryCameraId);
        Assert.Equal("sample-camera-07", result.DormantPreferredPrimaryCameraId);
        Assert.Equal("sample-camera-02", result.SuspendedPinCameraId);
        Assert.DoesNotContain(result.ActiveCameraOrder, id => id is "sample-camera-07" or "sample-camera-02");
        Assert.Equal("sample-camera-07", preferences.PreferredPrimaryCameraId);
        Assert.Equal("sample-camera-02", preferences.PinnedCameraId);
    }

    [Fact]
    public void SeparateInstallationsKeepIndependentPreferences()
    {
        var first = InstallationPreferences.CreateDefault("installation-a")
            .WithCameraOrder(ExpectedOrder.Reverse().ToArray());
        var second = InstallationPreferences.CreateDefault("installation-b");

        Assert.NotEqual(first.InstallationId, second.InstallationId);
        Assert.NotEqual(first.CameraOrder, second.CameraOrder);
        Assert.Equal(ExpectedOrder, second.CameraOrder);
    }
}
