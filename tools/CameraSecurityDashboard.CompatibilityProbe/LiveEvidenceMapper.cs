using System.Text.Json;

namespace CameraSecurityDashboard.CompatibilityProbe;

public static class LiveEvidenceMapper
{
    private static readonly CameraDefinition[] Definitions =
    [
        new("sample-camera-01", "Sample Camera 01", "Reolink", "camera.sample_camera_01_fluent", ["binary_sensor.sample_camera_01_person", "binary_sensor.sample_camera_01_vehicle", "binary_sensor.sample_camera_01_motion"], "camera.sample_camera_01_snapshots", "camera.sample_camera_01_fluent", null),
        new("sample-camera-02", "Sample Camera 02", "Ring-MQTT", "camera.sample_camera_02_snapshot", ["binary_sensor.sample_camera_02_doorbell", "binary_sensor.sample_camera_02_motion"], "camera.sample_camera_02_snapshot", "switch.sample_camera_02_live_stream", null),
        new("sample-camera-03", "Sample Camera 03", "Reolink", "camera.sample_camera_03_fluent", ["binary_sensor.sample_camera_03_person", "binary_sensor.sample_camera_03_vehicle", "binary_sensor.sample_camera_03_motion"], "camera.sample_camera_03_snapshots", "camera.sample_camera_03_fluent", null),
        new("sample-camera-04", "Sample Camera 04", "Ring-MQTT", "camera.sample_camera_04_snapshot", ["binary_sensor.sample_camera_04_motion"], "camera.sample_camera_04_snapshot", "switch.sample_camera_04_live_stream", "switch.sample_camera_04_siren"),
        new("sample-camera-05", "Sample Camera 05", "Reolink", "camera.sample_camera_05_camera", [], "camera.sample_camera_05_camera", "camera.sample_camera_05_camera", null),
        new("sample-camera-06", "Sample Camera 06", "Ring-MQTT", "camera.sample_camera_06_snapshot", ["binary_sensor.sample_camera_06_doorbell", "binary_sensor.sample_camera_06_motion"], "camera.sample_camera_06_snapshot", "switch.sample_camera_06_live_stream", null),
        new("sample-camera-07", "Sample Camera 07", "Reolink", "camera.sample_camera_07_fluent", ["binary_sensor.sample_camera_07_person", "binary_sensor.sample_camera_07_vehicle", "binary_sensor.sample_camera_07_motion"], "camera.sample_camera_07_snapshots", "camera.sample_camera_07_fluent", null),
        new("sample-camera-08", "Sample Camera 08", "Ring-MQTT", "camera.sample_camera_08_snapshot", ["binary_sensor.sample_camera_08_motion"], "camera.sample_camera_08_snapshot", "switch.sample_camera_08_live_stream", "switch.sample_camera_08_siren"),
    ];

    private static readonly HashSet<string> ApprovedEntityIds = Definitions
        .SelectMany(definition => new[] { definition.Availability, definition.Snapshot, definition.Stream, definition.Siren }
            .Where(entityId => entityId is not null)
            .Select(entityId => entityId!))
        .Concat(Definitions.SelectMany(definition => definition.Events))
        .ToHashSet(StringComparer.Ordinal);

    public static CameraEvidence[] MapCameras(JsonElement states, JsonElement services)
    {
        if (states.ValueKind != JsonValueKind.Array || services.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Home Assistant states and services must be JSON arrays.");
        }

        var stateByEntity = states.EnumerateArray()
            .Where(element => element.TryGetProperty("entity_id", out var entityId)
                && entityId.GetString() is { } value
                && ApprovedEntityIds.Contains(value))
            .Select(ReadState)
            .ToDictionary(state => state.EntityId, StringComparer.Ordinal);
        var supportsSirenDuration = HasSirenDurationField(services);

        return Definitions.Select(definition => MapCamera(definition, stateByEntity, supportsSirenDuration)).ToArray();
    }

