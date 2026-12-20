using System.Text;

namespace CameraSecurityDashboard.CompatibilityProbe;

public static class ProbeProgram
{
    public static async Task<int> RunAsync(string[] arguments, CancellationToken cancellationToken)
    {
        return await RunAsync(
            async token =>
            {
                var options = ProbeOptions.Parse(arguments);
                var report = options.Mode == ProbeMode.Live
                    ? await CollectLiveReportAsync(token).ConfigureAwait(false)
                    : await RenderFixtureAsync(options.InputPath!, token).ConfigureAwait(false);
                await WriteReportAsync(options.OutputPath, report, token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> RunAsync(
        Func<CancellationToken, Task> executeAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executeAsync);
        try
        {
            await executeAsync(cancellationToken).ConfigureAwait(false);
            Console.WriteLine("Sanitized compatibility report written.");
            return 0;
        }
        catch (ProbeStageException exception)
        {
            Console.Error.WriteLine($"Compatibility probe failed at sanitized stage '{exception.Stage}'; no raw response or credential detail was emitted.");
            return 1;
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException
            || !cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Compatibility probe failed ({exception.GetType().Name}); no raw response or credential detail was emitted.");
            return 1;
        }
    }

    private static async Task<string> CollectLiveReportAsync(CancellationToken cancellationToken)
    {
        var baseUrl = RequiredEnvironmentValue("HA_BASE_URL");
        var accessToken = RequiredEnvironmentValue("HA_ACCESS_TOKEN");
        var username = RequiredEnvironmentValue("HA_USERNAME");
        var password = RequiredEnvironmentValue("HA_PASSWORD");
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var homeAssistantOrigin))
        {
            throw new InvalidOperationException("The Home Assistant origin was invalid.");
        }

        _ = HomeAssistantWebSocketClient.CreateWebSocketUri(homeAssistantOrigin);
        using var httpClient = new HttpClient(CreateLiveHttpHandler())
        {
            BaseAddress = homeAssistantOrigin,
            Timeout = TimeSpan.FromSeconds(30),
        };
        var webSocketClient = new HomeAssistantWebSocketClient(homeAssistantOrigin);
        var authenticationClient = new HomeAssistantAuthenticationClient(httpClient, webSocketClient);
        var liveProbe = new HomeAssistantLiveProbe(httpClient, webSocketClient, authenticationClient);
        var evidence = await liveProbe.CollectAsync(
            accessToken,
            username,
            password,
            cancellationToken).ConfigureAwait(false);
        return EvidenceReportRenderer.Render(evidence, EvidenceKind.Live);
    }

    internal static SocketsHttpHandler CreateLiveHttpHandler() => new()
    {
        AllowAutoRedirect = false,
    };

    private static async Task<string> RenderFixtureAsync(string inputPath, CancellationToken cancellationToken)
    {
        var json = await File.ReadAllTextAsync(inputPath, cancellationToken).ConfigureAwait(false);
        return EvidenceReportRenderer.Render(ProbeEvidenceJson.Read(json), EvidenceKind.SyntheticFixture);
    }

    internal static async Task WriteReportAsync(
        string outputPath,
        string report,
        CancellationToken cancellationToken) =>
        await WriteReportAsync(
            outputPath,
            async (stream, token) =>
            {
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
                await writer.WriteAsync(report.AsMemory(), token).ConfigureAwait(false);
                await writer.FlushAsync(token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

    internal static async Task WriteReportAsync(
        string outputPath,
        Func<FileStream, CancellationToken, Task> writeAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writeAsync);
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("The report output directory was invalid.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var streamOptions = new FileStreamOptions
            {
                Access = FileAccess.Write,
                Mode = FileMode.CreateNew,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var stream = new FileStream(temporaryPath, streamOptions))
            {
                await writeAsync(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, fullPath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static string RequiredEnvironmentValue(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException("A required probe environment value was not supplied.");
}
