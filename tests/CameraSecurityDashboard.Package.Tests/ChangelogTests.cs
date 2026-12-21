using Xunit;
using System.Diagnostics;

namespace CameraSecurityDashboard.Package.Tests;

/// <summary>Every package version has a changelog entry beside config.yaml.</summary>
public sealed class ChangelogTests
{
    private static readonly string Root = FindRoot();
    private static readonly string Package = Path.Combine(Root, "deploy", "home-assistant-app");
    private static readonly string Addon = Path.Combine(Root, "overwatch");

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
        File.ReadAllLines(Path.Combine(Addon, "config.yaml"))
            .First(line => line.StartsWith("version:", StringComparison.Ordinal))[8..].Trim().Trim('"');

    private static (int Exit, string Output) Entry(string version, bool useDefaultPath = false)
    {
        var info = new ProcessStartInfo("bash", [Path.Combine(Package, "scripts", "changelog-entry.sh"), version])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!useDefaultPath)
        {
            info.ArgumentList.Add(Path.Combine(Addon, "CHANGELOG.md"));
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    [Fact]
    public void ChangelogSitsBesideConfigYamlWithTheCurrentAndBackfilledVersions()
    {
        var changelog = File.ReadAllText(Path.Combine(Addon, "CHANGELOG.md"));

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
        var workflow = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "ci.yml"));

        Assert.Contains("changelog-entry.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("pull_request:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("gh release create", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("refs/tags/", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void FirstPublicEntryStartsWithExperimentalWording()
    {
        var (exit, output) = Entry("0.1.0", useDefaultPath: true);

        Assert.Equal(0, exit);
        Assert.StartsWith("Experimental", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ManifestIsTheOneDiscoverableTaglessExperimentalAmd64Addon()
    {
        var manifest = File.ReadAllText(Path.Combine(Addon, "config.yaml"));

        Assert.Contains("slug: overwatch", manifest, StringComparison.Ordinal);
        Assert.Contains("stage: experimental", manifest, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^image: ghcr\.io/mudxtra/overwatch(\s|$)", manifest);
        Assert.Matches(@"(?ms)^arch:\r?\n  - amd64\r?\n(?!  - )", manifest);
        Assert.Equal(["overwatch/config.yaml"], DiscoverableManifests());
        Assert.Contains("name: \"Overwatch\"", File.ReadAllText(Path.Combine(Root, "repository.yaml")), StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseWorkflowPublishesOnlyTheVersionedImageFromMainAndTagsAfterThePush()
    {
        var raw = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "release.yml"));
        var workflow = string.Join('\n', raw.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

        Assert.Contains("refs/heads/main", workflow, StringComparison.Ordinal);
        Assert.Contains("is not reachable from origin/main", workflow, StringComparison.Ordinal);
        Assert.Contains("group: release, cancel-in-progress: false", workflow, StringComparison.Ordinal);
        Assert.Contains("docker push \"$IMAGE\"", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain(":latest", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("--attest", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("build-push-action", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("imagetools", workflow, StringComparison.Ordinal);
        Assert.True(
            workflow.IndexOf("docker push", StringComparison.Ordinal) < workflow.IndexOf("gh release create", StringComparison.Ordinal),
            "the tag and release are created only after the image push");

        var ci = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "ci.yml"));
        Assert.DoesNotContain("docker push", ci, StringComparison.Ordinal);
        Assert.DoesNotContain("packages: write", ci, StringComparison.Ordinal);
        Assert.DoesNotContain("contents: write", ci, StringComparison.Ordinal);
    }

    private static string[] DiscoverableManifests() =>
        Directory.EnumerateFiles(Root, "config.yaml", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "artifacts" or ".git" or "node_modules"))
            .Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();
}
