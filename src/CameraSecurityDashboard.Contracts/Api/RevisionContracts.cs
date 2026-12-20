using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Http.Headers;

namespace CameraSecurityDashboard.Contracts;

[JsonConverter(typeof(ConfigurationRevisionJsonConverter))]
public readonly record struct ConfigurationRevision
{
    public ConfigurationRevision(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        Value = value;
    }

    public long Value { get; }

    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

[JsonConverter(typeof(HttpEntityTagJsonConverter))]
public readonly record struct HttpEntityTag
{
    public HttpEntityTag(string value)
    {
        if (!IsValidStrongTag(value))
        {
            throw new ArgumentException("The value must be a valid strong quoted HTTP entity-tag.", nameof(value));
        }

        Value = value;
    }

    public string Value { get; }

    public override string ToString() => IsValidStrongTag(Value)
        ? Value
        : throw new InvalidOperationException("The default HTTP entity-tag has no wire value.");

    internal static bool IsValidStrongTag(string? value)
    {
        if (!EntityTagHeaderValue.TryParse(value, out var entityTag) || entityTag.IsWeak || value is null)
        {
            return false;
        }

        foreach (var character in value.AsSpan(1, value.Length - 2))
        {
            if (character != '!' && (character < '#' || character > '~') && character < '\u0080')
            {
                return false;
            }
        }

        return true;
    }
}

internal sealed class ConfigurationRevisionJsonConverter : JsonConverter<ConfigurationRevision>
{
    public override ConfigurationRevision Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var value) || value < 0)
        {
            throw new JsonException("ConfigurationRevision must be a non-negative integer.");
        }

        return new(value);
    }

    public override void Write(Utf8JsonWriter writer, ConfigurationRevision value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value.Value);
}

internal sealed class HttpEntityTagJsonConverter : JsonConverter<HttpEntityTag>
{
    public override HttpEntityTag Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (!HttpEntityTag.IsValidStrongTag(value))
        {
            throw new JsonException("HttpEntityTag must be a valid strong quoted HTTP entity-tag.");
        }

        return new(value!);
    }

    public override void Write(Utf8JsonWriter writer, HttpEntityTag value, JsonSerializerOptions options)
    {
        if (!HttpEntityTag.IsValidStrongTag(value.Value))
        {
            throw new JsonException("HttpEntityTag must be a valid strong quoted HTTP entity-tag.");
        }

        writer.WriteStringValue(value.Value);
    }
}
