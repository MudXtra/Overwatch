using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>What the fake saw of the WebSocket upgrade request itself.</summary>
internal sealed record FakeUpgradeRequest(string Path, string QueryString, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// Home Assistant Core's WebSocket API as the Supervisor proxies it, reduced to the user-list conversation: a real Kestrel listener on
/// a loopback port the OS picks, one scripted conversation per connection, and a record of everything the client sent.
/// </summary>
internal sealed class FakeHomeAssistantServer : IAsyncDisposable
{
    public const string SocketPath = "/core/websocket";
    private static readonly TimeSpan ConversationLimit = TimeSpan.FromSeconds(30);

    private readonly WebApplication _app;
    private readonly ConcurrentQueue<string> _received = new();
    private readonly ConcurrentQueue<FakeUpgradeRequest> _upgrades = new();
    private readonly TaskCompletionSource _conversationEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private FakeHomeAssistantServer(WebApplication app) => _app = app;

    public Uri WebSocketUri { get; private set; } = new("ws://127.0.0.1/");

    /// <summary>Every complete message the client sent, in order, as text.</summary>
    public IReadOnlyList<string> Received => [.. _received];

    public IReadOnlyList<FakeUpgradeRequest> Upgrades => [.. _upgrades];

    /// <summary>Completes when the (first) conversation is over: the script finished or the client went away.</summary>
    public Task ConversationEnded => _conversationEnded.Task;

    public static async Task<FakeHomeAssistantServer> StartAsync(Func<FakeHomeAssistantConversation, Task> script)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var server = new FakeHomeAssistantServer(app);
        app.UseWebSockets();
        app.Run(context => server.HandleAsync(context, script));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        server.WebSocketUri = new UriBuilder(address) { Scheme = "ws", Path = SocketPath }.Uri;
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _app.StopAsync(shutdown.Token);
        await _app.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext context, Func<FakeHomeAssistantConversation, Task> script)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        _upgrades.Enqueue(new FakeUpgradeRequest(
            context.Request.Path.Value ?? string.Empty,
            context.Request.QueryString.Value ?? string.Empty,
            context.Request.Headers.ToDictionary(
                header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        limit.CancelAfter(ConversationLimit);
        try
        {
            await script(new FakeHomeAssistantConversation(socket, _received, limit.Token));
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException)
        {
            // The client dropped the connection mid-conversation, which is what a client that rejects a message does.
        }
        finally
        {
            _conversationEnded.TrySetResult();
        }
    }
}

/// <summary>The server side of one connection, for scripts.</summary>
internal sealed class FakeHomeAssistantConversation(
    WebSocket socket,
    ConcurrentQueue<string> received,
    CancellationToken cancellationToken)
{
    public Task SendTextAsync(string message) => SendAsync(message, WebSocketMessageType.Text);

    public Task SendBinaryAsync(string message) => SendAsync(message, WebSocketMessageType.Binary);

    /// <summary>The next complete client message (recorded), or null once the client closed or dropped the connection.</summary>
    public async Task<string?> ReceiveAsync()
    {
        var buffer = new ArrayBufferWriter<byte>();
        while (true)
        {
            ValueWebSocketReceiveResult read;
            try
            {
                read = await socket.ReceiveAsync(buffer.GetMemory(4096), cancellationToken);
            }
            catch (WebSocketException)
            {
                return null;
            }

            if (read.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            buffer.Advance(read.Count);
            if (read.EndOfMessage)
            {
                var message = Encoding.UTF8.GetString(buffer.WrittenSpan);
                received.Enqueue(message);
                return message;
            }
        }
    }

    /// <summary>Keeps reading (and recording) until the client goes away, so nothing it sends afterwards goes unseen.</summary>
    public async Task WaitForClientToLeaveAsync()
    {
        while (await ReceiveAsync() is not null)
        {
        }
    }

    private Task SendAsync(string message, WebSocketMessageType type) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(message)), type, endOfMessage: true, cancellationToken);
}

/// <summary>Home Assistant's side of <c>auth</c> + <c>config/auth/list</c>, and the messages it is made of.</summary>
internal static class HomeAssistantScript
{
    public const string Token = "supervisor-token-under-test";
    public const string AuthRequired = """{"type":"auth_required","ha_version":"2026.10.1"}""";
    public const string AuthOk = """{"type":"auth_ok","ha_version":"2026.10.1"}""";
    public const string AuthInvalid = """{"type":"auth_invalid","message":"Invalid access token or password"}""";

    /// <summary>
    /// The real conversation, answering the user-list command with <paramref name="resultMessage"/>. Home Assistant drops the
    /// connection after <c>auth_invalid</c>; this fake keeps answering instead, so a client that ignored <c>auth_invalid</c> would be
    /// handed a user list, and a test would see it trust one. <paramref name="binaryGreeting"/> sends the (well-formed)
    /// <c>auth_required</c> as a binary frame, the only thing wrong with it.
    /// </summary>
    public static Func<FakeHomeAssistantConversation, Task> UserList(
        string resultMessage,
        string acceptedToken = Token,
        bool binaryGreeting = false) =>
        async conversation =>
        {
            await (binaryGreeting ? conversation.SendBinaryAsync(AuthRequired) : conversation.SendTextAsync(AuthRequired));
            var auth = await conversation.ReceiveAsync();
            if (auth is null)
            {
                return;
            }

            await conversation.SendTextAsync(IsAuthWith(auth, acceptedToken) ? AuthOk : AuthInvalid);
            if (await conversation.ReceiveAsync() is null)
            {
                return;
            }

            await conversation.SendTextAsync(resultMessage);
            await conversation.WaitForClientToLeaveAsync();
        };

    /// <summary>A successful <c>config/auth/list</c> result holding the given JSON entries.</summary>
    public static string Result(params string[] entries) =>
        "{\"id\":1,\"type\":\"result\",\"success\":true,\"result\":[" + string.Join(',', entries) + "]}";

    /// <summary>An entry shaped like Home Assistant's <c>config/auth/list</c> output.</summary>
    public static string Entry(string id, bool owner, bool active, params string[] groups) =>
        $$"""{"id":"{{id}}","username":"{{id}}","name":"{{id}}","is_owner":{{(owner ? "true" : "false")}},"is_active":{{(active ? "true" : "false")}},"local_only":false,"system_generated":false,"group_ids":[{{string.Join(',', groups.Select(group => $"\"{group}\""))}}],"credentials":[{"type":"homeassistant"}]}""";

    private static bool IsAuthWith(string message, string token)
    {
        using var document = JsonDocument.Parse(message);
        var root = document.RootElement;
        return root.TryGetProperty("type", out var type) && type.GetString() == "auth" &&
               root.TryGetProperty("access_token", out var accessToken) && accessToken.GetString() == token;
    }
}
