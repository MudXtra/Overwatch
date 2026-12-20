using System.Collections.ObjectModel;
using CameraSecurityDashboard.Domain.Incidents;

namespace CameraSecurityDashboard.Application.Configuration;

/// <summary>How a camera's live stream is reached, independent of any vendor name.</summary>
public enum CameraLiveAccess
{
    /// <summary>No live path; the camera may still serve snapshots.</summary>
    None,

    /// <summary>A continuously available stream behind a Home Assistant camera entity.</summary>
    Continuous,

    /// <summary>A session-limited stream that must be switched on first and is torn down after viewing.</summary>
    SessionLimited,
}

/// <summary>
/// One camera as the running process must treat it right now: identity, display shape, enablement, capability and
/// the exact Home Assistant references each role resolves to. Instances are immutable; a new effective snapshot is
/// published instead of mutating one.
/// </summary>
public sealed record EffectiveCamera(
    string Id,
    string DisplayName,
    int DisplayOrder,
    bool Enabled,
    bool PrimaryEligible,
    bool IsDefaultPrimary,
    bool PersistentLive,
    CameraLiveAccess LiveAccess,
    string? SnapshotEntityId,
    string? LiveEntityId,
    string? LiveControlSwitchEntityId,
    string? SnapshotBindingToken,
    IReadOnlyDictionary<string, SecurityActivity> EventBindings)
{
    /// <summary>The identity of this camera's media bindings; a change here invalidates its sessions and cache.</summary>
    public string MediaBindingKey =>
        $"{SnapshotEntityId}\u001f{LiveEntityId}\u001f{LiveControlSwitchEntityId}\u001f{LiveAccess}\u001f{SnapshotBindingToken}";
}

/// <summary>
/// The immutable effective camera world one coherent revision produced. Every consumer (catalog, media, events,
/// capacity) reads one snapshot reference and keeps using it for the whole request or callback, so old and new
/// revisions are never mixed inside one operation.
/// </summary>
public sealed record EffectiveCameraSnapshot
{
    private readonly Dictionary<string, EffectiveCamera> _byId;
    private readonly Dictionary<string, (string CameraId, SecurityActivity Activity)> _eventIndex;

    public EffectiveCameraSnapshot(
        long durableRevision,
        long bindingGeneration,
        CameraMonitoringMode mode,
        IReadOnlyList<EffectiveCamera> cameras)
    {
        ArgumentNullException.ThrowIfNull(cameras);
        DurableRevision = durableRevision;
        BindingGeneration = bindingGeneration;
        Mode = mode;
        var copy = new EffectiveCamera[cameras.Count];
        _byId = new(cameras.Count, StringComparer.Ordinal);
        _eventIndex = new(StringComparer.Ordinal);
        for (var index = 0; index < cameras.Count; index++)
        {
            var camera = cameras[index] ?? throw new ArgumentException("An effective camera is null.", nameof(cameras));
            if (!_byId.TryAdd(camera.Id, camera))
            {
                throw new ArgumentException($"Duplicate effective camera id '{camera.Id}'.", nameof(cameras));
            }

            foreach (var binding in camera.EventBindings)
            {
                if (!_eventIndex.TryAdd(binding.Key, (camera.Id, binding.Value)) &&
                    _eventIndex[binding.Key].CameraId != camera.Id)
                {
                    throw new ArgumentException(
                        $"Event entity '{binding.Key}' is bound to two cameras.", nameof(cameras));
                }
            }

            copy[index] = camera;
        }

        Cameras = new ReadOnlyCollection<EffectiveCamera>(copy);
    }

    /// <summary>The durable configuration revision this snapshot was resolved from.</summary>
    public long DurableRevision { get; }

    /// <summary>Monotonic publication counter; distinct from both the durable revision and the schema version.</summary>
    public long BindingGeneration { get; }

    /// <summary>The monitoring mode this snapshot was resolved under.</summary>
    public CameraMonitoringMode Mode { get; }

    /// <summary>The cameras in display order.</summary>
    public IReadOnlyList<EffectiveCamera> Cameras { get; }

