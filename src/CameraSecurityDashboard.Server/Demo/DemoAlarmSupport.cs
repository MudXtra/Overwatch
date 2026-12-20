using System.Collections.Concurrent;
using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Application.Audit;

namespace CameraSecurityDashboard.Server.Demo;

/// <summary>
/// The demo siren: the full alarm flow runs against it, but it only records state in this process and can command
/// nothing outside it. It is the only alarm port a demo- or setup-started server ever registers, so no worker or
/// background path can reach the Home Assistant command port in those modes.
/// </summary>
public sealed class DemoAlarmCommandPort : IAlarmCommandPort
{
    public const string SirenId = "demo-siren";

    private readonly ConcurrentDictionary<string, bool> _states = new(StringComparer.Ordinal);

    public IReadOnlyList<string> MappedSirens { get; } = [SirenId];

    /// <summary>The demo siren's last commanded state; false when it was never commanded.</summary>
    public bool IsSounding => _states.TryGetValue(SirenId, out var enabled) && enabled;

    public ValueTask<bool> SetAsync(string sirenId, bool enabled, TimeSpan? maximumOnDuration, CancellationToken cancellationToken)
    {
        if (!string.Equals(sirenId, SirenId, StringComparison.Ordinal))
        {
            return ValueTask.FromResult(false);
        }

        _states[sirenId] = enabled;
        return ValueTask.FromResult(true);
    }
}

/// <summary>Keeps demo alarm command evidence inside the process, out of the durable journal live mode owns.</summary>
public sealed class InMemoryAlarmCommandJournal : IAlarmCommandJournal
{
    private readonly object _gate = new();
    private readonly List<AlarmCommandResult> _entries = [];

    public ValueTask AppendAsync(AlarmCommandResult result, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_entries.Count >= 256)
            {
                _entries.RemoveAt(0);
            }

            _entries.Add(result);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Keeps demo safety-gap records inside the process, out of the durable table live mode owns.</summary>
public sealed class InMemorySafetyAuditGapWriter : ISafetyAuditGapWriter
{
    private readonly ConcurrentDictionary<Guid, SafetyAuditGap> _gaps = new();

    public ValueTask WriteAsync(SafetyAuditGap gap, CancellationToken cancellationToken = default)
    {
        _gaps[gap.AlarmSessionId] = gap;
        return ValueTask.CompletedTask;
    }
}
