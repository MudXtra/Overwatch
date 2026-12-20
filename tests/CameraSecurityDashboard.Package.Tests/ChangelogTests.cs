using Xunit;
using System.Diagnostics;

namespace CameraSecurityDashboard.Package.Tests;

/// <summary>Every package version has a changelog entry beside config.yaml.</summary>
public sealed class ChangelogTests
{
    private static readonly string Root = FindRoot();
    private static readonly string Package = Path.Combine(Root, "deploy", "home-assistant-app");

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CameraSecurityDashboard.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static string Version() =>
        File.ReadAllLines(Path.Combine(Package, "config.yaml"))
            .First(line => line.StartsWith("version:", StringComparison.Ordinal))[8..].Trim().Trim('"');

    private static (int Exit, string Output) Entry(string version)
    {
        var info = new ProcessStartInfo("bash", [Path.Combine(Package, "scripts", "changelog-entry.sh"), version])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    [Fact]
    public void ChangelogSitsBesideConfigYamlWithTheCurrentAndBackfilledVersions()
    {
        var changelog = File.ReadAllText(Path.Combine(Package, "CHANGELOG.md"));

        foreach (var version in new[] { Version(), "1.0.0-stage7.1", "1.0.0-stage7.0" })
        {
            Assert.Contains($"\n## {version}\n", changelog, StringComparison.Ordinal);
            var (exit, output) = Entry(version);
            Assert.Equal(0, exit);
            Assert.False(string.IsNullOrWhiteSpace(output));
            Assert.DoesNotContain("\n## ", output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AVersionWithoutAnEntryIsRefused() => Assert.NotEqual(0, Entry("0.0.0-none").Exit);

    [Fact]
    public void WorkflowChecksTheChangelogEntryAndDoesNotPublishReleases()
    {
        var workflow = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "changelog.yml"));

        Assert.Contains("changelog-entry.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("pull_request:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("gh release create", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("refs/tags/", workflow, StringComparison.Ordinal);
    }
}