    /// <summary>The ids of enabled cameras, in display order.</summary>
    public IReadOnlyList<string> EnabledCameraIds =>
        [.. Cameras.Where(camera => camera.Enabled).Select(camera => camera.Id)];

    public EffectiveCamera? FindCamera(string cameraId) =>
        cameraId is not null && _byId.TryGetValue(cameraId, out var camera) ? camera : null;

    /// <summary>Resolves an event entity to its owning camera and activity, or null when unbound.</summary>
    public (string CameraId, SecurityActivity Activity)? ResolveEvent(string entityId) =>
        entityId is not null && _eventIndex.TryGetValue(entityId, out var binding) ? binding : null;
}

/// <summary>Read access to the currently active effective camera snapshot.</summary>
public interface IEffectiveCameraSnapshotSource
{
    EffectiveCameraSnapshot Current { get; }
}

/// <summary>A snapshot source whose world never changes (demo and setup modes).</summary>
public sealed class FixedEffectiveCameraSnapshotSource(EffectiveCameraSnapshot snapshot) : IEffectiveCameraSnapshotSource
{
    public EffectiveCameraSnapshot Current { get; } = snapshot;
}

/// <summary>
/// Resolves the effective camera world a committed configuration describes. Pure: the same inputs always produce
/// the same world. Legacy and draft-only configurations resolve to the compiled legacy world with the stored
/// enable list applied; an opted-in configuration resolves from its inventory, where an explicit empty inventory
/// is a valid zero-camera world and never falls back to the legacy eight.
/// </summary>
public static class EffectiveCameraResolver
{
    public static EffectiveCameraSnapshot Resolve(
        long durableRevision,
        long bindingGeneration,
        DashboardConfiguration configuration,
        IReadOnlyList<EffectiveCamera> legacyWorld)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(legacyWorld);
        if (configuration.EffectiveMonitoringMode is CameraMonitoringMode.Legacy || configuration.CameraInventory is null)
        {
            var enabled = configuration.EnabledCameras.ToHashSet(StringComparer.Ordinal);
            return new(durableRevision, bindingGeneration, CameraMonitoringMode.Legacy,
                [.. legacyWorld.Select(camera => camera with { Enabled = enabled.Contains(camera.Id) })]);
        }

        var ordered = configuration.CameraInventory.Cameras
            .OrderBy(camera => camera.DisplayOrder)
            .ThenBy(camera => camera.Id, StringComparer.Ordinal)
            .ToArray();
        var defaultPrimaryId = ordered
            .FirstOrDefault(camera => camera.Enabled && camera.LiveEntityId is not null)?.Id;
        return new(durableRevision, bindingGeneration, CameraMonitoringMode.Inventory,
            [.. ordered.Select(camera => FromInventory(camera, camera.Id == defaultPrimaryId))]);
    }

    private static EffectiveCamera FromInventory(InventoryCamera camera, bool isDefaultPrimary)
    {
        var continuous = camera.LiveEntityId is not null;
        var events = new Dictionary<string, SecurityActivity>(StringComparer.Ordinal);
        AddBinding(events, camera.MotionEntityId, SecurityActivity.GenericMotion);
        AddBinding(events, camera.PersonEntityId, SecurityActivity.Person);
        AddBinding(events, camera.VehicleEntityId, SecurityActivity.Vehicle);
        AddBinding(events, camera.DoorbellEntityId, SecurityActivity.Doorbell);
        return new(
            camera.Id,
            camera.DisplayName,
            camera.DisplayOrder,
            camera.Enabled,
            PrimaryEligible: continuous,
            IsDefaultPrimary: isDefaultPrimary,
            PersistentLive: continuous,
            continuous ? CameraLiveAccess.Continuous : CameraLiveAccess.None,
            camera.SnapshotEntityId,
            camera.LiveEntityId,
            LiveControlSwitchEntityId: null,
            SnapshotBindingToken: camera.SnapshotEntityId,
            events);
    }

    private static void AddBinding(Dictionary<string, SecurityActivity> events, string? entityId, SecurityActivity activity)
    {
        // One entity may feed several roles of one camera; the first role listed keeps the activity label used for
        // attribution, matching the inventory validation that already forbids cross-camera sharing.
        if (entityId is not null)
        {
            events.TryAdd(entityId, activity);
        }
    }
}

