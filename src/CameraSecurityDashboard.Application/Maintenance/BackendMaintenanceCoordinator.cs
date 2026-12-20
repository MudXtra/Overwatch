namespace CameraSecurityDashboard.Application.Maintenance;

public interface IBackendMaintenanceTask
{
    ValueTask RunAsync(DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed class BackendMaintenanceCoordinator(
    TimeProvider timeProvider,
    IEnumerable<IBackendMaintenanceTask> tasks) : IDisposable
{
    private readonly IReadOnlyList<IBackendMaintenanceTask> _tasks = tasks.ToArray();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async ValueTask<bool> TryRunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!await _gate.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            return false;
        }

        try
        {
            var now = timeProvider.GetUtcNow();
            foreach (var task in _tasks)
            {
                await task.RunAsync(now, cancellationToken);
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
