using System.Text.Json;
using System.Text.Json.Serialization;

namespace CameraSecurityDashboard.Contracts;

[JsonConverter(typeof(CameraIdJsonConverter))]
public readonly record struct CameraId
{
    public CameraId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    public string Value { get; }

    public override string ToString() => !string.IsNullOrWhiteSpace(Value)
        ? Value
        : throw new InvalidOperationException("The default camera identifier has no wire value.");
}

[JsonConverter(typeof(IncidentIdJsonConverter))]
public readonly record struct IncidentId
{
    public IncidentId(Guid value)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(value, Guid.Empty);
        Value = value;
    }

    public Guid Value { get; }

    public override string ToString() => Value != Guid.Empty
        ? Value.ToString("D")
        : throw new InvalidOperationException("The default incident identifier has no wire value.");
}

[JsonConverter(typeof(AlarmSessionIdJsonConverter))]
public readonly record struct AlarmSessionId
{
    public AlarmSessionId(Guid value)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(value, Guid.Empty);
        Value = value;
    }

    public Guid Value { get; }

    public override string ToString() => Value != Guid.Empty
        ? Value.ToString("D")
        : throw new InvalidOperationException("The default alarm session identifier has no wire value.");
}

[JsonConverter(typeof(AppInstallationIdJsonConverter))]
public readonly record struct AppInstallationId
{
    public AppInstallationId(Guid value)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(value, Guid.Empty);
        Value = value;
    }

    public Guid Value { get; }

    public override string ToString() => Value != Guid.Empty
        ? Value.ToString("D")
        : throw new InvalidOperationException("The default app installation identifier has no wire value.");
}

internal sealed class CameraIdJsonConverter : JsonConverter<CameraId>
{
    public override CameraId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new JsonException("CameraId must be a non-empty string.");
        }

        return new(value);
    }

    public override void Write(Utf8JsonWriter writer, CameraId value, JsonSerializerOptions options)
    {
        if (string.IsNullOrWhiteSpace(value.Value))
        {
            throw new JsonException("CameraId must not be empty.");
        }

        writer.WriteStringValue(value.Value);
    }
}

internal sealed class IncidentIdJsonConverter : JsonConverter<IncidentId>
{
    public override IncidentId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !reader.TryGetGuid(out var value) || value == Guid.Empty)
        {
            throw new JsonException("IncidentId must be a non-empty GUID string.");
        }

        return new(value);
    }

    public override void Write(Utf8JsonWriter writer, IncidentId value, JsonSerializerOptions options)
    {
        if (value.Value == Guid.Empty)
        {
            throw new JsonException("IncidentId must not be empty.");
        }

        writer.WriteStringValue(value.Value);
    }
}

internal sealed class AlarmSessionIdJsonConverter : JsonConverter<AlarmSessionId>
{
    public override AlarmSessionId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !reader.TryGetGuid(out var value) || value == Guid.Empty)
        {
            throw new JsonException("AlarmSessionId must be a non-empty GUID string.");
        }

        return new(value);
    }

    public override void Write(Utf8JsonWriter writer, AlarmSessionId value, JsonSerializerOptions options)
    {
        if (value.Value == Guid.Empty)
        {
            throw new JsonException("AlarmSessionId must not be empty.");
        }

        writer.WriteStringValue(value.Value);
    }
}

internal sealed class AppInstallationIdJsonConverter : JsonConverter<AppInstallationId>
{
    public override AppInstallationId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !reader.TryGetGuid(out var value) || value == Guid.Empty)
        {
            throw new JsonException("AppInstallationId must be a non-empty GUID string.");
        }

        return new(value);
    }

    public override void Write(Utf8JsonWriter writer, AppInstallationId value, JsonSerializerOptions options)
    {
        if (value.Value == Guid.Empty)
        {
            throw new JsonException("AppInstallationId must not be empty.");
        }

        writer.WriteStringValue(value.Value);
    }
}
