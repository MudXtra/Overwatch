using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace CameraSecurityDashboard.Server.Security;

/// <summary>
/// Sets <c>Request.PathBase</c> from the <c>X-Ingress-Path</c> header (Supervisor ingress contract). The Home Assistant Core
/// ingress proxy always sends <c>/api/hassio_ingress/&lt;token&gt;</c> (the token is URL-safe base64), and the prefix is already
/// stripped from the path, so <c>Request.Path</c> is left alone (unlike <c>UsePathBase</c>). Only that exact shape is accepted: the value
/// ends up in the document's <c>&lt;base href&gt;</c>, in media paths and in a cookie path, where anything looser (<c>//host</c>,
/// <c>/\host</c>, <c>;Domain=</c>) would move the whole app to another origin or inject a cookie attribute. Anything else, including
/// a repeated header, is ignored with one Warning per distinct value.
/// </summary>
public sealed partial class IngressPathBase
{
    public const string HeaderName = "X-Ingress-Path";
    private const int MaxRememberedValues = 16;

    private readonly RequestDelegate _next;
    private readonly ILogger<IngressPathBase> _logger;
    private readonly ConcurrentDictionary<string, bool> _warned = new();

    public IngressPathBase(RequestDelegate next, ILogger<IngressPathBase> logger)
    {
        _next = next;
        _logger = logger;
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue(HeaderName, out var header))
        {
            var value = header.ToString();
            if (value.Length > 0)
            {
                if (header.Count == 1 && IsValid(value))
                {
                    var pathBase = value.TrimEnd('/');
                    if (pathBase.Length > 0)
                    {
                        context.Request.PathBase = new PathString(pathBase);
                    }
                }
                else if (_warned.Count < MaxRememberedValues && _warned.TryAdd(value, true))
                {
                    LogIgnored(_logger, value);
                }
            }
        }

        return _next(context);
    }

    private static bool IsValid(string value) => ValidShape().IsMatch(value);

    [GeneratedRegex("^/api/hassio_ingress/[A-Za-z0-9_-]{1,128}/?$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidShape();

    // Defined by hand, not with the LoggerMessage source generator: with more than one logging class its LoggerMessage.g.cs came out in a
    // different order from build to build, which made the assembly, and so the image, non-reproducible.
    private static readonly Action<ILogger, string, Exception?> IgnoredValue = LoggerMessage.Define<string>(
        LogLevel.Warning,
        new EventId(6001, nameof(IgnoredValue)),
        "Ignoring X-Ingress-Path value '{Value}': it must be /api/hassio_ingress/<token> (letters, digits, '-' and '_'), sent once.");

    private static void LogIgnored(ILogger logger, string value) => IgnoredValue(logger, value, null);
}
