using System.Net;
using CameraSecurityDashboard.Client.Services;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// Every request <see cref="HttpDashboardApi"/> issues is formed relative to the document base, so the client works
/// at the origin root and below the Home Assistant Ingress prefix. The media path alone is used exactly as the
/// server issued it: it is root-relative and already carries the prefix.
/// </summary>
public sealed class IngressUrlFormationTests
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

    private static readonly Guid SubscriptionId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public static TheoryData<string> Bases => DocumentBases.All;

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task EveryApiCallIsFormedRelativeToTheDocumentBase(string baseAddress)
    {
        var pathBase = DocumentBases.PathBase(baseAddress);
        var js = new JsCallRecorder();
        var requests = new List<(string Method, string Uri, bool Csrf)>();
        var outsideBase = new List<string>();
        var handler = new DashboardSecurityHandler(js, new StubHttpHandler(request =>
        {
            var uri = request.RequestUri!;
            requests.Add((request.Method.Method, uri.AbsoluteUri, request.Headers.Contains("X-CSRF-Token")));
            if (!uri.AbsoluteUri.StartsWith(baseAddress, StringComparison.Ordinal))
            {
                outsideBase.Add(uri.AbsoluteUri);
                return new(HttpStatusCode.NotFound);
            }

            return Respond(request.Method, RelativeToBase(uri.AbsolutePath, pathBase), pathBase);
        }), new Uri(baseAddress));
        using var http = new HttpClient(handler) { BaseAddress = new Uri(baseAddress) };
        var api = new HttpDashboardApi(http, js);

        _ = await api.GetBootstrapAsync();
        _ = await api.GetIncidentsAsync(1, 20, "sample-camera-01", "Person");
        var lease = await api.OpenMediaAsync("sample-camera-01");
        _ = await api.ActivateMediaAsync(lease.Path);
        _ = await api.RenewMediaAsync(lease.Path);
        _ = await api.RestartMediaAsync(lease.Path);
        await lease.DisposeAsync();
        var intent = await api.CreateAlarmIntentAsync();
        _ = await api.ConfirmAlarmAsync(intent.Id);
        _ = await api.StopAlarmAsync();
        var configuration = await api.GetConfigurationAsync();
        _ = await api.UpdateConfigurationAsync(configuration);
        _ = await api.GetPushInstallationsAsync(false);
        _ = await api.GetPushInstallationsAsync(true);
        _ = await api.EnrollPushAsync("Sample Display", "https://push.example.test/endpoint");
        _ = await api.TestPushAsync(SubscriptionId);
        await api.RevokePushAsync(SubscriptionId);

        Assert.Empty(outsideBase);
        Assert.Equal(
            [
                // The recent incidents are dispatched together with the bootstrap, not after it.
                ("GET", baseAddress + "api/v1/incidents?page=0&pageSize=5", false),
                ("GET", baseAddress + "api/v1/bootstrap", false),
                ("GET", baseAddress + "api/v1/incidents?page=1&pageSize=20&cameraId=sample-camera-01&activity=Person", false),
                ("POST", baseAddress + "api/v1/media/sessions", true),
                ("POST", baseAddress + "api/v1/media/sessions/abc123/activate", true),
                ("POST", baseAddress + "api/v1/media/sessions/abc123/renew", true),
                ("POST", baseAddress + "api/v1/media/sessions/abc123/restart", true),
                ("DELETE", baseAddress + "api/v1/media/sessions/abc123", true),
                ("POST", baseAddress + "api/v1/alarm/intents", true),
                ("POST", baseAddress + "api/v1/alarm/confirm", true),
                ("POST", baseAddress + "api/v1/alarm/stop", true),
                ("GET", baseAddress + "api/v1/configuration", false),
                ("PUT", baseAddress + "api/v1/configuration", true),
                ("GET", baseAddress + "api/v1/push/subscriptions", false),
                ("GET", baseAddress + "api/v1/admin/push/subscriptions", false),
                ("POST", baseAddress + "api/v1/push/subscriptions", true),
                ("POST", baseAddress + $"api/v1/push/subscriptions/{SubscriptionId:D}/test", true),
                ("DELETE", baseAddress + $"api/v1/push/subscriptions/{SubscriptionId:D}", true),
            ],
            requests);
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task ServerIssuedMediaPathIsUsedExactlyAsGiven(string baseAddress)
    {
        var pathBase = DocumentBases.PathBase(baseAddress);
        var issued = pathBase + "/api/v1/media/sessions/abc123";
        var js = new JsCallRecorder();
        using var http = new HttpClient(new StubHttpHandler(request =>
            Respond(request.Method, RelativeToBase(request.RequestUri!.AbsolutePath, pathBase), pathBase)))
        {
            BaseAddress = new Uri(baseAddress),
        };
        var api = new HttpDashboardApi(http, js);

        var lease = await api.OpenMediaAsync("sample-camera-01");
        await lease.DisposeAsync();

        Assert.Equal(issued, lease.Path);
        Assert.Contains(js.Calls, call => call.Identifier == "watchfloorMedia.track" && (string?)call.Arguments[0] == issued);
        Assert.Contains(js.Calls, call => call.Identifier == "watchfloorMedia.untrack" && (string?)call.Arguments[0] == issued);
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public void StateHubIsReachedRelativeToTheDocumentBase(string baseAddress)
    {
        Assert.Equal(baseAddress + "hubs/state", HttpDashboardApi.HubUri(new Uri(baseAddress)).AbsoluteUri);
    }

    /// <summary>The request path below the document base, or a marker that no route matches when it escaped the base.</summary>
    private static string RelativeToBase(string absolutePath, string pathBase) =>
        absolutePath.StartsWith(pathBase + "/", StringComparison.Ordinal)
            ? absolutePath[pathBase.Length..]
            : "!outside-the-document-base:" + absolutePath;

    private static HttpResponseMessage Respond(HttpMethod method, string relative, string pathBase) => relative switch
    {
        "/api/v1/bootstrap" => StubHttpHandler.Json(BootstrapJson),
        "/api/v1/incidents" => StubHttpHandler.Json("""{"items":[]}"""),
        "/api/v1/media/sessions" => StubHttpHandler.Json(
            $$"""{"path":"{{pathBase}}/api/v1/media/sessions/abc123","expiresAt":"2026-10-03T14:00:00Z"}"""),
        "/api/v1/media/sessions/abc123/activate" => StubHttpHandler.Json("{}"),
        "/api/v1/media/sessions/abc123/renew" or "/api/v1/media/sessions/abc123/restart" =>
            StubHttpHandler.Json("""{"expiresAt":"2026-10-03T14:05:00Z"}"""),
        "/api/v1/media/sessions/abc123" when method == HttpMethod.Delete => new(HttpStatusCode.NoContent),
        "/api/v1/alarm/intents" => StubHttpHandler.Json(
            """{"intentId":"33333333-3333-3333-3333-333333333333","expiresAt":"2026-10-03T14:00:30Z","enabledSirens":["Sample Camera 04 Siren"]}"""),
        "/api/v1/alarm/confirm" or "/api/v1/alarm/stop" => StubHttpHandler.Json("""{"state":"active"}"""),
        "/api/v1/configuration" => StubHttpHandler.Json(
            """{"revision":3,"configuration":{"enabledCameras":["sample-camera-01"],"enabledSirens":["sample-camera-04"]}}"""),
        "/api/v1/push/subscriptions" or "/api/v1/admin/push/subscriptions" when method == HttpMethod.Get =>
            StubHttpHandler.Json("""{"items":[]}"""),
        "/api/v1/push/subscriptions" when method == HttpMethod.Post => StubHttpHandler.Json(PushItem()),
        _ when relative == $"/api/v1/push/subscriptions/{SubscriptionId:D}/test" => StubHttpHandler.Json(
            """{"result":"unavailable","lastDeliveryAt":"2026-08-31T12:00:00+00:00"}"""),
        _ when relative == $"/api/v1/push/subscriptions/{SubscriptionId:D}" && method == HttpMethod.Delete =>
            new(HttpStatusCode.NoContent),
        _ => new(HttpStatusCode.NotFound),
    };

    private static string PushItem() =>
        $$"""{"id":"{{SubscriptionId:D}}","ownerId":"user-1","installationId":"app-a","installationName":"Sample Display","lastDeliveryAt":null,"lastDeliveryResult":null,"expired":false}""";
}
