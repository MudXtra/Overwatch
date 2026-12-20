using System.Net;
using CameraSecurityDashboard.Server.IntegrationTests.Support;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>
/// The Blazor WebAssembly runtime fetches ICU data (<c>.dat</c>) and timezone data (<c>.blat</c>) by name next to the assemblies;
/// a 404 for either stops the runtime before the first component renders. The default content-type provider knows neither.
/// </summary>
public sealed class IngressStaticAssetTests
{
    [Theory]
    [InlineData("_framework/icudt_EFIGS.abc123.dat", "application/octet-stream")]
    [InlineData("_framework/dotnet.timezones.abc123.blat", "application/octet-stream")]
    [InlineData("_framework/dotnet.native.abc123.wasm", "application/wasm")]
    [InlineData("_framework/dotnet.runtime.abc123.js.map", "application/json")]
    [InlineData("_framework/dotnet.native.abc123.wasm.br", "application/x-brotli")]
    [InlineData("css/app.css", "text/css")]
    [InlineData("js/watchfloor-live.js", "text/javascript")]
    [InlineData("fonts/LiberationSans-Regular.ttf", "application/x-font-ttf")]
    public async Task EveryKindOfFileTheBlazorPublishEmitsIsServedWithItsBytes(string path, string contentType)
    {
        await using var factory = new IngressFactory();
        var bytes = new byte[] { 1, 2, 3, 4, 5, 250 };
        var file = Path.Combine(factory.WebRoot, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllBytesAsync(file, bytes);
        using var client = factory.CreateIngressClient(browser: false);

        using var response = await client.GetAsync("/" + path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith(contentType, response.Content.Headers.ContentType?.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("br", "br")]
    [InlineData("gzip, deflate, br", "br")]
    [InlineData("gzip", "gzip")]
    [InlineData("br;q=0, gzip", "gzip")]
    [InlineData("identity", null)]
    public async Task APrecompressedSiblingIsServedOnlyWhenAccepted(string acceptEncoding, string? expected)
    {
        await using var factory = new IngressFactory();
        var directory = Path.Combine(factory.WebRoot, "_framework");
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, "dotnet.native.abcdef1234.wasm"), [1, 1, 1, 1]);
        await File.WriteAllBytesAsync(Path.Combine(directory, "dotnet.native.abcdef1234.wasm.br"), [2, 2]);
        await File.WriteAllBytesAsync(Path.Combine(directory, "dotnet.native.abcdef1234.wasm.gz"), [3, 3, 3]);
        using var client = factory.CreateIngressClient(browser: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/_framework/dotnet.native.abcdef1234.wasm");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", acceptEncoding);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/wasm", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(expected is null ? [] : [expected], response.Content.Headers.ContentEncoding);
        Assert.Equal(expected switch { "br" => [2, 2], "gzip" => [3, 3, 3], _ => [1, 1, 1, 1] },
            await response.Content.ReadAsByteArrayAsync());
        Assert.Contains("Accept-Encoding", response.Headers.Vary);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData("css/app.css")]
    [InlineData("_framework/blazor.webassembly.js")]
    [InlineData("_content/MudBlazor/MudBlazor.min.css")]
    public async Task AFileWithoutAContentHashInItsNameRevalidates(string path)
    {
        await using var factory = new IngressFactory();
        var file = Path.Combine(factory.WebRoot, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "body{}");
        using var client = factory.CreateIngressClient(browser: false);

        using var response = await client.GetAsync("/" + path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        Assert.NotNull(response.Headers.ETag);
    }

    [Fact]
    public async Task AFileOfAnUnmappedTypeIsNotServed()
    {
        await using var factory = new IngressFactory();
        await File.WriteAllTextAsync(Path.Combine(factory.WebRoot, "secrets.unmapped-extension"), "not for the browser");
        using var client = factory.CreateIngressClient(browser: false);

        using var response = await client.GetAsync("/secrets.unmapped-extension");

        // Not the file: unknown types are refused by the static file middleware and fall through (an extension is never a SPA route).
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
