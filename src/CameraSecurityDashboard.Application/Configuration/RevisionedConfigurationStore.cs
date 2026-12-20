using System.Text.Json.Serialization;

namespace CameraSecurityDashboard.Application.Configuration;

/// <summary>
/// Document shape versions for the persisted dashboard configuration. The schema version describes how the durable
/// JSON document is shaped; it is deliberately not the compare-and-swap revision, which only orders concurrent
/// writers. Any later change to the document shape must introduce a new version so older builds refuse it by name
/// instead of silently dropping fields they do not know.
/// </summary>
public static class DashboardConfigurationSchema
{
    /// <summary>The implicit shape of documents written before the camera inventory existed; never serialized.</summary>
    public const int LegacyVersion = 1;

    /// <summary>The first inventory-carrying shape (no doorbell role). Still read; no longer written.</summary>
    public const int InventoryIntroducedVersion = 2;

    /// <summary>The current shape: schema 2 plus the optional doorbell event role.</summary>
    public const int CurrentVersion = 3;

    /// <summary>Whether this build can read a document declaring <paramref name="schemaVersion"/>.</summary>
    public static bool IsSupported(int schemaVersion) =>
        schemaVersion is InventoryIntroducedVersion or CurrentVersion;
}

/// <summary>A durable configuration document declares a shape version this build does not understand.</summary>
public sealed class UnknownConfigurationSchemaException(int schemaVersion)
    : IOException($"The durable dashboard configuration declares unknown schema version {schemaVersion}; refusing to read or overwrite it.")
{
    /// <summary>The schema version the document declared.</summary>
    public int SchemaVersion { get; } = schemaVersion;
}

/// <summary>
/// The one revisioned configuration aggregate. The legacy enable lists keep their exact historical serialization;
/// the camera inventory, monitoring mode and schema version are additive and omitted while null, so a configuration
/// that never opted in keeps producing byte-identical legacy documents. A draft inventory may exist while the
/// monitoring mode stays legacy — importing is separate from activation.
/// </summary>
public sealed record DashboardConfiguration
{
    public DashboardConfiguration(
        IReadOnlyList<string> enabledCameras,
        IReadOnlyList<string> enabledSirens,
        int? schemaVersion = null,
        CameraInventory? cameraInventory = null,
        CameraMonitoringMode? monitoringMode = null)
    {
        ArgumentNullException.ThrowIfNull(enabledCameras);
        ArgumentNullException.ThrowIfNull(enabledSirens);
        switch (schemaVersion)
        {
            case null when cameraInventory is not null || monitoringMode is not null:
                throw new ArgumentException(
                    $"A configuration carrying inventory fields must declare schema version {DashboardConfigurationSchema.CurrentVersion}.",
                    nameof(schemaVersion));
            case { } declared when !DashboardConfigurationSchema.IsSupported(declared):
                throw new ArgumentOutOfRangeException(nameof(schemaVersion), schemaVersion,
                    $"This build supports configuration schema versions {DashboardConfigurationSchema.InventoryIntroducedVersion} and {DashboardConfigurationSchema.CurrentVersion} only.");
            case { } when cameraInventory is null && monitoringMode is null:
                throw new ArgumentException(
                    "A declared schema version requires an inventory field; a legacy configuration omits the schema version.",
                    nameof(schemaVersion));
            case DashboardConfigurationSchema.InventoryIntroducedVersion when
                cameraInventory is not null && cameraInventory.Cameras.Any(camera => camera.DoorbellEntityId is not null):
                throw new ArgumentException(
                    $"The doorbell role requires schema version {DashboardConfigurationSchema.CurrentVersion}.",
                    nameof(schemaVersion));
        }

        if (monitoringMode is { } mode)
        {
            if (!Enum.IsDefined(mode))
            {
                throw new ArgumentOutOfRangeException(nameof(monitoringMode), monitoringMode, "Unknown monitoring mode.");
            }

            if (mode is CameraMonitoringMode.Inventory && cameraInventory is null)
            {
                throw new ArgumentException(
                    "Inventory monitoring requires a camera inventory; an explicit empty inventory is valid, an absent one is not.",
                    nameof(monitoringMode));
            }
        }

        EnabledCameras = enabledCameras;
        EnabledSirens = enabledSirens;
        SchemaVersion = schemaVersion;
        CameraInventory = cameraInventory;
        MonitoringMode = monitoringMode;
    }

