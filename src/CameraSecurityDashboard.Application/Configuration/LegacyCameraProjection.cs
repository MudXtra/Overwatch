using System.Text;
using CameraSecurityDashboard.Domain.Cameras;

namespace CameraSecurityDashboard.Application.Configuration;

/// <summary>
/// Projects the installed legacy camera world (compiled registry definitions plus validated legacy Ring stream
/// option overrides) into a draft <see cref="CameraInventory"/>. Pure and deterministic: projecting the same
/// inputs twice yields the same draft, and nothing here writes to any store. The Server-owned Reolink live and
/// snapshot entity constants and the event normalizer map stay with their adapters in this slice, so this draft
/// carries identity, order, enablement and the Ring live overrides only.
/// </summary>
public static class LegacyCameraProjection
{
    /// <summary>
    /// Builds the draft inventory for the installed eight-camera legacy world. A Ring stream option override is
    /// applied only when it would be effective in the legacy runtime: it names a Ring camera and holds a
    /// well-formed camera entity. A missing option and an explicitly empty one both leave the live role unbound,
    /// exactly as the legacy media path treats them.
    /// </summary>
    public static CameraInventory ProjectDraft(
        IReadOnlyList<string> enabledCameras,
        IReadOnlyDictionary<string, string> ringStreamEntities)
    {
        ArgumentNullException.ThrowIfNull(enabledCameras);
        ArgumentNullException.ThrowIfNull(ringStreamEntities);
        var cameras = CameraRegistry.CreateDefault()
            .Select((camera, index) => new InventoryCamera(
                camera.Id,
                camera.Name ?? DeriveDisplayName(camera.Id),
                index,
                enabledCameras.Contains(camera.Id, StringComparer.Ordinal),
                liveEntityId:
                    camera.Provider is CameraProvider.Ring
                    && ringStreamEntities.TryGetValue(camera.Id, out var liveEntity)
                    && InventoryCamera.IsValidEntityReference(liveEntity, InventoryCamera.MediaEntityDomain)
                        ? liveEntity
                        : null))
            .ToArray();
        return new CameraInventory(cameras);
    }

    private static string DeriveDisplayName(string cameraId)
    {
        var name = new StringBuilder(cameraId.Length);
        var startOfWord = true;
        foreach (var character in cameraId)
        {
            if (character == '-')
            {
                name.Append(' ');
                startOfWord = true;
                continue;
            }

            name.Append(startOfWord ? char.ToUpperInvariant(character) : character);
            startOfWord = false;
        }

        return name.ToString();
    }
}

/// <summary>
/// Creates the one-time draft import of the legacy projection into a configuration that has no inventory yet.
/// Importing is separate from activation: the draft never changes the monitoring mode, and a configuration that
/// already carries an inventory is returned unchanged so persisted edits are never overwritten by a repeated
/// import. Nothing calls this at startup; no read path writes the draft anywhere.
/// </summary>
public static class LegacyCameraImporter
{
    /// <summary>Returns <paramref name="current"/> with a projected draft inventory, or unchanged when one exists.</summary>
    public static DashboardConfiguration CreateDraft(
        DashboardConfiguration current,
        IReadOnlyDictionary<string, string> ringStreamEntities)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(ringStreamEntities);
        if (current.CameraInventory is not null)
        {
            return current;
        }

        return new(
            current.EnabledCameras,
            current.EnabledSirens,
            DashboardConfigurationSchema.CurrentVersion,
            LegacyCameraProjection.ProjectDraft(current.EnabledCameras, ringStreamEntities),
            current.MonitoringMode);
    }
}
