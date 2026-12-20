using System.Collections.Concurrent;
using System.Net;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// The server requires the double-submit pair (cookie <c>dashboard_csrf</c> equal to header <c>X-CSRF-Token</c>) on every
/// non-GET request under <c>api/</c> and <c>hubs/</c>. The SignalR connection owns its own <see cref="HttpClient"/>, so its
/// negotiate and long-polling POST/DELETE bypass <see cref="DashboardSecurityHandler"/>: the connection options carry the
/// token instead. Browsers cannot set headers on a WebSocket, which the SignalR client documents and ignores.
/// </summary>
public sealed class HubConnectionCsrfTests
{
    private const string BootstrapJson = """
        {
          "stateSequence":12,"configurationRevision":7,
          "cameras":[{"id":"sample-camera-01","provider":"Reolink","primaryEligible":true,"persistentLive":true,"enabled":true}],
          "identity":{"userId":"user-1","role":"user","capabilities":{"monitor":true,"manageThisInstallation":true,"manageOwnPushSubscription":true,"operateAlarm":true,"manageGlobalConfiguration":false,"manageOtherInstallations":false,"viewSensitiveDiagnostics":false,"viewFullAudit":false}},
          "health":{"process":"healthy","homeAssistant":"connected","cameraSources":"healthy","mediaDelivery":"healthy","storage":"healthy"},
          "alarm":{"state":"stopped"}
        }
        """;

    public static TheoryData<string> Bases => DocumentBases.All;

    [Theory]
    [MemberData(nameof(Bases))]
    public void HubOptionsCarryTheCsrfTokenAndStayRelativeToTheDocumentBase(string baseAddress)
    {
        var options = OptionsOf(HttpDashboardApi.CreateHubConnectionBuilder(new Uri(baseAddress), JsCallRecorder.CsrfToken));

        Assert.Equal(baseAddress + "hubs/state", options.Url!.AbsoluteUri);
        Assert.Equal(new KeyValuePair<string, string>("X-CSRF-Token", JsCallRecorder.CsrfToken), Assert.Single(options.Headers));
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public void HubOptionsOmitTheHeaderWhenThereIsNoToken(string baseAddress)
    {
        var options = OptionsOf(HttpDashboardApi.CreateHubConnectionBuilder(new Uri(baseAddress), null));

        Assert.Equal(baseAddress + "hubs/state", options.Url!.AbsoluteUri);
        Assert.Empty(options.Headers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc\r\nX-Injected: 1")]
    [InlineData("abc\u0007def")]
    public void HubOptionsNeverCarryABlankOrControlCharacterToken(string token)
    {
        var options = OptionsOf(HttpDashboardApi.CreateHubConnectionBuilder(new Uri(DocumentBases.Ingress), token));

        Assert.Empty(options.Headers);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/api/hassio_ingress/tok/")]
    public async Task ConnectLiveSendsTheCookieTokenOnTheNegotiateRequest(string pathBase)
    {
        await using var server = new LoopbackServer();
        var js = new JsCallRecorder();
        using var http = new HttpClient { BaseAddress = server.BaseAddress(pathBase) };
        var api = new HttpDashboardApi(http, js);

        await Assert.ThrowsAsync<HttpRequestException>(() => api.ConnectLiveAsync(_ => Task.CompletedTask));

        var negotiate = await server.FirstRequest.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("POST", negotiate.Method);
        Assert.StartsWith(pathBase + "hubs/state/negotiate", negotiate.Target, StringComparison.Ordinal);
        Assert.Equal(JsCallRecorder.CsrfToken, negotiate.Headers["x-csrf-token"]);
        Assert.Equal(["watchfloorSecurity.csrfToken"], js.Identifiers);
    }

    [Fact]
    public async Task ConnectLiveSendsNoHeaderWhenTheCookieIsNotSet()
    {
        await using var server = new LoopbackServer();
        var js = new JsCallRecorder { Token = null };
        using var http = new HttpClient { BaseAddress = server.BaseAddress("/") };
        var api = new HttpDashboardApi(http, js);

        await Assert.ThrowsAsync<HttpRequestException>(() => api.ConnectLiveAsync(_ => Task.CompletedTask));

        var negotiate = await server.FirstRequest.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(negotiate.Headers.ContainsKey("x-csrf-token"));
        Assert.Equal(["watchfloorSecurity.csrfToken"], js.Identifiers);
    }

    [Fact]
    public async Task TokenIsReadAfterTheBootstrapAndARefusedConnectionStillDegradesToResynchronizing()
    {
        await using var server = new LoopbackServer();
        var events = new ConcurrentQueue<string>();
        var js = new JsCallRecorder { OnCall = identifier => events.Enqueue("js " + identifier) };
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToString("O");
        using var http = new HttpClient(new StubHttpHandler(request =>
        {
            events.Enqueue($"{request.Method.Method} {request.RequestUri!.AbsolutePath}");
            return request.RequestUri.AbsolutePath switch
            {
                "/api/v1/bootstrap" => StubHttpHandler.Json(BootstrapJson),
                "/api/v1/incidents" => StubHttpHandler.Json("""{"items":[]}"""),
                "/api/v1/media/sessions" => StubHttpHandler.Json(
                    $$"""{"path":"/api/v1/media/sessions/abc","expiresAt":"{{expiresAt}}"}"""),
                _ => new(HttpStatusCode.NoContent),
            };
        }))
        { BaseAddress = server.BaseAddress("/") };
        await using var state = new DashboardClientState(
            new HttpDashboardApi(http, js), new InMemoryPreferenceStore(), TimeProvider.System, js);

        await state.InitializeAsync();

        // The hub was refused, exactly as an unreachable or unauthorised hub always was: degraded, shell kept.
        Assert.Equal(ClientConnectionState.Resynchronizing, state.ConnectionState);
        Assert.NotNull(state.Bootstrap);
        var order = events.ToArray();
        var bootstrap = Array.IndexOf(order, "GET /api/v1/bootstrap");
        var cookieRead = Array.IndexOf(order, "js watchfloorSecurity.csrfToken");
        Assert.True(bootstrap >= 0 && cookieRead > bootstrap, "The cookie must be read after the bootstrap GET has set it: " + string.Join(" | ", order));
        var negotiate = await server.FirstRequest.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JsCallRecorder.CsrfToken, negotiate.Headers["x-csrf-token"]);
    }

    [Fact]
    public async Task AnyHubFailureThatSurfacesAsAnHttpRequestExceptionDegradesToResynchronizing()
    {
        var api = new ScriptedDashboardApi(
            () => DashboardBootstrap.CreateFixture(),
            () => throw new HttpRequestException("hub refused", null, HttpStatusCode.BadRequest));
        await using var state = new DashboardClientState(api, new InMemoryPreferenceStore());

        await state.InitializeAsync();

        Assert.Equal(ClientConnectionState.Resynchronizing, state.ConnectionState);
        Assert.NotNull(state.Bootstrap);
        Assert.Equal(1, api.LiveConnections);
    }

    private static HttpConnectionOptions OptionsOf(IHubConnectionBuilder builder)
    {
        using var provider = builder.Services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HttpConnectionOptions>>().Value;
    }
}
