namespace CameraSecurityDashboard.Contracts;

public sealed record SequencedEvent<T>
{
    public SequencedEvent(long sequence, DateTimeOffset occurredAt, T payload)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        if (occurredAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The event timestamp must use the UTC offset.", nameof(occurredAt));
        }

        Sequence = sequence;
        OccurredAt = occurredAt;
        Payload = payload;
    }

    public long Sequence { get; }

    public DateTimeOffset OccurredAt { get; }

    public T Payload { get; }
}

internal sealed class SequencedEventActivityKindJsonConverter : System.Text.Json.Serialization.JsonConverter<SequencedEvent<ActivityKind>>
{
    public override SequencedEvent<ActivityKind> Read(
        ref System.Text.Json.Utf8JsonReader reader,
        Type typeToConvert,
        System.Text.Json.JsonSerializerOptions options)
    {
        if (reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
        {
            throw new System.Text.Json.JsonException("SequencedEvent must be a JSON object.");
        }

        long sequence = default;
        DateTimeOffset occurredAt = default;
        ActivityKind payload = default;
        var hasSequence = false;
        var hasOccurredAt = false;
        var hasPayload = false;

        while (reader.Read() && reader.TokenType != System.Text.Json.JsonTokenType.EndObject)
        {
            if (reader.TokenType != System.Text.Json.JsonTokenType.PropertyName)
            {
                throw new System.Text.Json.JsonException("SequencedEvent contains invalid JSON.");
            }

            var propertyName = reader.GetString();
            if (!reader.Read())
            {
                throw new System.Text.Json.JsonException("SequencedEvent contains incomplete JSON.");
            }

            if (string.Equals(propertyName, "sequence", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TokenType != System.Text.Json.JsonTokenType.Number || !reader.TryGetInt64(out sequence))
                {
                    throw new System.Text.Json.JsonException("SequencedEvent sequence must be an integer.");
                }

                hasSequence = true;
            }
            else if (string.Equals(propertyName, "occurredAt", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TokenType != System.Text.Json.JsonTokenType.String || !reader.TryGetDateTimeOffset(out occurredAt))
                {
                    throw new System.Text.Json.JsonException("SequencedEvent occurredAt must be a timestamp.");
                }

                hasOccurredAt = true;
            }
            else if (string.Equals(propertyName, "payload", StringComparison.OrdinalIgnoreCase))
            {
                payload = System.Text.Json.JsonSerializer.Deserialize(ref reader, ContractJsonContext.Default.ActivityKind);
                hasPayload = true;
            }
            else
            {
                reader.Skip();
            }
        }

        if (!hasSequence || !hasOccurredAt || !hasPayload)
        {
            throw new System.Text.Json.JsonException("SequencedEvent requires sequence, occurredAt, and payload.");
        }

        if (sequence < 0 || occurredAt.Offset != TimeSpan.Zero)
        {
            throw new System.Text.Json.JsonException("SequencedEvent sequence must be non-negative and occurredAt must use UTC offset.");
        }

        return new(sequence, occurredAt, payload);
    }

    public override void Write(
        System.Text.Json.Utf8JsonWriter writer,
        SequencedEvent<ActivityKind> value,
        System.Text.Json.JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("sequence", value.Sequence);
        writer.WriteString("occurredAt", value.OccurredAt);
        writer.WritePropertyName("payload");
        System.Text.Json.JsonSerializer.Serialize(writer, value.Payload, ContractJsonContext.Default.ActivityKind);
        writer.WriteEndObject();
    }
}
