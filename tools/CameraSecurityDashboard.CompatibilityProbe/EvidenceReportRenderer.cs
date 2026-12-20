using System.Text;
using System.Globalization;

namespace CameraSecurityDashboard.CompatibilityProbe;

public static class EvidenceReportRenderer
{
    public static string Render(ProbeEvidence evidence, EvidenceKind kind)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        Validate(evidence);

        var builder = new StringBuilder();
        builder.AppendLine("# Home Assistant compatibility evidence");
        builder.AppendLine();
        builder.AppendLine(kind == EvidenceKind.Live
            ? "> Sanitized live evidence. Raw responses, credentials, identity values, tokens, cookies, authorization codes, and private upstream URLs are intentionally not retained."
            : "> Synthetic fixture evidence only. This proves probe safety and report shape; it is not live acceptance evidence.");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"- Collected (UTC): `{evidence.CollectedAtUtc:O}`");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- Home Assistant: `{NormalizeVersion(evidence.HomeAssistantVersion)}`");
        builder.AppendLine();
        builder.AppendLine("## Installed integration capabilities");
        builder.AppendLine();
        builder.AppendLine("| Provider | Domain | Version basis | Available |");
        builder.AppendLine("|---|---|---|---|");
        foreach (var integration in evidence.Integrations)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {Escape(integration.Provider)} | `{Escape(integration.Domain)}` | {NormalizeVersionBasis(integration.Version)} | {YesNo(integration.Available)} |");
        }

        builder.AppendLine();
        builder.AppendLine("## Approved camera mapping");
        builder.AppendLine();
        builder.AppendLine("| Camera | Provider | Availability | Events | Snapshot | Stream | Siren | Bounded duration/watchdog |");
        builder.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var camera in evidence.Cameras)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {Escape(camera.Name)} (`{Escape(camera.Id)}`) | {Escape(camera.Provider)} | {Escape(camera.Availability)} | {Escape(camera.Events)} | {Escape(camera.Snapshot)} | {Escape(camera.Stream)} | {Escape(camera.Siren)} | {Escape(camera.BoundedDurationWatchdog)} |");
        }

        builder.AppendLine();
        builder.AppendLine("## Authentication and session boundary");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"- Mechanism: {Escape(evidence.Authentication.Mechanism)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- Home Assistant administrator claim propagated: **{YesNo(evidence.Authentication.AdministratorClaimPropagated)}**");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- Authenticated Home Assistant WebSocket closed before refresh-token revocation: **{YesNo(evidence.Authentication.AuthenticatedWebSocketClosed)}**");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- Revocation caused the disposable token to be rejected: **{YesNo(evidence.Authentication.RevocationRejectedToken)}**");
        builder.AppendLine("- Application-cookie issuance and logout/invalidation remain future Slice 6 implementation; they were not exercised by this probe.");

        return builder.ToString();
    }

    private static void Validate(ProbeEvidence evidence)
    {
        var actual = evidence.Cameras.Select(camera => (camera.Id, camera.Name)).ToArray();
        if (!actual.SequenceEqual(ApprovedCameraCatalog.All))
        {
            throw new InvalidOperationException("Evidence must account for all eight approved cameras in canonical order.");
        }

        if (string.IsNullOrWhiteSpace(evidence.HomeAssistantVersion)
            || evidence.Integrations.Length == 0
            || evidence.Cameras.Any(camera =>
                string.IsNullOrWhiteSpace(camera.Provider)
                || string.IsNullOrWhiteSpace(camera.Availability)
                || string.IsNullOrWhiteSpace(camera.Events)
                || string.IsNullOrWhiteSpace(camera.Snapshot)
                || string.IsNullOrWhiteSpace(camera.Stream)
                || string.IsNullOrWhiteSpace(camera.Siren)
                || string.IsNullOrWhiteSpace(camera.BoundedDurationWatchdog))
            || string.IsNullOrWhiteSpace(evidence.Authentication.Mechanism))
        {
            throw new InvalidOperationException("Evidence contains an incomplete required field.");
        }
    }

    private static string Escape(string value) =>
        value.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static string NormalizeVersionBasis(string value)
    {
        const string corePrefix = "Home Assistant Core ";
        if (value.StartsWith(corePrefix, StringComparison.Ordinal))
        {
            var normalizedCoreVersion = NormalizeVersion(value[corePrefix.Length..]);
            return normalizedCoreVersion == "version unavailable"
                ? normalizedCoreVersion
                : corePrefix + normalizedCoreVersion;
        }

        return NormalizeVersion(value);
    }

    private static string NormalizeVersion(string value) =>
        value.Length is > 0 and <= 64
        && value.All(character =>
            character is >= '0' and <= '9'
            or >= 'A' and <= 'Z'
            or >= 'a' and <= 'z'
            or '.' or '-' or '_' or '+')
            ? value
            : "version unavailable";

    private static string YesNo(bool value) => value ? "Yes" : "No";
}