    public IReadOnlyList<string> EnabledCameras { get; }

    public IReadOnlyList<string> EnabledSirens { get; }

    /// <summary>The document shape version; <c>null</c> on a legacy document.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SchemaVersion { get; }

    /// <summary>The saved camera inventory; <c>null</c> when this configuration never opted in (legacy).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CameraInventory? CameraInventory { get; }

    /// <summary>The saved monitoring mode; <c>null</c> means legacy.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CameraMonitoringMode? MonitoringMode { get; }

    /// <summary>Whether this document carries any inventory-era field.</summary>
    [JsonIgnore]
    public bool CarriesInventoryExtensions => SchemaVersion is not null || CameraInventory is not null || MonitoringMode is not null;

    /// <summary>The mode the runtime should honor; an absent mode is legacy even when a draft inventory exists.</summary>
    [JsonIgnore]
    public CameraMonitoringMode EffectiveMonitoringMode => MonitoringMode ?? CameraMonitoringMode.Legacy;
}

/// <summary>
/// The write seam every configuration store shares: a legacy enable-only candidate must never erase the inventory
/// fields a stored configuration already carries. The carry-forward is deterministic — untouched orthogonal state
/// is preserved as stored, never merged by guesswork — while a candidate that explicitly carries inventory fields
/// (an explicit empty inventory included) replaces them.
/// </summary>
public static class DashboardConfigurationWriteRules
{
    /// <summary>Resolves the document an update should persist given the stored configuration and the candidate.</summary>
    public static DashboardConfiguration ResolveCandidate(DashboardConfiguration current, DashboardConfiguration candidate)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.CarriesInventoryExtensions || !current.CarriesInventoryExtensions)
        {
            return candidate;
        }

        return new(
            candidate.EnabledCameras,
            candidate.EnabledSirens,
            current.SchemaVersion,
            current.CameraInventory,
            current.MonitoringMode);
    }
}

public sealed record RevisionedConfiguration(long Revision, DashboardConfiguration Configuration);

public enum ConfigurationUpdateResult
{
    Updated,
    Conflict,
}

public interface IDashboardConfigurationStore
{
    ValueTask<RevisionedConfiguration> ReadAsync(CancellationToken cancellationToken = default);

    ValueTask<ConfigurationUpdateResult> TryUpdateAsync(
        long expectedRevision,
        DashboardConfiguration configuration,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically creates the first durable row holding the complete validated candidate, at revision 1 so the
    /// first admin save is indistinguishable from the historical initialize-then-update outcome. Absence is the
    /// expectation: <see cref="ConfigurationUpdateResult.Conflict"/> when any row already exists, so two racing
    /// first activations commit exactly one row and nothing is ever overwritten or deleted as compensation.
    /// </summary>
    ValueTask<ConfigurationUpdateResult> TryCreateAsync(
        DashboardConfiguration configuration,
        CancellationToken cancellationToken = default);
}

public sealed class RevisionedConfigurationStore(DashboardConfiguration initial) : IDashboardConfigurationStore
{
    private readonly object _gate = new();
    private RevisionedConfiguration _current = new(0, initial);

    public RevisionedConfiguration Read()
    {
        lock (_gate)
        {
            return _current;
        }
    }

    public ConfigurationUpdateResult TryUpdate(long expectedRevision, DashboardConfiguration configuration)
    {
        lock (_gate)
        {
            if (_current.Revision != expectedRevision)
            {
                return ConfigurationUpdateResult.Conflict;
            }

            _current = new(
                _current.Revision + 1,
                DashboardConfigurationWriteRules.ResolveCandidate(_current.Configuration, configuration));
            return ConfigurationUpdateResult.Updated;
        }
    }

    public ValueTask<RevisionedConfiguration> ReadAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read());

    public ValueTask<ConfigurationUpdateResult> TryUpdateAsync(
        long expectedRevision,
        DashboardConfiguration configuration,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(TryUpdate(expectedRevision, configuration));

    /// <summary>An in-memory store is constructed with its row, so a row always exists and creation conflicts.</summary>
    public ValueTask<ConfigurationUpdateResult> TryCreateAsync(
        DashboardConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return ValueTask.FromResult(ConfigurationUpdateResult.Conflict);
    }
}
