using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Domain.Cameras;
using CameraSecurityDashboard.Domain.Incidents;
using CameraSecurityDashboard.Infrastructure.HomeAssistant;
using CameraSecurityDashboard.Infrastructure.Media;
using CameraSecurityDashboard.Infrastructure.Persistence;
using CameraSecurityDashboard.Server.Media;

namespace CameraSecurityDashboard.Server.Cameras;

/// <summary>
/// The publication seam a successful configuration save calls: reads the committed durable configuration and
/// activates it as the effective camera world, reconciling sessions and capacity for changed cameras only.
/// </summary>
public interface ICameraConfigurationPublication
{
    /// <summary>Activates the currently committed durable configuration; failures keep the last-good world.</summary>
    ValueTask<CameraRuntimePublication> PublishCommittedAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Builds the compiled legacy camera world at the composition root, where the registry definitions, the accepted
/// media and event maps, and the validated hyphen-keyed Ring stream options are all visible. Nothing is duplicated:
/// the maps stay owned by their adapters and are read here.
/// </summary>
public static class LegacyCameraWorld
{
    /// <summary>Each viewer can hold one session per camera; capacity scales with the effective camera count.</summary>
    public const int MaximumConcurrentViewers = 4;

    public static IReadOnlyList<EffectiveCamera> Build(IReadOnlyDictionary<string, string> ringStreamEntities)
    {
        ArgumentNullException.ThrowIfNull(ringStreamEntities);
        var registry = CameraRegistry.CreateDefault();
        var world = new EffectiveCamera[registry.Count];
        for (var index = 0; index < registry.Count; index++)
        {
            var definition = registry[index];
            var ring = HomeAssistantMediaTransport.AcceptedRingSwitches.TryGetValue(definition.Id, out var ringSwitch);
            // A Ring camera's stream entity comes only from a validated option override; missing or invalid means
            // no live path, exactly as the legacy media adapter treats it. Explicit empty behaves like missing.
            var liveEntity = ring
                ? ringStreamEntities.TryGetValue(definition.Id, out var streamEntity) &&
                    InventoryCamera.IsValidEntityReference(streamEntity, InventoryCamera.MediaEntityDomain)
                        ? streamEntity
                        : null
                : HomeAssistantMediaTransport.AcceptedLiveSources.GetValueOrDefault(definition.Id);
            var snapshotEntity = HomeAssistantMediaTransport.AcceptedSnapshotSources.GetValueOrDefault(definition.Id);
            var events = new Dictionary<string, SecurityActivity>(StringComparer.Ordinal);
            foreach (var binding in HomeAssistantEventNormalizer.AcceptedEventBindings)
            {
                if (binding.Value.CameraId == definition.Id)
                {
                    events[binding.Key] = binding.Value.Activity;
                }
            }

            world[index] = new(
                definition.Id,
                definition.Name ?? definition.Id,
                index,
                Enabled: false,
                definition.PrimaryEligible,
                definition.IsDefaultPrimary,
                definition.PersistentLive,
                ring ? CameraLiveAccess.SessionLimited : liveEntity is null ? CameraLiveAccess.None : CameraLiveAccess.Continuous,
                snapshotEntity,
                liveEntity,
                ring ? ringSwitch : null,
                SnapshotBindingToken: snapshotEntity,
                events);
        }

        return world;
    }

    /// <summary>A legacy world snapshot for directly constructed media components outside the composed host.</summary>
    public static EffectiveCameraSnapshot BuildFallbackSnapshot(IReadOnlyDictionary<string, string> ringStreamEntities) =>
        new(0, 0, CameraMonitoringMode.Legacy,
            [.. Build(ringStreamEntities).Select(camera => camera with { Enabled = true })]);

    /// <summary>The world a demo or setup process exposes: demo cameras with locally generated media, or nothing.</summary>
    public static EffectiveCameraSnapshot BuildModeWorld(DashboardMode mode) => mode is DashboardMode.Demo
        ? new(0, 0, CameraMonitoringMode.Legacy, [.. DemoCameraCatalogWorld()])
        : new(0, 0, CameraMonitoringMode.Legacy, []);

    private static IEnumerable<EffectiveCamera> DemoCameraCatalogWorld() =>
        Demo.DemoCameraCatalog.Cameras.Select((definition, index) => new EffectiveCamera(
            definition.Id,
            definition.Name ?? definition.Id,
            index,
            Enabled: true,
            definition.PrimaryEligible,
            definition.IsDefaultPrimary,
            definition.PersistentLive,
            CameraLiveAccess.None,
            SnapshotEntityId: null,
            LiveEntityId: null,
            LiveControlSwitchEntityId: null,
            SnapshotBindingToken: "demo:" + definition.Id,
            new Dictionary<string, SecurityActivity>(StringComparer.Ordinal)));