/// <summary>The outcome of asking the runtime to activate a committed configuration.</summary>
public sealed record CameraRuntimePublication(
    bool Applied,
    long DurableRevision,
    long ActiveRevision,
    IReadOnlyList<string> InvalidatedCameraIds,
    string? Error)
{
    /// <summary>Saved and active in the same call: nothing may report this without <see cref="Applied"/>.</summary>
    public bool SavedAndActive => Applied && DurableRevision == ActiveRevision;
}

/// <summary>
/// Owns the live effective camera world. Publication is serialized: a committed configuration is resolved to a new
/// immutable snapshot, the changed or removed camera bindings are computed against the active one, and only then is
/// the snapshot swapped. A resolution failure keeps the last-good snapshot active and records the error, so callers
/// can report saved-but-not-active instead of pretending activation happened.
/// </summary>
public sealed class EffectiveCameraRuntime : IEffectiveCameraSnapshotSource
{
    private readonly object _gate = new();
    private readonly IReadOnlyList<EffectiveCamera> _legacyWorld;
    private volatile EffectiveCameraSnapshot _current;
    private string? _lastError;
    private long? _failedRevision;

    public EffectiveCameraRuntime(IReadOnlyList<EffectiveCamera> legacyWorld)
    {
        ArgumentNullException.ThrowIfNull(legacyWorld);
        _legacyWorld = legacyWorld;
        // Until the first committed configuration is published nothing is enabled; startup publishes immediately.
        _current = new(0, 0, CameraMonitoringMode.Legacy,
            [.. legacyWorld.Select(camera => camera with { Enabled = false })]);
    }

    public EffectiveCameraSnapshot Current => _current;

    /// <summary>The durable revision whose world is active right now.</summary>
    public long ActiveRevision => _current.DurableRevision;

    /// <summary>The last failed publication, or null while the active world matches the last committed one.</summary>
    public (long Revision, string Error)? LastFailure
    {
        get
        {
            lock (_gate)
            {
                return _failedRevision is { } revision && _lastError is { } error ? (revision, error) : null;
            }
        }
    }

    /// <summary>
    /// Records that a committed revision could not be activated (for example the durable row became unreadable),
    /// keeping the last-good world active and the failure visible until a later publication succeeds.
    /// </summary>
    public void RecordPublicationFailure(long durableRevision, string error)
    {
        ArgumentException.ThrowIfNullOrEmpty(error);
        lock (_gate)
        {
            _lastError = error;
            _failedRevision = durableRevision;
        }
    }

    /// <summary>Resolves and activates <paramref name="committed"/>; never throws for a validated configuration.</summary>
    public CameraRuntimePublication Publish(RevisionedConfiguration committed)
    {
        ArgumentNullException.ThrowIfNull(committed);
        lock (_gate)
        {
            var active = _current;
            EffectiveCameraSnapshot resolved;
            try
            {
                resolved = EffectiveCameraResolver.Resolve(
                    committed.Revision, active.BindingGeneration + 1, committed.Configuration, _legacyWorld);
            }
            catch (ArgumentException exception)
            {
                _lastError = exception.Message;
                _failedRevision = committed.Revision;
                return new(false, committed.Revision, active.DurableRevision, [], exception.Message);
            }

            var invalidated = active.Cameras
                .Where(camera => resolved.FindCamera(camera.Id) is not { } successor ||
                    successor.MediaBindingKey != camera.MediaBindingKey)
                .Select(camera => camera.Id)
                .ToArray();
            _current = resolved;
            _lastError = null;
            _failedRevision = null;
            return new(true, committed.Revision, resolved.DurableRevision, invalidated, null);
        }
    }
}
