using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CameraSecurityDashboard.CompatibilityProbe;

public sealed class HomeAssistantWebSocketClient(Uri homeAssistantOrigin) :
    IHomeAssistantSessionProbe,
    IHomeAssistantRegistryProbe
{
    private const int MaximumMessageBytes = 4 * 1024 * 1024;
    private readonly Uri webSocketUri = CreateWebSocketUri(homeAssistantOrigin);

    public async Task<CurrentUserSessionEvidence> ProbeAndCloseAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var socket = await ConnectAuthenticatedAsync(accessToken, cancellationToken).ConfigureAwait(false);
        const int commandId = 1;
        await SendCommandAsync(socket, commandId, "auth/current_user", cancellationToken).ConfigureAwait(false);
        var response = await ReceiveTextAsync(socket, cancellationToken).ConfigureAwait(false);
        var currentUser = HomeAssistantWebSocketProtocol.ParseCurrentUserResult(response, commandId);
        await CloseAsync(socket, cancellationToken).ConfigureAwait(false);
        return new CurrentUserSessionEvidence(currentUser.IsAdministrator, currentUser.IsOwner, socket.State == WebSocketState.Closed);
    }

    public async Task<bool> IsRejectedAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(webSocketUri, cancellationToken).ConfigureAwait(false);
        var required = await ReceiveTextAsync(socket, cancellationToken).ConfigureAwait(false);
        EnsureMessageType(required, "auth_required");
        await SendJsonAsync(socket, new { type = "auth", access_token = accessToken }, cancellationToken).ConfigureAwait(false);
        var response = await ReceiveTextAsync(socket, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(response);
        var rejected = document.RootElement.TryGetProperty("type", out var type)
            && type.GetString() == "auth_invalid";
        if (!rejected)
        {
            await CloseAsync(socket, cancellationToken).ConfigureAwait(false);
        }

        return rejected;
    }

    public async Task<string> GetDeviceRegistryJsonAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var socket = await ConnectAuthenticatedAsync(accessToken, cancellationToken).ConfigureAwait(false);
        const int commandId = 1;
        await SendCommandAsync(socket, commandId, "config/device_registry/list", cancellationToken).ConfigureAwait(false);
        var response = await ReceiveTextAsync(socket, cancellationToken).ConfigureAwait(false);
        var result = ParseResult(response, commandId);
        await CloseAsync(socket, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public static Uri CreateWebSocketUri(Uri homeAssistantOrigin)
    {
        ArgumentNullException.ThrowIfNull(homeAssistantOrigin);
        if (!homeAssistantOrigin.IsAbsoluteUri
            || homeAssistantOrigin.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(homeAssistantOrigin.UserInfo)
            || !string.IsNullOrEmpty(homeAssistantOrigin.Query)
            || !string.IsNullOrEmpty(homeAssistantOrigin.Fragment)
            || homeAssistantOrigin.AbsolutePath is not ("" or "/"))
        {
            throw new ArgumentException("The Home Assistant origin must be an HTTP(S) origin without credentials, path, query, or fragment.", nameof(homeAssistantOrigin));
        }

        return new UriBuilder(homeAssistantOrigin)
        {
            Scheme = homeAssistantOrigin.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            Path = "/api/websocket",
        }.Uri;
    }

    private async Task<ClientWebSocket> ConnectAuthenticatedAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(webSocketUri, cancellationToken).ConfigureAwait(false);
            var required = await ReceiveTextAsync(socket, cancellationToken).ConfigureAwait(false);
            EnsureMessageType(required, "auth_required");
            await SendJsonAsync(socket, new { type = "auth", access_token = accessToken }, cancellationToken).ConfigureAwait(false);
            var response = await ReceiveTextAsync(socket, cancellationToken).ConfigureAwait(false);
            EnsureMessageType(response, "auth_ok");
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task SendCommandAsync(
        ClientWebSocket socket,
        int id,
        string command,
        CancellationToken cancellationToken)
    {
        if (!ProbeRequestPolicy.IsAllowedWebSocketCommand(command))
        {
            throw new InvalidOperationException("The WebSocket command was outside the read-only probe allowlist.");
        }

        await SendJsonAsync(socket, new { id, type = command }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task SendJsonAsync<T>(
        ClientWebSocket socket,
        T value,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        await socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(payload);
    }

    private static async Task<string> ReceiveTextAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        var writer = new ArrayBufferWriter<byte>();
        while (true)
        {
            var memory = writer.GetMemory(4096);
            var result = await socket.ReceiveAsync(memory, cancellationToken).ConfigureAwait(false);
            if (result.MessageType != WebSocketMessageType.Text)
            {
                throw new InvalidOperationException("Home Assistant returned a non-text WebSocket response.");
            }

            writer.Advance(result.Count);
            if (writer.WrittenCount > MaximumMessageBytes)
            {
                throw new InvalidOperationException("Home Assistant returned a WebSocket response above the probe safety limit.");
            }

            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(writer.WrittenSpan);
            }
        }
    }

    private static string ParseResult(string response, int expectedId)
    {
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        if (!root.TryGetProperty("id", out var id)
            || id.GetInt32() != expectedId
            || !root.TryGetProperty("type", out var type)
            || type.GetString() != "result"
            || !root.TryGetProperty("success", out var success)
            || !success.GetBoolean()
            || !root.TryGetProperty("result", out var result))
        {
            throw new InvalidOperationException("Home Assistant returned an unsuccessful read-only WebSocket result; response details were not retained.");
        }

        return result.GetRawText();
    }

    private static void EnsureMessageType(string response, string expectedType)
    {
        using var document = JsonDocument.Parse(response);
        if (!document.RootElement.TryGetProperty("type", out var type)
            || type.GetString() != expectedType)
        {
            throw new InvalidOperationException("Home Assistant returned an unexpected authentication message; response details were not retained.");
        }
    }

    private static async Task CloseAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        if (socket.State == WebSocketState.Open)
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "probe complete", cancellationToken).ConfigureAwait(false);
        }
    }
}
