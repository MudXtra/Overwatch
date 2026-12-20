using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CameraSecurityDashboard.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace CameraSecurityDashboard.Application.Tests;

public sealed class ContractSerializationTests
{
    public static TheoryData<Func<object>> InvalidIdentifiers => new()
    {
        { () => new CameraId(null!) },
        { () => new CameraId(string.Empty) },
        { () => new CameraId("   ") },
        { () => new IncidentId(Guid.Empty) },
        { () => new AlarmSessionId(Guid.Empty) },
        { () => new AppInstallationId(Guid.Empty) },
    };

    public static TheoryData<CommandOutcome, string> CommandOutcomes => new()
    {
        { CommandOutcome.Accepted, "\"accepted\"" },
        { CommandOutcome.Rejected, "\"rejected\"" },
        { CommandOutcome.Conflicted, "\"conflicted\"" },
        { CommandOutcome.Unknown, "\"unknown\"" },
        { CommandOutcome.PartiallyFailed, "\"partiallyFailed\"" },
    };

    [Theory]
    [MemberData(nameof(InvalidIdentifiers))]
    public void IdentifiersRejectInvalidValues(Func<object> create)
    {
        _ = Assert.ThrowsAny<ArgumentException>(create);
    }

    [Fact]
    public void IdentifiersAreOpaqueJsonValuesAndRoundTrip()
    {
        var cameraId = RoundTrip(new CameraId("sample-camera-01"), ContractJsonContext.Default.CameraId);
        var incidentId = RoundTrip(new IncidentId(Guid.Parse("8ec02aeb-6b89-4165-925b-a422f954fe73")), ContractJsonContext.Default.IncidentId);
        var alarmSessionId = RoundTrip(new AlarmSessionId(Guid.Parse("5155970e-43e2-4fb7-8e90-047803fe4697")), ContractJsonContext.Default.AlarmSessionId);
        var installationId = RoundTrip(new AppInstallationId(Guid.Parse("03e43eed-82ea-448e-9748-31d45dc91b45")), ContractJsonContext.Default.AppInstallationId);

        Assert.Equal("\"sample-camera-01\"", cameraId.Json);
        Assert.Equal("sample-camera-01", cameraId.Value.Value);
        Assert.Equal("sample-camera-01", cameraId.Value.ToString());
        Assert.Equal("\"8ec02aeb-6b89-4165-925b-a422f954fe73\"", incidentId.Json);
        Assert.Equal(Guid.Parse("8ec02aeb-6b89-4165-925b-a422f954fe73"), incidentId.Value.Value);
        Assert.Equal("8ec02aeb-6b89-4165-925b-a422f954fe73", incidentId.Value.ToString());
        Assert.Equal("\"5155970e-43e2-4fb7-8e90-047803fe4697\"", alarmSessionId.Json);
        Assert.Equal(Guid.Parse("5155970e-43e2-4fb7-8e90-047803fe4697"), alarmSessionId.Value.Value);
        Assert.Equal("5155970e-43e2-4fb7-8e90-047803fe4697", alarmSessionId.Value.ToString());
        Assert.Equal("\"03e43eed-82ea-448e-9748-31d45dc91b45\"", installationId.Json);
        Assert.Equal(Guid.Parse("03e43eed-82ea-448e-9748-31d45dc91b45"), installationId.Value.Value);
        Assert.Equal("03e43eed-82ea-448e-9748-31d45dc91b45", installationId.Value.ToString());
    }

    [Theory]
    [InlineData(ActivityKind.Doorbell, "\"doorbell\"")]
    [InlineData(ActivityKind.Person, "\"person\"")]
    [InlineData(ActivityKind.Vehicle, "\"vehicle\"")]
    [InlineData(ActivityKind.GenericMotion, "\"genericMotion\"")]
    public void ActivityKindHasStableStringJson(ActivityKind value, string expectedJson) =>
        Assert.Equal(expectedJson, JsonSerializer.Serialize(value, ContractJsonContext.Default.ActivityKind));

    [Theory]
    [InlineData(MediaTruthState.Live, "\"live\"")]
    [InlineData(MediaTruthState.Snapshot, "\"snapshot\"")]
    [InlineData(MediaTruthState.Reconnecting, "\"reconnecting\"")]
    [InlineData(MediaTruthState.Offline, "\"offline\"")]
    [InlineData(MediaTruthState.Unknown, "\"unknown\"")]
    public void MediaTruthStateHasStableStringJson(MediaTruthState value, string expectedJson) =>
        Assert.Equal(expectedJson, JsonSerializer.Serialize(value, ContractJsonContext.Default.MediaTruthState));

