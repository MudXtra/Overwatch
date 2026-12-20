namespace CameraSecurityDashboard.Application.Alarms;

public static class SirenDisplayRegistry
{
    private static readonly Dictionary<string, string> Names =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sample-camera-04"] = "Sample Camera 04 Siren",
            ["sample-camera-08"] = "Sample Camera 08 Siren",
            ["demo-siren"] = "Demo Siren",
        };

    public static bool TryGetDisplayName(string sirenId, out string displayName) =>
        Names.TryGetValue(sirenId, out displayName!);
}
