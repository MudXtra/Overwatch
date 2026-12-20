using CameraSecurityDashboard.Infrastructure.Media;

namespace CameraSecurityDashboard.Server.Media;

public sealed partial class MediaCleanupWorker(
    BoundedMediaSessionBroker sessions,
    HlsManifestBroker manifests,
    HomeAssistantMediaTransport transport,
    ILogger<MediaCleanupWorker> logger) : BackgroundService
{
    private readonly ILogger<MediaCleanupWorker> _logger = logger;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Media cleanup could not prove completion; owned Ring retries remain bounded.")]
    private partial void CleanupUnproven();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                sessions.CleanupExpired();
                manifests.RemoveInactive(sessions.IsActive);
                await transport.CleanupAsync(sessions.HasCamera, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or OperationCanceledException)
            {
                // Do not log command response paths, tokens, or exception strings.
                CleanupUnproven();
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await transport.CleanupAsync(_ => false, cancellationToken);
    }
}
