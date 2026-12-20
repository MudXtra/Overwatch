using CameraSecurityDashboard.Application.Events;
using CameraSecurityDashboard.Application.Incidents;
using CameraSecurityDashboard.Infrastructure.HomeAssistant;
using Microsoft.AspNetCore.SignalR;

namespace CameraSecurityDashboard.Server.Live;

public sealed record LiveStateBootstrap(long Sequence, bool FullStateRequired);

public sealed record LiveStateDelta(
    long Sequence,
    bool FullStateRequired,
    IReadOnlyList<NormalizedCameraEvent> Events);

public enum HomeAssistantIngestionResult
{
    Accepted,
    Ignored,
    Gap,
    TimestampRejected,
    RateLimited,
}

public sealed class LiveStateService(
    HomeAssistantEventNormalizer normalizer,
    IIncidentReadStore incidents,
    IHubContext<StateHub> hubContext,
    TimeProvider timeProvider) : IDisposable
{
    private static readonly TimeSpan MaximumTimestampSkew = TimeSpan.FromMinutes(5);
    private const int IngestionLimitPerMinute = 120;
    private readonly NormalizedEventSequencer _sequencer = new(capacity: 512);
    private readonly IncidentCoordinator _incidentCoordinator = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTimeOffset> _ingestionWindow = new();

    public async Task<bool> HasRecentActivityAsync(string cameraId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _sequencer.Events.Any(item => item.CameraId == cameraId &&
                item.OccurredAt >= timeProvider.GetUtcNow().AddSeconds(-60));
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<LiveStateBootstrap> BootstrapAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return new(_sequencer.HighestSequence, true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<LiveStateDelta> ResyncAsync(long afterSequence, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var current = _sequencer.HighestSequence;
            var events = _sequencer.Events.Where(@event => @event.Sequence > afterSequence).ToArray();
            var first = events.FirstOrDefault()?.Sequence;
            var fullStateRequired = _sequencer.RequiresResync || afterSequence > current ||
                afterSequence < current && (first is null || first != afterSequence + 1);
            return new(current, fullStateRequired, fullStateRequired ? [] : events);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<HomeAssistantIngestionResult> IngestFromHomeAssistantAsync(
        string entityId,
        bool active,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var now = timeProvider.GetUtcNow();
            if (occurredAt.Offset != TimeSpan.Zero || occurredAt < now - MaximumTimestampSkew ||
                occurredAt > now + MaximumTimestampSkew)
            {
                return HomeAssistantIngestionResult.TimestampRejected;
            }

            while (_ingestionWindow.TryPeek(out var observedAt) && observedAt <= now.AddMinutes(-1))
            {
                _ingestionWindow.Dequeue();
            }
            if (_ingestionWindow.Count >= IngestionLimitPerMinute)
            {
                return HomeAssistantIngestionResult.RateLimited;
            }

            var normalized = normalizer.Prepare(entityId, active, occurredAt);
            if (normalized is null)
            {
                return HomeAssistantIngestionResult.Ignored;
            }

            _ingestionWindow.Enqueue(now);
            var result = await IngestCoreAsync(normalized, cancellationToken);
            if (result is SequenceResult.Accepted)
            {
                normalizer.Commit(normalized);
            }
            return result switch
            {
                SequenceResult.Accepted => HomeAssistantIngestionResult.Accepted,
                SequenceResult.Gap => HomeAssistantIngestionResult.Gap,
                _ => HomeAssistantIngestionResult.Ignored,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<SequenceResult> IngestNormalizedAsync(
        NormalizedCameraEvent normalized,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await IngestCoreAsync(normalized, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<SequenceResult> IngestCoreAsync(
        NormalizedCameraEvent normalized,
        CancellationToken cancellationToken)
    {
        var evaluation = _sequencer.Evaluate(normalized);
        if (evaluation is not SequenceResult.Accepted)
        {
            return _sequencer.Accept(normalized);
        }

        var candidate = _incidentCoordinator.Prepare(normalized);
        var projection = IncidentProjection.FromAggregate(candidate);
        try
        {
            await incidents.SaveAsync(projection, cancellationToken);
        }
        catch
        {
            var durable = await incidents.GetAsync(candidate.Id, CancellationToken.None);
            if (!Equivalent(durable, projection))
            {
                throw;
            }
        }

        var committed = _sequencer.Accept(normalized);
        if (committed is not SequenceResult.Accepted)
        {
            throw new InvalidOperationException("The synchronized live-state commit changed after durable persistence.");
        }
        _incidentCoordinator.Commit(candidate);
        try
        {
            await hubContext.Clients.All.SendAsync("state-event", normalized, CancellationToken.None);
        }
        catch
        {
            // Durable live truth must not be rolled back or reported as failed because publication disconnected.
        }
        return committed;
    }

    private static bool Equivalent(IncidentProjection? left, IncidentProjection right) =>
        left is not null &&
        left.Id == right.Id &&
        left.StartedAt == right.StartedAt &&
        left.LastEventAt == right.LastEventAt &&
        left.HighestPriority == right.HighestPriority &&
        left.DroppedEventCount == right.DroppedEventCount &&
        left.CameraIds.SequenceEqual(right.CameraIds, StringComparer.Ordinal) &&
        left.Events.SequenceEqual(right.Events);

    public void Dispose() => _gate.Dispose();
}
