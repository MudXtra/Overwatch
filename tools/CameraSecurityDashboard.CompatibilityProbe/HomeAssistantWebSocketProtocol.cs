using System.Text.Json;

namespace CameraSecurityDashboard.CompatibilityProbe;

public sealed record CurrentUserEvidence(bool IsAdministrator, bool IsOwner);

public static class HomeAssistantWebSocketProtocol
{
    public static CurrentUserEvidence ParseCurrentUserResult(string json, int expectedId)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("id", out var id)
            || id.GetInt32() != expectedId
            || !root.TryGetProperty("type", out var type)
            || type.GetString() != "result"
            || !root.TryGetProperty("success", out var success)
            || !success.GetBoolean()
            || !root.TryGetProperty("result", out var result)
            || !result.TryGetProperty("is_admin", out var isAdministrator)
            || !result.TryGetProperty("is_owner", out var isOwner))
        {
            throw new InvalidOperationException("Home Assistant did not return a successful current-user role result.");
        }

        return new CurrentUserEvidence(isAdministrator.GetBoolean(), isOwner.GetBoolean());
    }
}
