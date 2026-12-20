using CameraSecurityDashboard.CompatibilityProbe;

namespace CameraSecurityDashboard.CompatibilityProbe.Tests;

public sealed class ProbeProgramTests
{
    [Theory]
    [InlineData("metadata-config")]
    [InlineData("login-flow-start")]
    [InlineData("session-revoke")]
    public async Task InternalTimeoutStagesProduceOnlySanitizedCliFailure(string stage)
    {
        const string detail = "fixture response detail with token cookie credential";
        var origin = $"https://private-ha.example.invalid/{detail}";
        var path = Path.Combine("private", "repository", "ProbeProgram.cs");
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var exitCode = await ProbeProgram.RunAsync(
                _ => throw new ProbeStageException(
                    stage,
                    new TaskCanceledException($"{origin} {path}\n   at fixture.stack.trace()")),
                CancellationToken.None);

            Assert.Equal(1, exitCode);
            Assert.Equal(string.Empty, stdout.ToString());
            Assert.Equal(
                $"Compatibility probe failed at sanitized stage '{stage}'; no raw response or credential detail was emitted.{Environment.NewLine}",
                stderr.ToString());
            Assert.DoesNotContain("stack", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".cs", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private-ha", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fixture", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("token", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("cookie", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task CallerCancellationPropagatesThroughCliBoundary()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProbeProgram.RunAsync(
            token => Task.FromCanceled(token),
            cancellation.Token));
    }

    [Fact]
    public async Task AtomicWriterReplacesExistingReportAndRemovesTemporaryFile()
    {
        var directory = CreateTemporaryDirectory();
        var output = Path.Combine(directory, "report.md");
        try
        {
            await File.WriteAllTextAsync(output, "prior report");

            await ProbeProgram.WriteReportAsync(output, "replacement report", CancellationToken.None);

            Assert.Equal("replacement report", await File.ReadAllTextAsync(output));
            Assert.Empty(TemporaryFiles(directory));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AtomicWriterCancellationPreservesExistingReportAndRemovesTemporaryFile()
    {
        var directory = CreateTemporaryDirectory();
        var output = Path.Combine(directory, "report.md");
        try
        {
            await File.WriteAllTextAsync(output, "prior report");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => ProbeProgram.WriteReportAsync(output, "partial replacement", cancellation.Token));

            Assert.Equal("prior report", await File.ReadAllTextAsync(output));
            Assert.Empty(TemporaryFiles(directory));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AtomicWriterFailurePreservesExistingReportAndCleansRandomTemporaryFile()
    {
        var directory = CreateTemporaryDirectory();
        var output = Path.Combine(directory, "report.md");
        try
        {
            await File.WriteAllTextAsync(output, "prior report");

            await Assert.ThrowsAsync<IOException>(() => ProbeProgram.WriteReportAsync(
                output,
                async (stream, cancellationToken) =>
                {
                    await stream.WriteAsync("partial"u8.ToArray(), cancellationToken);
                    throw new IOException("synthetic write failure");
                },
                CancellationToken.None));

            Assert.Equal("prior report", await File.ReadAllTextAsync(output));
            Assert.Empty(TemporaryFiles(directory));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AtomicWriterIgnoresPrepositionedPredictableSymlinkAndUsesOwnerOnlyTemporaryFile()
    {
        var directory = CreateTemporaryDirectory();
        var output = Path.Combine(directory, "report.md");
        var victim = Path.Combine(directory, "victim.txt");
        var predictable = output + ".tmp";
        try
        {
            await File.WriteAllTextAsync(victim, "untouched");
            File.CreateSymbolicLink(predictable, victim);
            UnixFileMode? observedMode = null;

            await ProbeProgram.WriteReportAsync(
                output,
                async (stream, cancellationToken) =>
                {
                    if (!OperatingSystem.IsWindows())
                    {
                        observedMode = File.GetUnixFileMode(stream.Name);
                    }
                    await stream.WriteAsync("replacement"u8.ToArray(), cancellationToken);
                },
                CancellationToken.None);

            Assert.Equal("replacement", await File.ReadAllTextAsync(output));
            Assert.Equal("untouched", await File.ReadAllTextAsync(victim));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, observedMode);
            }
            Assert.True(File.Exists(predictable));
            Assert.Empty(TemporaryFiles(directory));
        }
        finally
        {
            File.Delete(predictable);
            Directory.Delete(directory, true);
        }
    }

    private static string[] TemporaryFiles(string directory) =>
        Directory.GetFiles(directory, ".report.md.*.tmp");

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"camera-dashboard-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
