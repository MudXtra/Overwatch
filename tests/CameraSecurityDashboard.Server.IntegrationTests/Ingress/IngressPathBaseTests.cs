using System.Net;
using System.Net.Http.Json;
using CameraSecurityDashboard.Server.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>
/// <see cref="IngressPathBase"/> on its own (Cartographer's IngressPathBaseTests, ported): a host whose only other part is an endpoint
/// that echoes what the middleware made of the request. A valid <c>X-Ingress-Path</c> becomes <c>Request.PathBase</c> and the path is
/// left alone (the Supervisor already stripped the prefix); anything else is ignored with one Warning per distinct value, and at most
/// 16 distinct values are remembered.
/// </summary>
public sealed class IngressPathBaseTests
{
    private const string Prefix = "/api/hassio_ingress/abc";

    [Theory]
    [InlineData("/api/hassio_ingress/abc", "/api/hassio_ingress/abc")]
    [InlineData("/api/hassio_ingress/abc/", "/api/hassio_ingress/abc")]
    [InlineData("/api/hassio_ingress/AbC-_123", "/api/hassio_ingress/AbC-_123")]
    public async Task AValidHeaderSetsThePathBaseAndLeavesThePathUntouched(string header, string expectedPathBase)
    {
        var logs = new CapturingLoggerProvider();
        using var host = await StartAsync(logs);

        var echo = await EchoAsync(host, "/settings/cameras?tab=1", header);

        Assert.Equal(expectedPathBase, echo.PathBase);
        Assert.Equal("/settings/cameras", echo.Path);
        Assert.Empty(Warnings(logs));
    }