    /// <summary>
    /// Projects the compiled legacy world into the full-binding draft inventory the explicit admin import
    /// offers. Continuous live bindings carry over; a session-limited Ring stream has no continuous inventory
    /// representation, so its live role stays honestly unbound while its snapshot and event roles carry over.
    /// Pure and deterministic: the same stored enablement and options always project the same draft.
    /// </summary>
    public static CameraInventory ToDraftInventory(
        IReadOnlyList<string> enabledCameras,
        IReadOnlyDictionary<string, string> ringStreamEntities)
    {
        ArgumentNullException.ThrowIfNull(enabledCameras);
        return new CameraInventory([.. Build(ringStreamEntities).Select(camera => new InventoryCamera(
            camera.Id,
            camera.DisplayName,
            camera.DisplayOrder,
            enabledCameras.Contains(camera.Id, StringComparer.Ordinal),
            snapshotEntityId: camera.SnapshotEntityId,
            liveEntityId: camera.LiveAccess is CameraLiveAccess.Continuous ? camera.LiveEntityId : null,
            motionEntityId: FindEventReference(camera, SecurityActivity.GenericMotion),
            personEntityId: FindEventReference(camera, SecurityActivity.Person),
            vehicleEntityId: FindEventReference(camera, SecurityActivity.Vehicle),
            doorbellEntityId: FindEventReference(camera, SecurityActivity.Doorbell)))]);
    }

    private static string? FindEventReference(EffectiveCamera camera, SecurityActivity activity) =>
        camera.EventBindings.FirstOrDefault(binding => binding.Value == activity).Key;

    /// <summary>Maps an effective snapshot to the catalog definitions the bootstrap and camera endpoints serve.</summary>
    public static IReadOnlyList<CameraDefinition> ToCatalog(EffectiveCameraSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return [.. snapshot.Cameras.Select(camera => new CameraDefinition(
            camera.Id,
            CameraProvider.Generic,
            camera.PrimaryEligible,
            camera.IsDefaultPrimary,
            camera.PersistentLive,
            camera.DisplayName))];
    }
}

/// <summary>Routes snapshot reads to the world the current mode owns, so a demo exit stops exposing demo cameras.</summary>
public sealed class ModeAwareCameraSnapshotSource(Shell.DashboardModeState mode) : IEffectiveCameraSnapshotSource
{
    private static readonly EffectiveCameraSnapshot DemoWorld = LegacyCameraWorld.BuildModeWorld(DashboardMode.Demo);
    private static readonly EffectiveCameraSnapshot EmptyWorld = LegacyCameraWorld.BuildModeWorld(DashboardMode.Setup);

    public EffectiveCameraSnapshot Current => mode.Mode is DashboardMode.Demo ? DemoWorld : EmptyWorld;
}

/// <summary>Demo and setup processes persist nothing, so there is never a committed world to activate.</summary>
public sealed class NullCameraConfigurationPublication : ICameraConfigurationPublication
{
    public ValueTask<CameraRuntimePublication> PublishCommittedAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new CameraRuntimePublication(false, 0, 0, [], "not-live"));
}

/// <summary>
/// Activates the committed durable configuration in a live process. Publication is serialized; after a successful
/// swap only the changed or removed cameras lose their media sessions, and the session and HLS capacities follow
/// the new camera count. Ring stream teardown for revoked cameras converges through the existing media cleanup
/// worker, so no Home Assistant command happens inside the publication itself.
/// </summary>
public sealed class CameraRuntimePublisher(
    SqliteRevisionedConfigurationStore durableConfiguration,
    EffectiveCameraRuntime runtime,
    BoundedMediaSessionBroker sessions,
    HlsManifestBroker manifests) : ICameraConfigurationPublication, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose() => _gate.Dispose();

    public async ValueTask<CameraRuntimePublication> PublishCommittedAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            RevisionedConfiguration committed;
            try
            {
                committed = await durableConfiguration.ReadAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidDataException or UnknownConfigurationSchemaException or InvalidOperationException)
            {
                var revision = await durableConfiguration.TryReadRevisionAsync(cancellationToken) ?? 0;
                var error = exception is UnknownConfigurationSchemaException
                    ? "configuration-schema-unsupported"
                    : "configuration-unreadable";
                runtime.RecordPublicationFailure(revision, error);
                return new(false, revision, runtime.ActiveRevision, [], error);
            }

            var publication = runtime.Publish(committed);
            if (publication.Applied)
            {
                var snapshot = runtime.Current;
                var revoked = sessions.ApplyCameraTopology(
                    [.. snapshot.Cameras.Select(camera => camera.Id)],
                    Math.Max(1, snapshot.Cameras.Count * LegacyCameraWorld.MaximumConcurrentViewers),
                    publication.InvalidatedCameraIds);
                foreach (var session in revoked)
                {
                    manifests.Release(session.SessionId);
                }

                manifests.UpdateMaximumSessions(Math.Max(1, snapshot.Cameras.Count));
            }

            return publication;
        }
        finally
        {
            _gate.Release();
        }
    }
}
