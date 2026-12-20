using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CameraSecurityDashboard.BrowserTests.Fixtures;

/// <summary>
/// Stands in for Home Assistant + the Supervisor in front of the app, for a real browser: the page is opened at
/// <c>{origin}/api/hassio_ingress/testtoken/</c>; every request below that prefix is forwarded to the app with the prefix
/// stripped and the header chain the Supervisor adds (anything the browser sent under those names is dropped first), WebSocket
/// upgrades included. Everything outside the prefix is a 404, as Home Assistant answers a path that is not the panel. The app
/// believes the proxy is the Supervisor through the <c>X-Test-Peer</c> header, which only the test host honours.
/// </summary>
internal sealed class IngressProxy : IAsyncDisposable
{
    public const string Prefix = "/api/hassio_ingress/testtoken";
    private static readonly string[] ChainHeaders =
    [
        "X-Test-Peer", "X-Ingress-Path", "X-Remote-User-Id", "X-Remote-User-Name", "X-Remote-User-Display-Name",
        "X-Remote-User-Groups", "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Hass-Source",
    ];
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Host", "Content-Length",
    };

    private readonly HttpClient _upstream = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseProxy = false,
    });

    private WebApplication? _app;

    private IngressProxy()
    {
    }

    /// <summary>The user the panel is opened for; null sends no <c>X-Remote-User-Id</c> (a request that skipped the Supervisor).</summary>
    public string? UserId { get; set; } = "user-1";

    /// <summary>The address the app sees as its TCP peer; the Supervisor's by default.</summary>
    public string Peer { get; set; } = "172.30.32.2";

    public string Origin { get; private set; } = string.Empty;

    public string PanelUrl => Origin + Prefix + "/";

    /// <summary>Every forwarded request as <c>METHOD /path-the-app-saw</c>, in order.</summary>
    public ConcurrentQueue<string> Forwarded { get; } = new();

    /// <summary>Requests that arrived outside the prefix (answered 404).</summary>
    public ConcurrentQueue<string> Rejected { get; } = new();

    public static async Task<IngressProxy> StartAsync(Uri app)
    {
        var proxy = new IngressProxy();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var application = builder.Build();
        application.UseWebSockets();
        application.Run(context => proxy.HandleAsync(context, app));
        await application.StartAsync();
        proxy._app = application;
        proxy.Origin = application.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        return proxy;
    }

    public async ValueTask DisposeAsync()
    {
        _upstream.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private async Task HandleAsync(HttpContext context, Uri app)
    {
        var encodedPath = context.Request.Path.ToUriComponent();
        if (!encodedPath.Equals(Prefix, StringComparison.Ordinal) && !encodedPath.StartsWith(Prefix + "/", StringComparison.Ordinal))
        {
            Rejected.Enqueue($"{context.Request.Method} {encodedPath}");
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var remainder = encodedPath.Length == Prefix.Length ? "/" : encodedPath[Prefix.Length..];
        var target = remainder + context.Request.QueryString.Value;
        Forwarded.Enqueue($"{context.Request.Method} {remainder}");
        if (context.WebSockets.IsWebSocketRequest)
        {
            await ForwardWebSocketAsync(context, app, target);
        }
        else
        {
            await ForwardHttpAsync(context, app, target);
        }
    }

    private void StampChain(Action<string, string> set, HttpContext context)
    {
        set("X-Test-Peer", Peer);
        set("X-Ingress-Path", Prefix);
        if (UserId is not null)
        {
            set("X-Remote-User-Id", UserId);
            set("X-Remote-User-Name", "test.user");
            set("X-Remote-User-Display-Name", "Test User");
        }

        set("X-Forwarded-Proto", context.Request.Scheme);
        set("X-Forwarded-Host", context.Request.Host.Value ?? string.Empty);
    }

    private async Task ForwardHttpAsync(HttpContext context, Uri app, string target)
    {
        using var upstream = new HttpRequestMessage(new HttpMethod(context.Request.Method), new Uri(app, target));
        foreach (var header in context.Request.Headers)
        {
            if (HopByHop.Contains(header.Key) || ChainHeaders.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!upstream.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
            {
                upstream.Content ??= new StreamContent(Stream.Null);
                upstream.Content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }

        if (context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            var content = new StreamContent(context.Request.Body);
            foreach (var header in context.Request.Headers.Where(header => header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)))
            {
                if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
                }
            }

            upstream.Content = content;
        }

        upstream.Headers.Host = context.Request.Host.Value ?? string.Empty;
        StampChain((name, value) => upstream.Headers.TryAddWithoutValidation(name, value), context);

        using var response = await _upstream.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        context.Response.StatusCode = (int)response.StatusCode;
        foreach (var header in response.Headers.Concat(response.Content.Headers))
        {
            if (!HopByHop.Contains(header.Key))
            {
                context.Response.Headers[header.Key] = header.Value.ToArray();
            }
        }

        await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private async Task ForwardWebSocketAsync(HttpContext context, Uri app, string target)
    {
        using var upstream = new ClientWebSocket();
        foreach (var header in context.Request.Headers)
        {
            if (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
            {
                upstream.Options.SetRequestHeader(header.Key, header.Value.ToString());
            }
        }

        upstream.Options.SetRequestHeader("Host", context.Request.Host.Value ?? string.Empty);
        StampChain((name, value) => upstream.Options.SetRequestHeader(name, value), context);
        foreach (var protocol in context.WebSockets.WebSocketRequestedProtocols)
        {
            upstream.Options.AddSubProtocol(protocol);
        }

        var socketUri = new UriBuilder(new Uri(app, target)) { Scheme = "ws" }.Uri;
        try
        {
            await upstream.ConnectAsync(socketUri, context.RequestAborted);
        }
        catch (WebSocketException)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        using var downstream = await context.WebSockets.AcceptWebSocketAsync(upstream.SubProtocol);
        await Task.WhenAny(Pump(downstream, upstream, context.RequestAborted), Pump(upstream, downstream, context.RequestAborted));
        upstream.Abort();
        downstream.Abort();
    }

    private static async Task Pump(WebSocket from, WebSocket to, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (from.State == WebSocketState.Open && to.State == WebSocketState.Open)
            {
                var result = await from.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await to.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken);
                    return;
                }

                await to.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }
}
