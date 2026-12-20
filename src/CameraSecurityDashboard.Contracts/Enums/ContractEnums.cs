using System.Text.Json;
using System.Text.Json.Serialization;

namespace CameraSecurityDashboard.Contracts;

[JsonConverter(typeof(ActivityKindJsonConverter))]
public enum ActivityKind
{
    Doorbell = 1,
    Person = 2,
    Vehicle = 3,
    GenericMotion = 4,
}

[JsonConverter(typeof(MediaTruthStateJsonConverter))]
public enum MediaTruthState
{
    Unknown = 0,
    Live = 1,
    Snapshot = 2,
    Reconnecting = 3,
    Offline = 4,
}

[JsonConverter(typeof(AlarmStateJsonConverter))]
public enum AlarmState
{
    Unknown = 0,
    Stopped = 1,
    Starting = 2,
    On = 3,
    Break = 4,
    Stopping = 5,
}

[JsonConverter(typeof(IngressPathJsonConverter))]
public enum IngressPath
{
    Lan = 1,
    Remote = 2,
}

internal abstract class ClosedStringEnumJsonConverter<TEnum>(IReadOnlyDictionary<TEnum, string> wireValues) : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"{typeof(TEnum).Name} must be a string.");
        }

        var wireValue = reader.GetString();
        foreach (var candidate in wireValues)
        {
            if (string.Equals(candidate.Value, wireValue, StringComparison.Ordinal))
            {
                return candidate.Key;
            }
        }

        throw new JsonException($"{wireValue} is not a recognized {typeof(TEnum).Name} wire value.");
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        if (!wireValues.TryGetValue(value, out var wireValue))
        {
            throw new JsonException($"{value} is not a recognized {typeof(TEnum).Name} value.");
        }

        writer.WriteStringValue(wireValue);
    }
}

internal sealed class ActivityKindJsonConverter() : ClosedStringEnumJsonConverter<ActivityKind>(
    new Dictionary<ActivityKind, string>
    {
        [ActivityKind.Doorbell] = "doorbell",
        [ActivityKind.Person] = "person",
        [ActivityKind.Vehicle] = "vehicle",
        [ActivityKind.GenericMotion] = "genericMotion",
    });

internal sealed class MediaTruthStateJsonConverter() : ClosedStringEnumJsonConverter<MediaTruthState>(
    new Dictionary<MediaTruthState, string>
    {
        [MediaTruthState.Live] = "live",
        [MediaTruthState.Snapshot] = "snapshot",
        [MediaTruthState.Reconnecting] = "reconnecting",
        [MediaTruthState.Offline] = "offline",
        [MediaTruthState.Unknown] = "unknown",
    });

internal sealed class AlarmStateJsonConverter() : ClosedStringEnumJsonConverter<AlarmState>(
    new Dictionary<AlarmState, string>
    {
        [AlarmState.Stopped] = "stopped",
        [AlarmState.Starting] = "starting",
        [AlarmState.On] = "on",
        [AlarmState.Break] = "break",
        [AlarmState.Stopping] = "stopping",
        [AlarmState.Unknown] = "unknown",
    });

internal sealed class IngressPathJsonConverter() : ClosedStringEnumJsonConverter<IngressPath>(
    new Dictionary<IngressPath, string>
    {
        [IngressPath.Lan] = "lan",
        [IngressPath.Remote] = "remote",
    });
