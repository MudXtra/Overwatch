using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace CameraSecurityDashboard.Server.Security;

/// <summary>
/// A Home Assistant user as the dashboard needs to see one: whether Home Assistant treats them as an administrator
/// (<c>User.is_admin</c> = owner, or active member of the <c>system-admin</c> group).
/// </summary>
public sealed record HomeAssistantUser(string Id, bool IsOwner, bool IsActive, IReadOnlyList<string> GroupIds)
{
    public const string AdministratorGroupId = "system-admin";

    public bool IsAdministrator =>
        IsOwner || IsActive && GroupIds.Contains(AdministratorGroupId, StringComparer.Ordinal);
}

public interface IHomeAssistantUserDirectory
{
    Task<IReadOnlyList<HomeAssistantUser>> ListAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Server-side role resolution for an Ingress user. The Supervisor has already authenticated the user; the one open question
/// is whether Home Assistant considers them an administrator. The answer is never taken from a request header.
/// </summary>
public interface IIngressRoleResolver
{
    /// <summary>
    /// True or false when Home Assistant answered (a user it does not list is a known non-administrator); null when it could not be
    /// asked. Callers must treat null as "do not elevate".
    /// </summary>
    ValueTask<bool?> IsAdministratorAsync(string homeAssistantUserId, CancellationToken cancellationToken);
}

/// <summary>Used when no Supervisor connection is configured (standalone/test environments): nobody is elevated.</summary>
public sealed class RejectingIngressRoleResolver : IIngressRoleResolver
{
    public ValueTask<bool?> IsAdministratorAsync(string homeAssistantUserId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<bool?>(null);
}

/// <summary>
/// Resolves administrators from the whole Home Assistant user list, cached for a minute so an API request does not open a
/// Home Assistant connection. The lookup is shared and owned by the resolver, not by any request: a request that needs it waits
/// at most <see cref="DefaultRequestWait"/> and, when Home Assistant is slow or down, is answered "unknown" (no elevation) instead
/// of stalling; a failed or hung lookup is followed by a back-off during which nothing waits at all. Stale entries are never served.
/// </summary>
public sealed class CachedIngressRoleResolver : IIngressRoleResolver, IDisposable
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultRequestWait = TimeSpan.FromSeconds(2);

    private readonly IHomeAssistantUserDirectory _directory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CachedIngressRoleResolver> _logger;
    private readonly TimeSpan _requestWait;
    private readonly TimeSpan _refreshTimeout;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private Snapshot? _snapshot;
    private Task? _refresh;
    private long _refreshStartedTicks;
    private long _failedUntilTicks;

    public CachedIngressRoleResolver(
        IHomeAssistantUserDirectory directory,
        TimeProvider timeProvider,
        ILogger<CachedIngressRoleResolver> logger,
        TimeSpan? requestWait = null,
        TimeSpan? refreshTimeout = null)
    {
        _directory = directory;
        _timeProvider = timeProvider;
        _logger = logger;
        _requestWait = requestWait ?? DefaultRequestWait;
        _refreshTimeout = refreshTimeout ?? RefreshTimeout;
    }

