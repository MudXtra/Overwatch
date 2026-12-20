using System.Threading.Channels;
using CameraSecurityDashboard.Application.Audit;

namespace CameraSecurityDashboard.Server.Media;

public sealed class MediaOutcomeAuditDispatcher(IAuditWriter auditWriter) : BackgroundService
{
    private static readonly TimeSpan WriteBound = TimeSpan.FromMilliseconds(250);
    private readonly Channel<AuditEnvelope> _queue = Channel.CreateBounded<AuditEnvelope>(
        new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });

    public bool TryRecord(AuditEnvelope envelope) => _queue.Writer.TryWrite(envelope);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var envelope in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            using var writeBound = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            writeBound.CancelAfter(WriteBound);
            Task write;
            try
            {
                write = Task.Run(
                    async () => await auditWriter.WriteAsync(envelope, writeBound.Token),
                    CancellationToken.None);
                await write.WaitAsync(WriteBound, stoppingToken);
            }
            catch (Exception exception) when (
                exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // Outcome evidence is optional and must never interlock media. Disable this bounded
                // worker after a failed/stuck sink instead of accumulating abandoned writes.
                return;
            }
        }
    }
}