    public static IntegrationEvidence[] MapIntegrations(string configJson, string deviceRegistryJson)
    {
        using var config = JsonDocument.Parse(configJson);
        using var devices = JsonDocument.Parse(deviceRegistryJson);
        var root = config.RootElement;
        if (!root.TryGetProperty("version", out var versionElement)
            || versionElement.GetString() is not { Length: > 0 } homeAssistantVersion
            || !root.TryGetProperty("components", out var components)
            || components.ValueKind != JsonValueKind.Array
            || devices.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Home Assistant integration metadata was incomplete.");
        }

        var componentNames = components.EnumerateArray()
            .Select(component => component.GetString())
            .Where(component => component is not null)
            .ToHashSet(StringComparer.Ordinal);
        var ringMqttVersion = devices.RootElement.EnumerateArray()
            .Where(IsRingMqttDevice)
            .Select(device => device.TryGetProperty("sw_version", out var softwareVersion) ? softwareVersion.GetString() : null)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

        return
        [
            new IntegrationEvidence("Reolink", "reolink", $"Home Assistant Core {homeAssistantVersion}", componentNames.Contains("reolink")),
            new IntegrationEvidence("Ring-MQTT", "mqtt", ringMqttVersion ?? "version not exposed", componentNames.Contains("mqtt") && ringMqttVersion is not null),
            new IntegrationEvidence("go2rtc", "go2rtc", $"Home Assistant Core {homeAssistantVersion}", componentNames.Contains("go2rtc")),
        ];
    }

    private static CameraEvidence MapCamera(
        CameraDefinition definition,
        IReadOnlyDictionary<string, EntityState> stateByEntity,
        bool supportsSirenDuration)
    {
        var availability = Require(stateByEntity, definition.Availability);
        _ = Require(stateByEntity, definition.Snapshot);
        _ = Require(stateByEntity, definition.Stream);
        foreach (var eventEntity in definition.Events)
        {
            _ = Require(stateByEntity, eventEntity);
        }

        if (definition.Siren is not null)
        {
            _ = Require(stateByEntity, definition.Siren);
        }

        return new CameraEvidence(
            definition.Id,
            definition.Name,
            definition.Provider,
            $"{definition.Availability} ({Availability(availability.State)})",
            definition.Events.Length == 0 ? "not exposed" : string.Join("; ", definition.Events),
            definition.Snapshot,
            definition.Stream,
            definition.Siren is null ? "not exposed" : $"{definition.Siren} (disabled)",
            definition.Siren is null
                ? "no approved siren entity exposed; disabled"
                : supportsSirenDuration
                    ? "service duration field present; physical device-side watchdog not proven; disabled"
                    : "bounded duration/watchdog not exposed; disabled");
    }

    private static EntityState ReadState(JsonElement element)
    {
        if (!element.TryGetProperty("entity_id", out var entityIdElement)
            || !element.TryGetProperty("state", out var stateElement)
            || entityIdElement.GetString() is not { Length: > 0 } entityId
            || stateElement.GetString() is not { Length: > 0 } state)
        {
            throw new InvalidOperationException("A Home Assistant state entry omitted entity_id or state.");
        }

        return new EntityState(entityId, state);
    }

    private static EntityState Require(IReadOnlyDictionary<string, EntityState> states, string entityId) =>
        states.TryGetValue(entityId, out var state)
            ? state
            : throw new InvalidOperationException($"Required approved camera entity was not returned: {entityId}");

    private static bool HasSirenDurationField(JsonElement services) =>
        services.EnumerateArray().Any(domain =>
            domain.TryGetProperty("domain", out var domainName)
            && domainName.GetString() == "siren"
            && domain.TryGetProperty("services", out var domainServices)
            && domainServices.TryGetProperty("turn_on", out var turnOn)
            && turnOn.TryGetProperty("fields", out var fields)
            && fields.TryGetProperty("duration", out _));

    private static string Availability(string state) => state switch
    {
        "unavailable" => "unavailable",
        "unknown" => "unknown",
        _ => "available",
    };

    private static bool IsRingMqttDevice(JsonElement device) =>
        device.TryGetProperty("manufacturer", out var manufacturer)
        && manufacturer.GetString() is { Length: > 0 } value
        && value.Contains("ring-mqtt", StringComparison.OrdinalIgnoreCase);

    private sealed record CameraDefinition(
        string Id,
        string Name,
        string Provider,
        string Availability,
        string[] Events,
        string Snapshot,
        string Stream,
        string? Siren);

    private sealed record EntityState(string EntityId, string State);
}
