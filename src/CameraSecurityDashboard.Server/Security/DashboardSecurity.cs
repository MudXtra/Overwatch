using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CameraSecurityDashboard.Application.Audit;
using CameraSecurityDashboard.Infrastructure.Persistence;

namespace CameraSecurityDashboard.Server.Security;

/// <summary>
/// The first middleware. The ingress port serves exactly one peer: the Home Assistant Supervisor's ingress proxy
/// (<c>172.30.32.2</c> on the <c>hassio</c> network). Everything else — static shell, API, hubs — is refused with 403, except the
/// container's own <c>GET /healthz</c> probe, which discloses nothing. Home Assistant has already authenticated the user before
/// the Supervisor proxies; this gate is what makes the identity headers below believable.
/// </summary>
public sealed class IngressPeerGate(RequestDelegate next, ILogger<IngressPeerGate> logger)
{
    public static readonly IPAddress SupervisorAddress = IPAddress.Parse("172.30.32.2");
    private const int MaxRememberedPeers = 16;

    private readonly ConcurrentDictionary<string, bool> _reported = new(StringComparer.Ordinal);

    public Task InvokeAsync(HttpContext context)
    {
        if (IsHealthProbe(context.Request) || IsSupervisor(context.Connection.RemoteIpAddress))
        {
            return next(context);
        }

        var peer = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (_reported.Count < MaxRememberedPeers && _reported.TryAdd(peer, true))
        {
            LogRejectedPeer(logger, peer, SupervisorAddress.ToString());
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    public static bool IsSupervisor(IPAddress? peer) =>
        peer is not null && (peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer).Equals(SupervisorAddress);

    private static bool IsHealthProbe(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && request.Path.Equals("/healthz", StringComparison.Ordinal);

    // Defined by hand, not with the LoggerMessage source generator: with more than one logging class its LoggerMessage.g.cs came out in a
    // different order from build to build, which made the assembly, and so the image, non-reproducible.
    private static readonly Action<ILogger, string, string, Exception?> RejectedPeer = LoggerMessage.Define<string, string>(
        LogLevel.Warning,
        new EventId(6002, nameof(RejectedPeer)),
        "Refused a request from {Peer}: only the Home Assistant Supervisor ({Supervisor}) may reach the ingress port. Logged once per distinct peer.");

    private static void LogRejectedPeer(ILogger logger, string peer, string supervisor) => RejectedPeer(logger, peer, supervisor, null);
}

/// <summary>
/// Gates <c>/api</c> and <c>/hubs</c>. Identity is the Supervisor's: a request is authenticated only when the full ingress header
/// chain is present exactly once — a valid <c>X-Ingress-Path</c> (accepted by <see cref="IngressPathBase"/>, which must run
/// first) and <c>X-Remote-User-Id</c> — and, because <see cref="IngressPeerGate"/> already ran, it came from the Supervisor.
/// A request without the chain is never treated as a default user. The administrator role comes only from the server-side
/// <see cref="IIngressRoleResolver"/>; nothing the client sends can grant it. State-changing requests and WebSocket upgrades
/// must be same-origin, and state-changing requests must carry the double-submit CSRF token.
/// </summary>
public sealed partial class DashboardSecurityMiddleware(RequestDelegate next)
{
    public const string IngressPathHeader = IngressPathBase.HeaderName;
    public const string UserIdHeader = "X-Remote-User-Id";
    public const string UserNameHeader = "X-Remote-User-Name";
    public const string UserDisplayNameHeader = "X-Remote-User-Display-Name";
    public const string CsrfCookieName = "dashboard_csrf";
    public const string CsrfHeaderName = "X-CSRF-Token";
    public const string IngressClaim = "ingress";
    public const string AuthenticationType = "HomeAssistantIngress";
    private const int MaximumNameLength = 128;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex UserIdPattern();

    public async Task InvokeAsync(HttpContext context, IIngressRoleResolver roleResolver)
    {
        var request = context.Request;
        if (!request.Path.StartsWithSegments("/api") && !request.Path.StartsWithSegments("/hubs"))
        {
            await next(context);
            return;
        }

        if (!TryReadChain(request, out var userId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var origin = request.Headers.Origin.ToString();
        // Any protocol upgrade is treated as a WebSocket upgrade: the framework reads a list such as "foo, websocket", so an
        // exact comparison here would let such a request through without an Origin.
        var websocketUpgrade = request.Headers.Upgrade.Count > 0;
        var safeMethod = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        var stateChangingRequest = !safeMethod && !HttpMethods.IsOptions(request.Method);
        if ((websocketUpgrade || stateChangingRequest) && origin.Length == 0 ||
            origin.Length > 0 && !IsSameOrigin(origin, request.Host))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // A browser sends every cookie of that name whose path matches, longest path first, and a page on the same host can
        // plant another one with Path=/. The header must equal any of them: the page sends the first, and a cross-site page
        // can still neither read a cookie nor set the header.
        var csrfCookies = ReadCookies(request, CsrfCookieName);
        if (!safeMethod)
        {
            var csrfHeader = request.Headers[CsrfHeaderName].ToString();
            if (csrfHeader.Length == 0 || !csrfCookies.Contains(csrfHeader, StringComparer.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
        }
        else if (csrfCookies.Length == 0)
        {
            context.Response.Cookies.Append(CsrfCookieName, CreateOpaqueValue(), new CookieOptions
            {
                Secure = request.IsHttps,
                HttpOnly = false,
                SameSite = SameSiteMode.Lax,
                Path = request.PathBase.Value + "/",
            });
        }

        var administrator = await roleResolver.IsAdministratorAsync(userId, context.RequestAborted) is true;
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(IngressClaim, IngressClaim),
        };
        var name = ReadName(request, UserDisplayNameHeader) ?? ReadName(request, UserNameHeader);
        if (name is not null)
        {
            claims.Add(new Claim(ClaimTypes.Name, name));
        }

        if (administrator)
        {
            claims.Add(new Claim(ClaimTypes.Role, "Administrator"));
        }

        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationType));
        if (origin.Length > 0)
        {
            context.Response.Headers.AccessControlAllowOrigin = origin;
            context.Response.Headers.AccessControlAllowCredentials = "true";
            context.Response.Headers.Vary = "Origin";
        }

        await next(context);
    }

    /// <summary>
    /// Same origin means same authority (host and non-default port). The scheme is deliberately not compared: behind Home
    /// Assistant's own proxy chain the forwarded scheme is the least reliable part, and a cross-site origin always differs in host.
    /// </summary>
    public static bool IsSameOrigin(string origin, HostString requestHost)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) ||
            !requestHost.HasValue)
        {
            return false;
        }

        return string.Equals(
            NormalizeAuthority(uri.Authority), NormalizeAuthority(requestHost.Value!), StringComparison.OrdinalIgnoreCase);
    }

    private static string[] ReadCookies(HttpRequest request, string name) =>
        Microsoft.Net.Http.Headers.CookieHeaderValue.TryParseList(request.Headers.Cookie, out var cookies)
            ? [.. cookies.Where(cookie => cookie.Name.Equals(name, StringComparison.Ordinal))
                .Select(cookie => cookie.Value.Value ?? string.Empty)
                .Where(value => value.Length > 0)]
            : [];

    private static string NormalizeAuthority(string authority) =>
        authority.EndsWith(":443", StringComparison.Ordinal) ? authority[..^4] :
        authority.EndsWith(":80", StringComparison.Ordinal) ? authority[..^3] : authority;

    private static bool TryReadChain(HttpRequest request, out string userId)
    {
        userId = string.Empty;
        var ids = request.Headers[UserIdHeader];
        if (!request.PathBase.HasValue || request.Headers[IngressPathHeader].Count != 1 || ids.Count != 1 ||
            ids[0] is not { } value || !UserIdPattern().IsMatch(value))
        {
            return false;
        }

        userId = value;
        return true;
    }

    private static string? ReadName(HttpRequest request, string header)
    {
        var values = request.Headers[header];
        if (values.Count != 1 || values[0] is not { } raw)
        {
            return null;
        }

        var cleaned = new string(raw.Where(character => !char.IsControl(character)).Take(MaximumNameLength).ToArray()).Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string CreateOpaqueValue() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class InMemoryAuditWriter
    : IAuditWriter
{
    private readonly object _gate = new();
    private readonly List<AuditEnvelope> _entries = [];
    private readonly int _capacity;

    public InMemoryAuditWriter(int capacity = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    public IReadOnlyList<AuditEnvelope> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }
    }

    public ValueTask WriteAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_entries.Count >= _capacity)
            {
                _entries.RemoveAt(0);
            }

            _entries.Add(envelope);
        }

        return ValueTask.CompletedTask;
    }
}

public sealed class CompositeAuditWriter(SqliteAuditWriter durable, InMemoryAuditWriter projection) : IAuditWriter
{
    public async ValueTask WriteAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default)
    {
        await durable.WriteAsync(envelope, cancellationToken);
        await projection.WriteAsync(envelope, cancellationToken);
    }
}

public static class AuditEnvelopeFactory
{
    public static AuditEnvelope Create(
        HttpContext context,
        string action,
        string target,
        string result,
        DateTimeOffset occurredAt,
        string? installationId = null) => new(
            context.User.FindFirstValue(ClaimTypes.NameIdentifier)!,
            context.User.IsInRole("Administrator"),
            context.User.FindFirstValue(DashboardSecurityMiddleware.IngressClaim)!,
            action,
            target,
            result,
            occurredAt,
            observedSourceAddress: context.Connection.RemoteIpAddress?.ToString(),
            clientDescription: ObserveClient(context.Request.Headers.UserAgent.ToString()),
            installationId: installationId);

    private static string? ObserveClient(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var bounded = new string(value.Where(character => !char.IsControl(character)).Take(128).ToArray());
        return bounded.Length == 0 ? null : bounded;
    }
}
