using System.Buffers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CameraSecurityDashboard.Server.Media;

public interface IHomeAssistantMediaCommands
{
    Task<string?> GetStreamAsync(string entityId, CancellationToken cancellationToken);
    Task<bool> SetSwitchAsync(string entityId, bool enabled, CancellationToken cancellationToken);
    Task<bool?> GetSwitchAsync(string entityId, CancellationToken cancellationToken) => Task.FromResult<bool?>(null);
}

public sealed class HomeAssistantMediaOptions
{
    public bool AllowRingCommands { get; set; }
    public Dictionary<string, string> RingStreamEntities { get; } = new(StringComparer.Ordinal);
}

// Core camera/stream exposes only HLS. No SDP/ICE or private provider address crosses this port.
public sealed partial class HomeAssistantMediaCommands(HttpClient http, Uri socketUri, string? supervisorToken)
    : IHomeAssistantMediaCommands
{
    [GeneratedRegex("^(camera|switch)\\.[a-z0-9_]+$")]
    private static partial Regex EntityPattern();

    public async Task<string?> GetStreamAsync(string entityId, CancellationToken cancellationToken)
    {
        if (!EntityPattern().IsMatch(entityId) || !entityId.StartsWith("camera.", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(supervisorToken))
        {
            return null;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(65));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(socketUri, timeout.Token);
        using var required = await ReceiveAsync(socket, timeout.Token);
        if (required.RootElement.GetProperty("type").GetString() != "auth_required") return null;
        await SendAsync(socket, new { type = "auth", access_token = supervisorToken }, timeout.Token);
        using var authenticated = await ReceiveAsync(socket, timeout.Token);
        if (authenticated.RootElement.GetProperty("type").GetString() != "auth_ok") return null;
        await SendAsync(socket, new { id = 1, type = "camera/stream", entity_id = entityId, format = "hls" }, timeout.Token);
        using var result = await ReceiveAsync(socket, timeout.Token);
        var root = result.RootElement;
        if (root.GetProperty("type").GetString() != "result" || root.GetProperty("id").GetInt32() != 1 ||
            !root.GetProperty("success").GetBoolean()) return null;
        var path = root.GetProperty("result").GetProperty("url").GetString();
        // Closing this command socket is not a camera off command; Core HLS outputs idle after requests cease.
        socket.Abort();
        return path;
    }

    public async Task<bool> SetSwitchAsync(string entityId, bool enabled, CancellationToken cancellationToken)
    {
        if (!EntityPattern().IsMatch(entityId) || !entityId.StartsWith("switch.", StringComparison.Ordinal)) return false;
        using var response = await http.PostAsJsonAsync(
            enabled ? "services/switch/turn_on" : "services/switch/turn_off", new { entity_id = entityId }, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    public async Task<bool?> GetSwitchAsync(string entityId, CancellationToken cancellationToken)
    {
        if (!EntityPattern().IsMatch(entityId) || !entityId.StartsWith("switch.", StringComparison.Ordinal)) return null;
        using var response = await http.GetAsync("states/" + entityId, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await ReadBoundedAsync(response.Content, 65536, cancellationToken));
        return document.RootElement.GetProperty("state").GetString() switch { "on" => true, "off" => false, _ => null };
    }

    private static async Task SendAsync<T>(WebSocket socket, T message, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<JsonDocument> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var writer = new ArrayBufferWriter<byte>();
        while (true)
        {
            var read = await socket.ReceiveAsync(writer.GetMemory(4096), cancellationToken);
            if (read.MessageType != WebSocketMessageType.Text || writer.WrittenCount + read.Count > 65536)
                throw new InvalidDataException("Home Assistant media command response is invalid.");
            writer.Advance(read.Count);
            if (read.EndOfMessage) return JsonDocument.Parse(writer.WrittenMemory);
        }
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit) throw new InvalidDataException("Media resource exceeds the byte bound.");
        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var bytes = new byte[81920];
        while (true)
        {
            var count = await source.ReadAsync(bytes, cancellationToken);
            if (count == 0) return buffer.ToArray();
            if (buffer.Length + count > limit) throw new InvalidDataException("Media resource exceeds the byte bound.");
            await buffer.WriteAsync(bytes.AsMemory(0, count), cancellationToken);
        }
    }
}
