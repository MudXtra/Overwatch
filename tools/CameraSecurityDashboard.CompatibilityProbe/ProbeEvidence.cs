using System.Text.Json;

namespace CameraSecurityDashboard.CompatibilityProbe;

public enum EvidenceKind
{
    SyntheticFixture,
    Live,
}

public sealed record ProbeEvidence(
    DateTimeOffset CollectedAtUtc,
    string HomeAssistantVersion,
    IntegrationEvidence[] Integrations,
    CameraEvidence[] Cameras,
    AuthenticationEvidence Authentication);

public sealed record IntegrationEvidence(
    string Provider,
    string Domain,
    string Version,
    bool Available);

public sealed record CameraEvidence(
    string Id,
    string Name,
    string Provider,
    string Availability,
    string Events,
    string Snapshot,
    string Stream,
    string Siren,
    string BoundedDurationWatchdog);

public sealed record AuthenticationEvidence(
    string Mechanism,
    bool AdministratorClaimPropagated,
    bool AuthenticatedWebSocketClosed,
    bool RevocationRejectedToken);

public static class ProbeEvidenceJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public static ProbeEvidence Read(string json) =>
        JsonSerializer.Deserialize<ProbeEvidence>(json, Options)
        ?? throw new InvalidOperationException("The probe evidence document was empty.");
}

public static class ApprovedCameraCatalog
{
    public static readonly (string Id, string Name)[] All =
    [
        ("sample-camera-01", "Sample Camera 01"),
        ("sample-camera-02", "Sample Camera 02"),
        ("sample-camera-03", "Sample Camera 03"),
        ("sample-camera-04", "Sample Camera 04"),
        ("sample-camera-05", "Sample Camera 05"),
        ("sample-camera-06", "Sample Camera 06"),
        ("sample-camera-07", "Sample Camera 07"),
        ("sample-camera-08", "Sample Camera 08"),
    ];
}
