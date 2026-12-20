using System.Text.Json;
using System.Text.Json.Serialization;

namespace CameraSecurityDashboard.Contracts;

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    RespectRequiredConstructorParameters = true,
    Converters = [typeof(SequencedEventActivityKindJsonConverter)])]
[JsonSerializable(typeof(CameraId))]
[JsonSerializable(typeof(IncidentId))]
[JsonSerializable(typeof(AlarmSessionId))]
[JsonSerializable(typeof(AppInstallationId))]
[JsonSerializable(typeof(ActivityKind))]
[JsonSerializable(typeof(MediaTruthState))]
[JsonSerializable(typeof(AlarmState))]
[JsonSerializable(typeof(IngressPath))]
[JsonSerializable(typeof(CommandOutcome))]
[JsonSerializable(typeof(ConfigurationRevision))]
[JsonSerializable(typeof(HttpEntityTag))]
[JsonSerializable(typeof(SequencedEvent<ActivityKind>))]
[JsonSerializable(typeof(CommandResponse<ConfigurationRevision>))]
public sealed partial class ContractJsonContext : JsonSerializerContext;
