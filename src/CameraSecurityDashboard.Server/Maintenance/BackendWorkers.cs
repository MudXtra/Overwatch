using CameraSecurityDashboard.Application.Maintenance;
using CameraSecurityDashboard.Server.Alarms;

namespace CameraSecurityDashboard.Server.Maintenance;

public sealed class BackendMaintenanceWorker(
    BackendMaintenanceCoordinator coordinator,
    TimeProvider timeProvider,
    ILogger<BackendMaintenanceWorker> logger) : BackgroundService
{
    private static readonly Action<ILogger, Exception?> LogMaintenanceFailure = LoggerMessage.Define(
        LogLevel.Error,
        new EventId(1001, "BackendMaintenanceFailure"),
        "A bounded backend maintenance pass failed.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromHours(1), timeProvider, stoppingToken);
                await coordinator.TryRunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogMaintenanceFailure(logger, exception);
            }
        }
    }
}

public sealed class AlarmRecoveryWorker(AlarmApiRuntime alarm) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => alarm.RecoverAsync(CancellationToken.None).AsTask();

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class AlarmCycleWorker(AlarmApiRuntime alarm, TimeProvider timeProvider) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, stoppingToken);
                await alarm.TickAsync(CancellationToken.None);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
