using System.Text.Json;
using System.Text.Json.Serialization;

namespace CameraSecurityDashboard.Contracts;

[JsonConverter(typeof(CommandOutcomeJsonConverter))]
public readonly record struct CommandOutcome
{
    private const string AcceptedValue = "accepted";
    private const string RejectedValue = "rejected";
    private const string ConflictedValue = "conflicted";
    private const string UnknownValue = "unknown";
    private const string PartiallyFailedValue = "partiallyFailed";

    public static CommandOutcome Accepted { get; } = new(AcceptedValue);

    public static CommandOutcome Rejected { get; } = new(RejectedValue);

    public static CommandOutcome Conflicted { get; } = new(ConflictedValue);

    public static CommandOutcome Unknown { get; } = new(UnknownValue);

    public static CommandOutcome PartiallyFailed { get; } = new(PartiallyFailedValue);

    public CommandOutcome(string value)
    {
        if (!IsAllowed(value))
        {
            throw new ArgumentException("The command outcome is not a recognized wire value.", nameof(value));
        }

        Value = value;
    }

    public string Value { get; }

    public override string ToString() => IsAllowed(Value)
        ? Value
        : throw new InvalidOperationException("The default command outcome has no wire value.");

    internal static bool IsAllowed(string? value) =>
        value is AcceptedValue or RejectedValue or ConflictedValue or UnknownValue or PartiallyFailedValue;
}

public sealed record CommandResponse<T>(CommandOutcome Outcome, T Payload);

internal sealed class CommandOutcomeJsonConverter : JsonConverter<CommandOutcome>
{
    public override CommandOutcome Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (!CommandOutcome.IsAllowed(value))
        {
            throw new JsonException("The command outcome is not a recognized wire value.");
        }

        return new(value!);
    }

    public override void Write(Utf8JsonWriter writer, CommandOutcome value, JsonSerializerOptions options)
    {
        if (!CommandOutcome.IsAllowed(value.Value))
        {
            throw new JsonException("The command outcome is not a recognized wire value.");
        }

        writer.WriteStringValue(value.Value);
    }
}
