using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace CameraSecurityDashboard.Server.Shell;

/// <summary>
/// Serves the publish step's precompressed <c>.br</c>/<c>.gz</c> siblings when the browser accepts them, and sets cache
/// policy: fingerprinted framework/content files (their name carries the content hash) are immutable for a year, everything
/// else revalidates with its ETag. The shell itself is never reached here; it stays <c>no-store</c>.
/// </summary>
public sealed partial class StaticAssetNegotiation(RequestDelegate next, IWebHostEnvironment environment)
{
    internal const string EncodingItem = "static-asset-encoding";
    internal const string ImmutableCacheControl = "public, max-age=31536000, immutable";
    internal const string RevalidateCacheControl = "no-cache";
    private static readonly FileExtensionContentTypeProvider ContentTypes = CreateContentTypes();
    private readonly IFileProvider _files = environment.WebRootFileProvider;

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var path = request.Path.Value;
        if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) && path is not null &&
            !path.EndsWith(".br", StringComparison.Ordinal) && !path.EndsWith(".gz", StringComparison.Ordinal) &&
            _files.GetFileInfo(path) is { Exists: true, IsDirectory: false })
        {
            var accepted = request.Headers.AcceptEncoding.ToString();
            var encoding = Accepts(accepted, "br") && _files.GetFileInfo(path + ".br").Exists ? "br"
                : Accepts(accepted, "gzip") && _files.GetFileInfo(path + ".gz").Exists ? "gzip"
                : null;
            if (encoding is not null)
            {
                context.Items[EncodingItem] = (encoding, path);
                request.Path = path + (encoding == "br" ? ".br" : ".gz");
            }
        }

        return next(context);
    }

    /// <summary>Static-file response hook: restores the original type, declares the encoding and sets cache policy.</summary>
    public static void PrepareResponse(StaticFileResponseContext context)
    {
        var headers = context.Context.Response.Headers;
        var requested = context.Context.Request.Path.Value ?? string.Empty;
        if (context.Context.Items[EncodingItem] is (string encoding, string original))
        {
            headers.ContentEncoding = encoding;
            headers.ContentType = ContentTypes.TryGetContentType(original, out var type) ? type : WasmOrOctet(original);
            requested = original;
        }

        headers.Vary = HeaderNames.AcceptEncoding;
        headers.CacheControl = Fingerprinted().IsMatch(requested) ? ImmutableCacheControl : RevalidateCacheControl;
    }

    /// <summary>
    /// The default provider plus what this app publishes and the default does not know. The publish step emits precompressed
    /// .br siblings (normalize-publish.sh), served as raw Brotli bytes like .gz when requested by name. Blazor WebAssembly
    /// publishes ICU data (.dat), timezone data (.blat) and source maps (.map); a 404 on those stops the runtime from starting.
    /// </summary>
    public static FileExtensionContentTypeProvider CreateContentTypes()
    {
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".br"] = "application/x-brotli";
        types.Mappings[".dat"] = "application/octet-stream";
        types.Mappings[".blat"] = "application/octet-stream";
        types.Mappings[".map"] = "application/json";
        return types;
    }

    internal static bool Accepts(string acceptEncoding, string coding)
    {
        foreach (var part in acceptEncoding.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split(';', StringSplitOptions.TrimEntries);
            if (!pieces[0].Equals(coding, StringComparison.OrdinalIgnoreCase)) continue;
            var quality = pieces.Skip(1).FirstOrDefault(piece => piece.StartsWith("q=", StringComparison.OrdinalIgnoreCase));
            return quality is null || !double.TryParse(quality[2..], System.Globalization.CultureInfo.InvariantCulture, out var q) || q > 0;
        }

        return false;
    }

    private static string WasmOrOctet(string path) =>
        path.EndsWith(".wasm", StringComparison.Ordinal) ? "application/wasm" : "application/octet-stream";

    // _framework/name.{10-char content hash}.ext and _content/*/name.{hash}.ext, as emitted by the .NET 10 publish.
    [GeneratedRegex(@"^/_(framework|content)/.+\.[a-z0-9]{10}\.[a-z0-9.]+$")]
    private static partial Regex Fingerprinted();
}
