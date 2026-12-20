namespace CameraSecurityDashboard.Application.Configuration;

/// <summary>How a legacy enable-list write was resolved against the stored configuration's monitoring mode.</summary>
public enum LegacyWriteDisposition
{
    /// <summary>The write may proceed with the resolved document.</summary>
    Accepted,

    /// <summary>The inventory owns camera enablement and the candidate tried to change it; the client must reload.</summary>
    CameraEnablementManagedByInventory,
}

/// <summary>The resolved outcome of a legacy enable-list write.</summary>
public sealed record LegacyWriteResolution(LegacyWriteDisposition Disposition, DashboardConfiguration? Resolved);

/// <summary>
/// The contract the legacy configuration PUT follows once an installation has opted into inventory monitoring:
/// the inventory owns camera enablement, so a legacy candidate that would change the effective enabled camera set
/// is rejected with a named conflict instead of being accepted without effect. A siren-only candidate (its camera
/// set equals the effective one the client was shown) is accepted and updates sirens alone, preserving the stored
/// camera lists, inventory and mode exactly. In legacy mode the candidate passes through unchanged.
/// </summary>
public static class LegacyConfigurationWriteContract
{
    public static LegacyWriteResolution Resolve(DashboardConfiguration stored, DashboardConfiguration candidate)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.CarriesInventoryExtensions)
        {
            throw new ArgumentException(
                "The legacy write contract resolves enable-list candidates only.", nameof(candidate));
        }

        if (stored.EffectiveMonitoringMode is not CameraMonitoringMode.Inventory || stored.CameraInventory is null)
        {
            return new(LegacyWriteDisposition.Accepted, candidate);
        }

        var effectiveEnabled = stored.CameraInventory.Cameras
            .Where(camera => camera.Enabled)
            .Select(camera => camera.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (!effectiveEnabled.SetEquals(candidate.EnabledCameras))
        {
            return new(LegacyWriteDisposition.CameraEnablementManagedByInventory, null);
        }

        return new(LegacyWriteDisposition.Accepted, new DashboardConfiguration(
            stored.EnabledCameras,
            candidate.EnabledSirens,
            stored.SchemaVersion,
            stored.CameraInventory,
            stored.MonitoringMode));
    }
}