    public async ValueTask<bool?> IsAdministratorAsync(string homeAssistantUserId, CancellationToken cancellationToken)
    {
        if (TryAnswer(homeAssistantUserId, out var answer))
        {
            return answer;
        }

        var refresh = StartOrJoinRefresh();
        if (_timeProvider.GetUtcNow().UtcTicks - Volatile.Read(ref _refreshStartedTicks) >= _requestWait.Ticks)
        {
            // The lookup in flight is already later than any request is willing to wait: do not queue behind it.
            return null;
        }

        try
        {
            await refresh.WaitAsync(_requestWait, _timeProvider, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }

        return TryAnswer(homeAssistantUserId, out answer) ? answer : null;
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private Task StartOrJoinRefresh()
    {
        lock (_gate)
        {
            if (_refresh is null)
            {
                Volatile.Write(ref _refreshStartedTicks, _timeProvider.GetUtcNow().UtcTicks);
                _refresh = Task.Run(RefreshAsync);
            }

            return _refresh;
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(_refreshTimeout);
            var users = await _directory.ListAsync(timeout.Token);
            var administrators = users.Where(user => user.IsAdministrator)
                .Select(user => user.Id).ToHashSet(StringComparer.Ordinal);
            Volatile.Write(ref _snapshot, new Snapshot(administrators, _timeProvider.GetUtcNow() + CacheLifetime));
        }
        catch (Exception exception) when (exception is HttpRequestException or WebSocketException or JsonException
                                          or InvalidOperationException or InvalidDataException or IOException
                                          or OperationCanceledException or ObjectDisposedException)
        {
            Volatile.Write(ref _failedUntilTicks, (_timeProvider.GetUtcNow() + FailureBackoff).UtcTicks);
            LogLookupFailed(_logger, exception.GetType().Name);
        }
        finally
        {
            lock (_gate)
            {
                _refresh = null;
            }
        }
    }

    private bool TryAnswer(string userId, out bool? answer)
    {
        var now = _timeProvider.GetUtcNow();
        var snapshot = Volatile.Read(ref _snapshot);
        if (snapshot is not null && now < snapshot.ExpiresAt)
        {
            answer = snapshot.Administrators.Contains(userId);
            return true;
        }

        answer = null;
        return now.UtcTicks < Volatile.Read(ref _failedUntilTicks);
    }

    // Defined by hand, not with the LoggerMessage source generator: with more than one logging class its LoggerMessage.g.cs came out in a
    // different order from build to build, which made the assembly, and so the image, non-reproducible.
    private static readonly Action<ILogger, string, Exception?> LookupFailed = LoggerMessage.Define<string>(
        LogLevel.Warning,
        new EventId(6201, nameof(LookupFailed)),
        "Home Assistant user lookup failed ({Reason}); users are not elevated to administrator until it succeeds.");

    private static void LogLookupFailed(ILogger logger, string reason) => LookupFailed(logger, reason, null);

    private sealed record Snapshot(HashSet<string> Administrators, DateTimeOffset ExpiresAt);
}

/// <summary>
/// Lists Home Assistant users through the Supervisor's Core WebSocket proxy (<c>config/auth/list</c>, an admin command; the proxy
/// connects as the Supervisor system user, which is an administrator). Requires <c>homeassistant_api: true</c>. The token is only
/// ever sent to the configured Supervisor endpoint and is never logged.
/// </summary>
public sealed class SupervisorHomeAssistantUserDirectory(Uri webSocketUri, string supervisorToken) : IHomeAssistantUserDirectory
{
    private const int MaximumMessageBytes = 1024 * 1024;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<HomeAssistantUser>> ListAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OperationTimeout);
        var token = timeout.Token;
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(webSocketUri, token);
        RequireType(await ReceiveAsync(socket, token), "auth_required");
        await SendAsync(socket, new { type = "auth", access_token = supervisorToken }, token);
        RequireType(await ReceiveAsync(socket, token), "auth_ok");
        await SendAsync(socket, new { id = 1, type = "config/auth/list" }, token);

        using var response = await ReceiveAsync(socket, token);
        var users = ParseUsers(response.RootElement);
        socket.Abort();
        return users;
    }

    /// <summary>
    /// Parses the <c>config/auth/list</c> result. Every deviation from the shape Home Assistant documents is an
    /// <see cref="InvalidDataException"/>; a flag that is absent is false, so an incomplete entry never grants administrator.
    /// </summary>
    public static List<HomeAssistantUser> ParseUsers(JsonElement root)
    {
        try
        {
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var type) || type.GetString() != "result" ||
                !root.TryGetProperty("id", out var id) || !id.TryGetInt32(out var resultId) || resultId != 1 ||
                !root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Home Assistant returned an invalid user list result.");
            }

            var users = new List<HomeAssistantUser>();
            foreach (var entry in result.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("id", out var userId) || userId.ValueKind != JsonValueKind.String ||
                    userId.GetString() is not { Length: > 0 } value)
                {
                    throw new InvalidDataException("Home Assistant returned an invalid user entry.");
                }

                var groups = entry.TryGetProperty("group_ids", out var groupIds) && groupIds.ValueKind == JsonValueKind.Array
                    ? groupIds.EnumerateArray().Where(group => group.ValueKind == JsonValueKind.String)
                        .Select(group => group.GetString()!).ToArray()
                    : [];
                users.Add(new HomeAssistantUser(
                    value,
                    entry.TryGetProperty("is_owner", out var owner) && owner.ValueKind == JsonValueKind.True,
                    entry.TryGetProperty("is_active", out var active) && active.ValueKind == JsonValueKind.True,
                    groups));
            }

            return users;
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Home Assistant returned a user list of an unexpected shape.", exception);
        }
    }

    private static void RequireType(JsonDocument message, string required)
    {
        using (message)
        {
            if (!message.RootElement.TryGetProperty("type", out var type) || type.GetString() != required)
            {
                throw new InvalidDataException("Home Assistant rejected the WebSocket authentication flow.");
            }
        }
    }

    private static async Task SendAsync<T>(ClientWebSocket socket, T message, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static async Task<JsonDocument> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var writer = new ArrayBufferWriter<byte>();
        while (true)
        {
            var read = await socket.ReceiveAsync(writer.GetMemory(4096), cancellationToken);
            if (read.MessageType != WebSocketMessageType.Text)
            {
                throw new InvalidDataException("Home Assistant returned a non-text WebSocket message.");
            }

            writer.Advance(read.Count);
            if (writer.WrittenCount > MaximumMessageBytes)
            {
                throw new InvalidDataException("Home Assistant returned an oversized WebSocket message.");
            }

            if (read.EndOfMessage)
            {
                return JsonDocument.Parse(writer.WrittenMemory);
            }
        }
    }
}
