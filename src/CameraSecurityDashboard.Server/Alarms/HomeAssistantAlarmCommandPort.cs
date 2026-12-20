using System.Net.Http.Json;
using System.Text.Json;
using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Application.Configuration;

namespace CameraSecurityDashboard.Server.Alarms;

/// <summary>
/// How one siren is started and stopped through Home Assistant. Vendor-neutral: a siren is any entity (switch, siren or
/// script) that a start service turns on and a stop service turns off.
/// </summary>
public sealed record SirenAction(
    string SirenId,
    string StartService,
    string StopService,
    string TargetEntity);

/// <summary>A Home Assistant service run for the whole alarm (for example an announcement), not tied to one siren.</summary>
public sealed record AlarmCompanionAction(string Service, string TargetEntity);

/// <summary>
/// The configured siren actions. Only these device-identity-verified mappings may be commanded. The first mapping is
/// Ring through ring-mqtt, whose switch turn_on/turn_off become Ring's cloud siren_on/siren_off on every call.
/// </summary>
public static class SirenActionMap
{
    public static IReadOnlyList<SirenAction> Sirens { get; } =
    [
        new("sample-camera-04", "switch/turn_on", "switch/turn_off", "switch.sample_camera_04_siren"),
        new("sample-camera-08", "switch/turn_on", "switch/turn_off", "switch.sample_camera_08_siren"),
    ];

    /// <summary>Run once when an alarm starts: the sample alert script.</summary>
    public static AlarmCompanionAction? Start { get; } = new("script/turn_on", "script.sample_alert");

    /// <summary>Run on every Stop and every automatic stop: the sample alert stop script.</summary>
    public static AlarmCompanionAction? Stop { get; } = new("script/turn_on", "script.sample_alert_stop");

    public static SirenAction? Find(string sirenId) =>
        Sirens.FirstOrDefault(siren => string.Equals(siren.SirenId, sirenId, StringComparison.Ordinal));
}

/// <summary>
/// ON requires enablement in the existing revisioned global configuration. OFF never reads configuration, so disabling a
/// mapped siren or a configuration failure cannot block Stop. A switch service cannot enforce duration: bounded physical
/// ON is an enablement/release prerequisite, not a timer synthesized here.
/// Success means Home Assistant accepted the service call. The switch state is not read: ring-client-api sets it locally
/// right after its request (not from Ring), so it cannot prove a siren started or went silent, and the single immediate
/// read it replaced turned an accepted ON into a false failure. Silence comes from Stop's repeated OFF.
/// </summary>
public sealed class HomeAssistantAlarmCommandPort(HttpClient http, IDashboardConfigurationStore configuration)
    : IAlarmCommandPort
{

    public IReadOnlyList<string> MappedSirens { get; } = [.. SirenActionMap.Sirens.Select(siren => siren.SirenId)];

    public async ValueTask<bool> SetAsync(
        string sirenId, bool enabled, TimeSpan? maximumOnDuration, CancellationToken cancellationToken)
    {
        var siren = SirenActionMap.Find(sirenId);
        if (siren is null || (enabled && maximumOnDuration != TimeSpan.FromSeconds(30))) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (enabled)
            {
                var current = await configuration.ReadAsync(timeout.Token);
                if (!current.Configuration.EnabledSirens.Contains(sirenId, StringComparer.Ordinal)) return false;
            }
            using var response = await http.PostAsJsonAsync(
                "services/" + (enabled ? siren.StartService : siren.StopService),
                new { entity_id = siren.TargetEntity }, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or
            JsonException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }


    public async ValueTask CompanionAsync(bool alarmActive, CancellationToken cancellationToken)
    {
        if ((alarmActive ? SirenActionMap.Start : SirenActionMap.Stop) is not { } action) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await http.PostAsJsonAsync(
                "services/" + action.Service, new { entity_id = action.TargetEntity }, timeout.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            // Announcements are best effort; they never block or fail a siren command.
        }
    }

}