    [Theory]
    [InlineData(AlarmState.Stopped, "\"stopped\"")]
    [InlineData(AlarmState.Starting, "\"starting\"")]
    [InlineData(AlarmState.On, "\"on\"")]
    [InlineData(AlarmState.Break, "\"break\"")]
    [InlineData(AlarmState.Stopping, "\"stopping\"")]
    [InlineData(AlarmState.Unknown, "\"unknown\"")]
    public void AlarmStateHasStableStringJson(AlarmState value, string expectedJson) =>
        Assert.Equal(expectedJson, JsonSerializer.Serialize(value, ContractJsonContext.Default.AlarmState));

    [Theory]
    [InlineData(IngressPath.Lan, "\"lan\"")]
    [InlineData(IngressPath.Remote, "\"remote\"")]
    public void IngressPathHasStableStringJson(IngressPath value, string expectedJson) =>
        Assert.Equal(expectedJson, JsonSerializer.Serialize(value, ContractJsonContext.Default.IngressPath));

    [Fact]
    public void UndefinedEnumValuesCannotCrossTheWire()
    {
        Assert.Multiple(
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("0", ContractJsonContext.Default.ActivityKind)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize((ActivityKind)99, ContractJsonContext.Default.ActivityKind)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("99", ContractJsonContext.Default.ActivityKind)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"Doorbell\"", ContractJsonContext.Default.ActivityKind)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("0", ContractJsonContext.Default.MediaTruthState)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize((MediaTruthState)99, ContractJsonContext.Default.MediaTruthState)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("99", ContractJsonContext.Default.MediaTruthState)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"Live\"", ContractJsonContext.Default.MediaTruthState)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("0", ContractJsonContext.Default.AlarmState)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize((AlarmState)99, ContractJsonContext.Default.AlarmState)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("99", ContractJsonContext.Default.AlarmState)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"Stopped\"", ContractJsonContext.Default.AlarmState)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("0", ContractJsonContext.Default.IngressPath)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize((IngressPath)99, ContractJsonContext.Default.IngressPath)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("99", ContractJsonContext.Default.IngressPath)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"Lan\"", ContractJsonContext.Default.IngressPath)));
    }

    [Fact]
    public void DefaultEnumValuesFailClosed()
    {
        Assert.Multiple(
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(ActivityKind), ContractJsonContext.Default.ActivityKind)),
            () => Assert.Equal("\"unknown\"", JsonSerializer.Serialize(default(MediaTruthState), ContractJsonContext.Default.MediaTruthState)),
            () => Assert.Equal("\"unknown\"", JsonSerializer.Serialize(default(AlarmState), ContractJsonContext.Default.AlarmState)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(IngressPath), ContractJsonContext.Default.IngressPath)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize(
                new SequencedEvent<ActivityKind>(0, DateTimeOffset.UnixEpoch, default),
                ContractJsonContext.Default.SequencedEventActivityKind)));
    }

    [Fact]
    public void SequencedEventAcceptsUtcAndRoundTrips()
    {
        var expected = new SequencedEvent<ActivityKind>(7, new DateTimeOffset(2026, 8, 15, 12, 30, 0, TimeSpan.Zero), ActivityKind.Person);

        var result = RoundTrip(expected, ContractJsonContext.Default.SequencedEventActivityKind);

        Assert.Equal(expected, result.Value);
        Assert.Equal("{\"sequence\":7,\"occurredAt\":\"2026-08-15T12:30:00+00:00\",\"payload\":\"person\"}", result.Json);
    }

    [Fact]
    public void SequencedEventRejectsNegativeSequence() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new SequencedEvent<ActivityKind>(-1, DateTimeOffset.UtcNow, ActivityKind.Person));

    [Fact]
    public void SequencedEventRejectsNonUtcOffset() =>
        Assert.Throws<ArgumentException>(() => new SequencedEvent<ActivityKind>(0, new DateTimeOffset(2026, 8, 15, 12, 30, 0, TimeSpan.FromHours(-4)), ActivityKind.Person));

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"occurredAt\":\"2026-08-15T12:30:00+00:00\",\"payload\":\"person\"}")]
    [InlineData("{\"sequence\":7,\"payload\":\"person\"}")]
    [InlineData("{\"sequence\":7,\"occurredAt\":\"2026-08-15T12:30:00+00:00\"}")]
    public void SequencedEventRejectsMissingConstructorMembers(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ContractJsonContext.Default.SequencedEventActivityKind));

    [Theory]
    [InlineData("{\"sequence\":-1,\"occurredAt\":\"2026-08-15T12:30:00+00:00\",\"payload\":\"person\"}")]
    [InlineData("{\"sequence\":7,\"occurredAt\":\"2026-08-15T12:30:00-04:00\",\"payload\":\"person\"}")]
    public void MalformedSequencedEventReadsAsJsonError(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ContractJsonContext.Default.SequencedEventActivityKind));

    [Fact]
    public void ConfigurationRevisionValidatesAndRoundTrips()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConfigurationRevision(-1));

        var result = RoundTrip(new ConfigurationRevision(42), ContractJsonContext.Default.ConfigurationRevision);

        Assert.Equal("42", result.Json);
        Assert.Equal(42, result.Value.Value);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("\"1\"")]
    [InlineData("1.5")]
    public void MalformedConfigurationRevisionReadsAsJsonError(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ContractJsonContext.Default.ConfigurationRevision));

    [Theory]
    [InlineData("")]
    [InlineData("revision-1")]
    [InlineData("W/\"revision-1\"")]
    [InlineData("\"revision 1\"")]
    public void HttpEntityTagRejectsInvalidStrongTag(string value) =>
        Assert.Throws<ArgumentException>(() => new HttpEntityTag(value));

    [Fact]
    public void HttpEntityTagRoundTripsAsOpaqueString()
    {
        var result = RoundTrip(new HttpEntityTag("\"revision-42\""), ContractJsonContext.Default.HttpEntityTag);

        Assert.Equal("\"\\u0022revision-42\\u0022\"", result.Json);
        Assert.Equal("\"revision-42\"", result.Value.Value);
        Assert.Equal("\"revision-42\"", result.Value.ToString());
    }

    [Fact]
    public void DefaultIdentifiersAndEntityTagCannotCrossTheWire()
    {
        Assert.Multiple(
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(CameraId), ContractJsonContext.Default.CameraId)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(IncidentId), ContractJsonContext.Default.IncidentId)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(AlarmSessionId), ContractJsonContext.Default.AlarmSessionId)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(AppInstallationId), ContractJsonContext.Default.AppInstallationId)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(HttpEntityTag), ContractJsonContext.Default.HttpEntityTag)));
    }

    [Fact]
    public void MalformedIdentifiersAndEntityTagReadAsJsonErrors()
    {
        Assert.Multiple(
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("null", ContractJsonContext.Default.CameraId)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"\"", ContractJsonContext.Default.CameraId)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"00000000-0000-0000-0000-000000000000\"", ContractJsonContext.Default.IncidentId)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"00000000-0000-0000-0000-000000000000\"", ContractJsonContext.Default.AlarmSessionId)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"00000000-0000-0000-0000-000000000000\"", ContractJsonContext.Default.AppInstallationId)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"not-an-etag\"", ContractJsonContext.Default.HttpEntityTag)));
    }

    [Theory]
    [MemberData(nameof(CommandOutcomes))]
    public void CommandOutcomeHasStableStringJson(CommandOutcome value, string expectedJson)
    {
        var result = RoundTrip(value, ContractJsonContext.Default.CommandOutcome);

        Assert.Equal(expectedJson, result.Json);
        Assert.Equal(value, result.Value);
        Assert.Equal(value.Value, result.Value.ToString());
    }

    [Fact]
    public void CommandOutcomeRejectsInvalidWireValue() =>
        Assert.Multiple(
            () => Assert.Throws<ArgumentException>(() => new CommandOutcome("invalid")),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("null", ContractJsonContext.Default.CommandOutcome)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("\"invalid\"", ContractJsonContext.Default.CommandOutcome)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("1", ContractJsonContext.Default.CommandOutcome)),
            () => Assert.Throws<JsonException>(() => JsonSerializer.Serialize(default(CommandOutcome), ContractJsonContext.Default.CommandOutcome)));

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"payload\":0}")]
    [InlineData("{\"outcome\":\"accepted\"}")]
    public void CommandResponseRejectsMissingConstructorMembers(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, ContractJsonContext.Default.CommandResponseConfigurationRevision));

    [Fact]
    public void CommandResponseRoundTripsWithStableClientServerBytes()
    {
        var response = new CommandResponse<ConfigurationRevision>(CommandOutcome.Conflicted, new ConfigurationRevision(9));

        var serverBytes = JsonSerializer.SerializeToUtf8Bytes(response, ContractJsonContext.Default.CommandResponseConfigurationRevision);
        var clientValue = JsonSerializer.Deserialize(serverBytes, ContractJsonContext.Default.CommandResponseConfigurationRevision);
        var clientBytes = JsonSerializer.SerializeToUtf8Bytes(clientValue, ContractJsonContext.Default.CommandResponseConfigurationRevision);

        Assert.Equal(response, clientValue);
        Assert.Equal(serverBytes, clientBytes);
        Assert.Equal("{\"outcome\":\"conflicted\",\"payload\":9}", Encoding.UTF8.GetString(clientBytes));
    }

    [Fact]
    public void ProblemDetailsExtensionKeysAreStableAndSerialize()
    {
        Assert.Equal("commandOutcome", ProblemDetailsExtensionKeys.CommandOutcome);
        Assert.Equal("expectedRevision", ProblemDetailsExtensionKeys.ExpectedRevision);
        Assert.Equal("currentRevision", ProblemDetailsExtensionKeys.CurrentRevision);
        Assert.Equal("errorCode", ProblemDetailsExtensionKeys.ErrorCode);

        var problem = new ProblemDetails { Title = "Conflict", Status = 409 };
        problem.Extensions[ProblemDetailsExtensionKeys.CommandOutcome] = CommandOutcome.Conflicted.Value;
        problem.Extensions[ProblemDetailsExtensionKeys.ExpectedRevision] = 3L;
        problem.Extensions[ProblemDetailsExtensionKeys.CurrentRevision] = 4L;
        problem.Extensions[ProblemDetailsExtensionKeys.ErrorCode] = "configuration_revision_conflict";

        var json = JsonSerializer.Serialize(problem, ProblemDetailsJsonContext.Default.ProblemDetails);
        using var document = JsonDocument.Parse(json);

        Assert.Equal("conflicted", document.RootElement.GetProperty("commandOutcome").GetString());
        Assert.Equal(3, document.RootElement.GetProperty("expectedRevision").GetInt64());
        Assert.Equal(4, document.RootElement.GetProperty("currentRevision").GetInt64());
        Assert.Equal("configuration_revision_conflict", document.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public void ClientAndServerContractBytesAreCompatibleThroughTheSameGeneratedContext()
    {
        var value = new SequencedEvent<ActivityKind>(12, new DateTimeOffset(2026, 8, 15, 14, 0, 0, TimeSpan.Zero), ActivityKind.Vehicle);

        var serverBytes = JsonSerializer.SerializeToUtf8Bytes(value, ContractJsonContext.Default.SequencedEventActivityKind);
        var clientValue = JsonSerializer.Deserialize(serverBytes, ContractJsonContext.Default.SequencedEventActivityKind);
        var clientBytes = JsonSerializer.SerializeToUtf8Bytes(clientValue, ContractJsonContext.Default.SequencedEventActivityKind);

        Assert.Equal(serverBytes, clientBytes);
        Assert.Equal("{\"sequence\":12,\"occurredAt\":\"2026-08-15T14:00:00+00:00\",\"payload\":\"vehicle\"}", Encoding.UTF8.GetString(clientBytes));
    }

    [Fact]
    public void InvalidDefaultContractValuesCannotBeFormatted() =>
        Assert.Multiple(
            () => Assert.Throws<InvalidOperationException>(() => default(CameraId).ToString()),
            () => Assert.Throws<InvalidOperationException>(() => default(IncidentId).ToString()),
            () => Assert.Throws<InvalidOperationException>(() => default(AlarmSessionId).ToString()),
            () => Assert.Throws<InvalidOperationException>(() => default(AppInstallationId).ToString()),
            () => Assert.Throws<InvalidOperationException>(() => default(HttpEntityTag).ToString()),
            () => Assert.Throws<InvalidOperationException>(() => default(CommandOutcome).ToString()));

    private static (string Json, T Value) RoundTrip<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        return (json, JsonSerializer.Deserialize(json, typeInfo)!);
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(string))]
internal sealed partial class ProblemDetailsJsonContext : JsonSerializerContext;
