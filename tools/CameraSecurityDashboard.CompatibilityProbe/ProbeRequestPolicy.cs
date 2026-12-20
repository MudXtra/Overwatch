namespace CameraSecurityDashboard.CompatibilityProbe;

public static class ProbeRequestPolicy
{
    private static readonly HashSet<string> MetadataPaths = new(StringComparer.Ordinal)
    {
        "/api/",
        "/api/config",
        "/api/states",
        "/api/services",
    };

    private static readonly HashSet<string> WebSocketCommands = new(StringComparer.Ordinal)
    {
        "auth/current_user",
        "config/entity_registry/list",
        "config/device_registry/list",
        "config_entries/get",
    };

    public static bool IsAllowedMetadataRequest(HttpMethod method, string path) =>
        method == HttpMethod.Get
        && IsRelativePath(path)
        && MetadataPaths.Contains(path);

    public static bool IsAllowedAuthenticationRequest(HttpMethod method, string path) =>
        method == HttpMethod.Post
        && IsRelativePath(path)
        && (path is "/auth/login_flow" or "/auth/token" or "/auth/revoke"
            || path.StartsWith("/auth/login_flow/", StringComparison.Ordinal)
                && path.Length > "/auth/login_flow/".Length
                && !path["/auth/login_flow/".Length..].Contains('/', StringComparison.Ordinal));

    public static bool IsAllowedWebSocketCommand(string command) =>
        !string.IsNullOrWhiteSpace(command)
        && WebSocketCommands.Contains(command);

    private static bool IsRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && path[0] == '/'
        && Uri.TryCreate(path, UriKind.Relative, out _)
        && !path.Contains('?', StringComparison.Ordinal)
        && !path.Contains('#', StringComparison.Ordinal);
}
