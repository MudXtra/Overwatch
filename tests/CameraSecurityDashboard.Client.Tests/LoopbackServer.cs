using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CameraSecurityDashboard.Client.Tests;

internal sealed record LoopbackRequest(string Method, string Target, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// A one-purpose HTTP/1.1 listener on the loopback interface. It captures the first request it receives (method, target and
/// lower-cased headers, exactly as they crossed the wire) and refuses it with <c>401</c>. It lets a test observe the requests
/// of a component that owns its own <see cref="HttpClient"/>, such as the SignalR connection, without any extra package.
/// </summary>
internal sealed class LoopbackServer : IAsyncDisposable
{
    private static readonly byte[] Unauthorized =
        Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<LoopbackRequest> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _accepting;

    public LoopbackServer()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    /// <summary>Completes with the first request received.</summary>
    public Task<LoopbackRequest> FirstRequest => _first.Task;

    /// <summary>A document base on this listener, e.g. <c>/</c> or <c>/api/hassio_ingress/tok/</c>.</summary>
    public Uri BaseAddress(string pathBase) =>
        new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{pathBase}");

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var stream = client.GetStream();
                _first.TrySetResult(await ReadRequestAsync(stream, _stop.Token));
                await stream.WriteAsync(Unauthorized, _stop.Token);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
        {
            // Disposal (or a peer that went away) ends the loop; the test already has what it needs.
        }
    }

    private static async Task<LoopbackRequest> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var length = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
            {
                throw new IOException("The peer closed the connection before sending a complete request head.");
            }

            length += read;
            var text = Encoding.ASCII.GetString(buffer, 0, length);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0)
            {
                continue;
            }

            var lines = text[..end].Split("\r\n");
            var requestLine = lines[0].Split(' ');
            var headers = lines.Skip(1)
                .Select(line => line.Split(':', 2))
                .ToDictionary(parts => parts[0].Trim().ToLowerInvariant(), parts => parts[1].Trim(), StringComparer.Ordinal);
            return new LoopbackRequest(requestLine[0], requestLine[1], headers);
        }
    }
}
