namespace CameraSecurityDashboard.CompatibilityProbe;

public enum ProbeMode
{
    Live,
    Fixture,
}

public sealed record ProbeOptions(ProbeMode Mode, string? InputPath, string OutputPath)
{
    private const string ErrorMessage = "Invalid probe arguments. Use 'live --output <path>' or 'fixture --input <path> --output <path>'.";

    public static ProbeOptions Parse(string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Length == 3
            && arguments[0] == "live"
            && arguments[1] == "--output"
            && !string.IsNullOrWhiteSpace(arguments[2]))
        {
            return new ProbeOptions(ProbeMode.Live, null, arguments[2]);
        }

        if (arguments.Length == 5
            && arguments[0] == "fixture"
            && arguments[1] == "--input"
            && !string.IsNullOrWhiteSpace(arguments[2])
            && arguments[3] == "--output"
            && !string.IsNullOrWhiteSpace(arguments[4]))
        {
            return new ProbeOptions(ProbeMode.Fixture, arguments[2], arguments[4]);
        }

        throw new ArgumentException(ErrorMessage);
    }
}
