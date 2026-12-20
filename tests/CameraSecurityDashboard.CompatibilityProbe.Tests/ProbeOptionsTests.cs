using CameraSecurityDashboard.CompatibilityProbe;

namespace CameraSecurityDashboard.CompatibilityProbe.Tests;

public sealed class ProbeOptionsTests
{
    [Fact]
    public void LiveModeRequiresOnlyAnOutputPath()
    {
        var options = ProbeOptions.Parse(["live", "--output", "artifacts/probe-report.md"]);

        Assert.Equal(ProbeMode.Live, options.Mode);
        Assert.Null(options.InputPath);
        Assert.Equal("artifacts/probe-report.md", options.OutputPath);
    }

    [Fact]
    public void FixtureModeRequiresInputAndOutputPaths()
    {
        var options = ProbeOptions.Parse(["fixture", "--input", "fixture.json", "--output", "report.md"]);

        Assert.Equal(ProbeMode.Fixture, options.Mode);
        Assert.Equal("fixture.json", options.InputPath);
        Assert.Equal("report.md", options.OutputPath);
    }

    [Theory]
    [InlineData()]
    [InlineData("live")]
    [InlineData("fixture", "--input", "fixture.json")]
    [InlineData("live", "--input", "secret.json", "--output", "report.md")]
    [InlineData("command", "--output", "report.md")]
    public void InvalidArgumentsFailWithoutEchoingValues(params string[] arguments)
    {
        var exception = Assert.Throws<ArgumentException>(() => ProbeOptions.Parse(arguments));

        Assert.Equal("Invalid probe arguments. Use 'live --output <path>' or 'fixture --input <path> --output <path>'.", exception.Message);
        Assert.DoesNotContain("secret.json", exception.Message, StringComparison.Ordinal);
    }
}
