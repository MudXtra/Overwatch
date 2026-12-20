using System.Collections.ObjectModel;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Application.Events;
using CameraSecurityDashboard.Domain.Cameras;
using CameraSecurityDashboard.Domain.Incidents;

namespace CameraSecurityDashboard.Infrastructure.HomeAssistant;

public sealed class HomeAssistantEventNormalizer
{
    private readonly IReadOnlyDictionary<string, (string CameraId, SecurityActivity Activity)>? _events;
    private readonly IEffectiveCameraSnapshotSource? _snapshots;
    private readonly int _cameraCount;
    private long _nextSequence;

    private HomeAssistantEventNormalizer(
        IReadOnlyDictionary<string, (string CameraId, SecurityActivity Activity)>? events,
        IEffectiveCameraSnapshotSource? snapshots,
        int cameraCount)
    {
        _events = events;
        _snapshots = snapshots;
        _cameraCount = cameraCount;
    }

    public int CameraCount => _snapshots?.Current.Cameras.Count ?? _cameraCount;

    /// <summary>
    /// The accepted legacy entity-to-camera event map, doorbell included. The compiled legacy world is built from
    /// this single source so the snapshot-driven normalizer resolves exactly what the fixed one always did.
    /// </summary>
    public static IReadOnlyDictionary<string, (string CameraId, SecurityActivity Activity)> AcceptedEventBindings { get; } =
        new ReadOnlyDictionary<string, (string CameraId, SecurityActivity Activity)>(
            new Dictionary<string, (string CameraId, SecurityActivity Activity)>(StringComparer.Ordinal)
            {
                ["binary_sensor.sample_camera_01_person"] = ("sample-camera-01", SecurityActivity.Person),
                ["binary_sensor.sample_camera_01_vehicle"] = ("sample-camera-01", SecurityActivity.Vehicle),
                ["binary_sensor.sample_camera_01_motion"] = ("sample-camera-01", SecurityActivity.GenericMotion),
                ["binary_sensor.sample_camera_02_doorbell"] = ("sample-camera-02", SecurityActivity.Doorbell),
                ["binary_sensor.sample_camera_02_motion"] = ("sample-camera-02", SecurityActivity.GenericMotion),
                ["binary_sensor.sample_camera_03_person"] = ("sample-camera-03", SecurityActivity.Person),
                ["binary_sensor.sample_camera_03_vehicle"] = ("sample-camera-03", SecurityActivity.Vehicle),
                ["binary_sensor.sample_camera_03_motion"] = ("sample-camera-03", SecurityActivity.GenericMotion),
                ["binary_sensor.sample_camera_04_motion"] = ("sample-camera-04", SecurityActivity.GenericMotion),
                ["binary_sensor.sample_camera_06_doorbell"] = ("sample-camera-06", SecurityActivity.Doorbell),
                ["binary_sensor.sample_camera_06_motion"] = ("sample-camera-06", SecurityActivity.GenericMotion),
                ["binary_sensor.sample_camera_07_person"] = ("sample-camera-07", SecurityActivity.Person),
                ["binary_sensor.sample_camera_07_vehicle"] = ("sample-camera-07", SecurityActivity.Vehicle),
                ["binary_sensor.sample_camera_07_motion"] = ("sample-camera-07", SecurityActivity.GenericMotion),
                ["binary_sensor.sample_camera_08_motion"] = ("sample-camera-08", SecurityActivity.GenericMotion),
            });

    public static HomeAssistantEventNormalizer CreateAccepted() =>
        new(AcceptedEventBindings, null, CameraRegistry.CreateDefault().Count);

    /// <summary>
    /// A normalizer that resolves entities against the live effective snapshot. Each event is resolved from one
    /// coherent snapshot read, while the sequence lives in this instance and keeps counting across publications,
    /// so re-binding cameras never resets or forks the event order.
    /// </summary>
    public static HomeAssistantEventNormalizer CreateFromSnapshots(IEffectiveCameraSnapshotSource snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        return new(null, snapshots, 0);
    }

    public NormalizedCameraEvent? Normalize(string entityId, bool active, DateTimeOffset occurredAt)
    {
        var candidate = Prepare(entityId, active, occurredAt);
        if (candidate is not null)
        {
            Commit(candidate);
        }
        return candidate;
    }

    public NormalizedCameraEvent? Prepare(string entityId, bool active, DateTimeOffset occurredAt)
    {
        if (!active)
        {
            return null;
        }

        (string CameraId, SecurityActivity Activity) mapping;
        if (_snapshots is not null)
        {
            if (_snapshots.Current.ResolveEvent(entityId) is not { } resolved)
            {
                return null;
            }

            mapping = resolved;
        }
        else if (_events is null || !_events.TryGetValue(entityId, out mapping))
        {
            return null;
        }

        return new(Volatile.Read(ref _nextSequence) + 1, mapping.CameraId, mapping.Activity, occurredAt);
    }

    public void Commit(NormalizedCameraEvent candidate)
    {
        var previous = candidate.Sequence - 1;
        if (Interlocked.CompareExchange(ref _nextSequence, candidate.Sequence, previous) != previous)
        {
            throw new InvalidOperationException("The normalized event sequence changed before commit.");
        }
    }
}
