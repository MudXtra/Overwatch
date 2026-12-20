using System.Collections.Frozen;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.FileProviders;

namespace CameraSecurityDashboard.Server.Shell;

/// <summary>
/// The user-selectable name of the dashboard (Home Assistant app option <c>display_name</c>) and the Material Design Icons id
/// that goes with it. This is the single source of truth: the app option schema only constrains the name, the icon is derived here.
/// </summary>
public sealed record DashboardDisplay(string Name, string Icon)
{
    public const string DefaultName = "Overwatch";

    private static readonly FrozenDictionary<string, string> IconsByName = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Overwatch"] = "mdi:eye-circle",
        ["Porch Patrol"] = "mdi:doorbell-video",
        ["Night Owl"] = "mdi:owl",
        ["Security"] = "mdi:shield-home",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static IReadOnlyCollection<string> Names => IconsByName.Keys;

    /// <summary>Resolves the configured name; an absent value selects the default, any other unknown value is a configuration error.</summary>
    public static DashboardDisplay FromConfiguration(string? name)
    {
        var selected = string.IsNullOrEmpty(name) ? DefaultName : name;
        return IconsByName.TryGetValue(selected, out var icon)
            ? new DashboardDisplay(selected, icon)
            : throw new InvalidOperationException(
                $"Dashboard:DisplayName must be one of: {string.Join(", ", IconsByName.Keys)}.");
    }
}

/// <summary>
/// Serves <c>index.html</c> and <c>manifest.webmanifest</c> with the two things that depend on how the request arrived: the
/// document base (<c>Request.PathBase</c>, set from <c>X-Ingress-Path</c>) and the selected display name. The Blazor
/// WebAssembly shell is a static file with exactly one <c>&lt;base href="/" /&gt;</c> and one <c>&lt;title&gt;</c>; both are
/// replaced per request and nothing else in the file is touched.
/// </summary>
public sealed class DashboardShell(
    IWebHostEnvironment environment,
    DashboardDisplay display,
    ILogger<DashboardShell> logger)
{
    public const string BaseTag = "<base href=\"/\" />";
    private const string TitleOpen = "<title>";
    private const string TitleClose = "</title>";

    private readonly object _gate = new();
    private string? _template;

    /// <summary>True for the paths this shell owns outright (served before the static file middleware).</summary>
    public static bool Owns(PathString path) =>
        path.Equals("/", StringComparison.Ordinal) ||
        path.Equals("/index.html", StringComparison.Ordinal) ||
        path.Equals("/manifest.webmanifest", StringComparison.Ordinal);

    public async Task WriteAsync(HttpContext context)
    {
        var response = context.Response;
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "GET, HEAD";
            return;
        }

        var manifest = context.Request.Path.Equals("/manifest.webmanifest", StringComparison.Ordinal);
        string body;
        if (manifest)
        {
            var rewritten = RewriteManifest(environment.WebRootFileProvider);
            if (rewritten is null)
            {
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            body = rewritten;
            response.ContentType = "application/manifest+json; charset=utf-8";
        }
        else
        {
            var template = ReadTemplate();
            if (template is null)
            {
                response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            body = Rewrite(template, context.Request.PathBase);
            response.ContentType = "text/html; charset=utf-8";
        }

        response.Headers.CacheControl = "no-store";
        var bytes = Encoding.UTF8.GetBytes(body);
        response.ContentLength = bytes.Length;
        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        await response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    /// <summary>Replaces the document base and the title of a shell template; exposed for focused tests.</summary>
    public string Rewrite(string template, PathString pathBase)
    {
        var href = pathBase.HasValue ? pathBase.Value!.TrimEnd('/') + "/" : "/";
        var withBase = template.Replace(
            BaseTag, $"<base href=\"{WebUtility.HtmlEncode(href)}\" />", StringComparison.Ordinal);
        var titleStart = withBase.IndexOf(TitleOpen, StringComparison.Ordinal) + TitleOpen.Length;
        var titleEnd = withBase.IndexOf(TitleClose, titleStart, StringComparison.Ordinal);
        return string.Concat(withBase.AsSpan(0, titleStart), WebUtility.HtmlEncode(display.Name), withBase.AsSpan(titleEnd));
    }

    private string? ReadTemplate()
    {
        lock (_gate)
        {
            if (_template is not null)
            {
                return _template;
            }

            var file = environment.WebRootFileProvider.GetFileInfo("index.html");
            if (!file.Exists)
            {
                LogShellMissing(logger);
                return null;
            }

            using var reader = new StreamReader(file.CreateReadStream(), Encoding.UTF8);
            var text = reader.ReadToEnd();
            if (!HasExactlyOneMarker(text))
            {
                LogShellInvalid(logger);
                return null;
            }

            _template = text;
            return _template;
        }
    }

    private static bool HasExactlyOneMarker(string text) =>
        Count(text, BaseTag) == 1 && Count(text, TitleOpen) == 1 && Count(text, TitleClose) == 1 &&
        text.IndexOf(TitleOpen, StringComparison.Ordinal) < text.IndexOf(TitleClose, StringComparison.Ordinal);

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private string? RewriteManifest(IFileProvider files)
    {
        var file = files.GetFileInfo("manifest.webmanifest");
        if (!file.Exists)
        {
            return null;
        }

        try
        {
            using var stream = file.CreateReadStream();
            if (JsonNode.Parse(stream) is not JsonObject manifest ||
                !manifest.ContainsKey("name") || !manifest.ContainsKey("short_name"))
            {
                LogManifestInvalid(logger);
                return null;
            }

            manifest["name"] = display.Name;
            manifest["short_name"] = display.Name;
            return manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        }
        catch (JsonException)
        {
            LogManifestInvalid(logger);
            return null;
        }
    }

    // Defined by hand, not with the LoggerMessage source generator: with more than one logging class its LoggerMessage.g.cs came out in a
    // different order from build to build, which made the assembly, and so the image, non-reproducible.
    private static readonly Action<ILogger, Exception?> ShellMissing = LoggerMessage.Define(
        LogLevel.Error,
        new EventId(6101, nameof(ShellMissing)),
        "The web root has no index.html; the dashboard shell cannot be served.");

    private static readonly Action<ILogger, Exception?> ShellInvalid = LoggerMessage.Define(
        LogLevel.Error,
        new EventId(6102, nameof(ShellInvalid)),
        "index.html must contain exactly one '<base href=\"/\" />' and exactly one <title> element; the dashboard shell cannot be served.");

    private static readonly Action<ILogger, Exception?> ManifestInvalid = LoggerMessage.Define(
        LogLevel.Error,
        new EventId(6103, nameof(ManifestInvalid)),
        "manifest.webmanifest must be a JSON object with 'name' and 'short_name'; it cannot be served.");

    private static void LogShellMissing(ILogger logger) => ShellMissing(logger, null);

    private static void LogShellInvalid(ILogger logger) => ShellInvalid(logger, null);

    private static void LogManifestInvalid(ILogger logger) => ManifestInvalid(logger, null);
}

/// <summary>Serves the shell for its owned paths ahead of the static file middleware (which would serve the raw file).</summary>
public sealed class DashboardShellMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context, DashboardShell shell) =>
        DashboardShell.Owns(context.Request.Path) ? shell.WriteAsync(context) : next(context);
}