    [Fact]
    public async Task APathThatRepeatsThePrefixIsNotStripped()
    {
        // UsePathBase would strip a matching prefix from the path. The Supervisor has already stripped it, so a path that still
        // starts with it is a real path of the app and must reach routing unchanged.
        var logs = new CapturingLoggerProvider();
        using var host = await StartAsync(logs);

        var echo = await EchoAsync(host, Prefix + "/api/v1/bootstrap", Prefix);

        Assert.Equal(Prefix, echo.PathBase);
        Assert.Equal(Prefix + "/api/v1/bootstrap", echo.Path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AnAbsentOrEmptyHeaderLeavesNoPathBaseAndLogsNothing(string? header)
    {
        var logs = new CapturingLoggerProvider();
        using var host = await StartAsync(logs);

        var echo = header is null ? await EchoAsync(host, "/history") : await EchoAsync(host, "/history", header);

        Assert.Equal(string.Empty, echo.PathBase);
        Assert.Equal("/history", echo.Path);
        Assert.Empty(Warnings(logs));
    }

    [Theory]
    [InlineData("api/hassio_ingress/abc")]
    [InlineData("x")]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData("/x")]
    [InlineData("/api/hassio_ingress/abc//")]
    [InlineData("/api/hassio_ingress/")]
    [InlineData("/api/hassio_ingress")]
    [InlineData("/API/hassio_ingress/abc")]
    [InlineData("/api/hassio ingress/abc")]
    [InlineData("/api/hassio_ingress/a\tb")]
    [InlineData("/api/hassio_ingress/\"abc")]
    [InlineData("/api/hassio_ingress/'abc")]
    [InlineData("/api/hassio_ingress/<abc")]
    [InlineData("/api/hassio_ingress/abc>")]
    // Shapes that would move the document, its media paths or its cookie somewhere else if they were believed.
    [InlineData("//evil.test")]
    [InlineData("/\\evil.test")]
    [InlineData("/api/hassio_ingress/t;Domain=evil.test")]
    [InlineData("/api/hassio_ingress/abc/def")]
    [InlineData("/api/hassio_ingress/../x")]
    [InlineData("/api/hassio_ingress/%2e%2e")]
    [InlineData("/api/hassio_ingress/a&b")]
    [InlineData("/api/hassio_ingress/a?b")]
    [InlineData("/api/hassio_ingress/a#b")]
    [InlineData("/api/hassio_ingress/a,b")]
    public async Task AnInvalidValueIsIgnoredWithExactlyOneWarning(string header)
    {
        var logs = new CapturingLoggerProvider();
        using var host = await StartAsync(logs);

        var echo = await EchoAsync(host, "/settings", header);

        Assert.Equal(string.Empty, echo.PathBase);
        Assert.Equal("/settings", echo.Path);
        var warning = Assert.Single(Warnings(logs));
        Assert.Equal(6001, warning.EventId.Id);
        Assert.Equal(header, warning.Properties["Value"]);
    }

    [Fact]
    public async Task EachDistinctInvalidValueIsReportedOnce()
    {
        var logs = new CapturingLoggerProvider();
        using var host = await StartAsync(logs);

        foreach (var value in new[] { "no-leading-slash", "no-leading-slash", "/with space", "no-leading-slash", "/with space" })
        {
            Assert.Equal(string.Empty, (await EchoAsync(host, "/", value)).PathBase);
        }

        Assert.Equal(["no-leading-slash", "/with space"], Warnings(logs).Select(warning => (string?)warning.Properties["Value"]));
    }

    [Fact]
    public async Task AtMostSixteenDistinctInvalidValuesAreRemembered()
    {
        // The values come from a header; remembering every one of them would let a caller grow the set without bound.
        var logs = new CapturingLoggerProvider();
        using var host = await StartAsync(logs);
        var values = Enumerable.Range(0, 20).Select(index => $"invalid-{index:D2}").ToArray();

        foreach (var value in values.Concat(values))
        {
            Assert.Equal(string.Empty, (await EchoAsync(host, "/", value)).PathBase);
        }

        Assert.Equal(values.Take(16), Warnings(logs).Select(warning => (string?)warning.Properties["Value"]));
    }

    [Theory]
    [InlineData(Prefix, Prefix)]
    [InlineData(Prefix, "/api/hassio_ingress/other")]
    public async Task ARepeatedHeaderIsIgnored(string first, string second)
    {
        var logs = new CapturingLoggerProvider();
        using var host = await StartAsync(logs);

        var echo = await EchoAsync(host, "/settings", first, second);

        Assert.Equal(string.Empty, echo.PathBase);
        Assert.Equal("/settings", echo.Path);
        var warning = Assert.Single(Warnings(logs));
        Assert.Equal($"{first},{second}", warning.Properties["Value"]);
    }

    private static IReadOnlyList<CapturedLog> Warnings(CapturingLoggerProvider logs) => logs.Of<IngressPathBase>(LogLevel.Warning);

    private static async Task<IHost> StartAsync(CapturingLoggerProvider logs)
    {
        var host = new HostBuilder()
            .ConfigureLogging(logging => logging.AddProvider(logs))
            .ConfigureWebHost(web => web
                .UseTestServer()
                .Configure(app =>
                {
                    app.UseMiddleware<IngressPathBase>();
                    app.Run(context => context.Response.WriteAsJsonAsync(new PathEcho(
                        context.Request.PathBase.Value ?? string.Empty, context.Request.Path.Value ?? string.Empty)));
                }))
            .Build();
        await host.StartAsync();
        return host;
    }

    /// <summary>GET <paramref name="path"/> with one <c>X-Ingress-Path</c> header line per value (none when no value is given).</summary>
    private static async Task<PathEcho> EchoAsync(IHost host, string path, params string[] ingressPath)
    {
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (ingressPath.Length > 0)
        {
            Assert.True(request.Headers.TryAddWithoutValidation(IngressPathBase.HeaderName, ingressPath));
        }

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<PathEcho>() ?? throw new InvalidOperationException("No echo.");
    }

    private sealed record PathEcho(string PathBase, string Path);

    [Fact]
    public async Task ATokenLongerThanTheBoundIsIgnored()
    {
        var logs = new CapturingLoggerProvider();
        using var host = await StartAsync(logs);

        Assert.Equal(new string('a', 128), (await EchoAsync(host, "/", "/api/hassio_ingress/" + new string('a', 128))).PathBase[20..]);
        Assert.Equal(string.Empty, (await EchoAsync(host, "/", "/api/hassio_ingress/" + new string('a', 129))).PathBase);
        Assert.Single(Warnings(logs));
    }
}
