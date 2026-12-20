using System.Net;
using System.Text;
using CameraSecurityDashboard.Client.Services;
using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.Tests;

public sealed class HttpDashboardApiTests
{
    [Fact]
    public async Task CancelledConsumerStillTracksServerCreatedLeaseForCleanup()
    {
        using var cancellation = new CancellationTokenSource();
        var js = new CancellationAwareJsRuntime();
        using var http = new HttpClient(new FixtureHandler(_ =>
        {
            cancellation.Cancel();
            return Json("{\"path\":\"/api/v1/media/sessions/cancelled\",\"expiresAt\":\"2026-10-03T14:00:00Z\"}");
        }))
        { BaseAddress = new Uri("https://dashboard.test") };
        var api = new HttpDashboardApi(http, js);
        try { _ = await api.OpenMediaAsync("sample-camera-01", cancellation.Token); }
        catch (OperationCanceledException) { }
        Assert.Contains("watchfloorMedia.track", js.Identifiers);
    }

    private sealed class CancellationAwareJsRuntime : IJSRuntime
    {
        public List<string> Identifiers { get; } = [];
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Identifiers.Add(identifier);
            return ValueTask.FromResult(default(TValue)!);
        }
    }

    [Fact]
    public async Task OfflineReleaseRetainsPageCloseCleanupRegistration()
    {
        var js = new RecordingJsRuntime();
        using var http = new HttpClient(new FixtureHandler(request => request.Method == HttpMethod.Post
            ? Json("{\"path\":\"/api/v1/media/sessions/offline\",\"expiresAt\":\"2026-10-03T14:00:00Z\"}")
            : throw new HttpRequestException("offline")))
        { BaseAddress = new Uri("https://dashboard.test") };
        var api = new HttpDashboardApi(http, js);
        var lease = await api.OpenMediaAsync("sample-camera-01");
        await Assert.ThrowsAsync<HttpRequestException>(async () => await lease.DisposeAsync());
        Assert.DoesNotContain("watchfloorMedia.untrack", js.Identifiers);
    }

    [Fact]
    public async Task SharedCameraLeaseSurvivesPromotionUntilLastSurfaceReleases()
    {
        var creates = 0;
        var releases = 0;
        var handler = new FixtureHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                creates++;
                return Json("{\"path\":\"/api/v1/media/sessions/shared\",\"expiresAt\":\"2026-10-03T14:00:00Z\"}");
            }
            releases++;
            return new(HttpStatusCode.NoContent);
        });
        var api = CreateApi(handler);
        var rail = await api.OpenMediaAsync("sample-camera-01");
        var main = await api.OpenMediaAsync("sample-camera-01");
        Assert.Equal(1, creates);
        Assert.Equal(rail.Path, main.Path);
        await rail.DisposeAsync();
        Assert.Equal(0, releases);
        await main.DisposeAsync();
        await main.DisposeAsync();
        Assert.Equal(1, releases);
    }

    [Fact]
    public async Task ASlowCameraDoesNotHoldOtherCamerasMediaSessions()
    {
        var slowRelease = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncFixtureHandler(async request =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            return body.Contains("\"sample-camera-05\"", StringComparison.Ordinal)
                ? await slowRelease.Task
                : Json("{\"path\":\"/api/v1/media/sessions/fast\",\"expiresAt\":\"2026-10-03T14:00:00Z\"}");
        });
        var api = CreateApi(handler);

        var slow = api.OpenMediaAsync("sample-camera-05");
        var fast = await api.OpenMediaAsync("sample-camera-01").WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("/api/v1/media/sessions/fast", fast.Path);
        Assert.False(slow.IsCompleted);
        slowRelease.SetResult(Json("{\"path\":\"/api/v1/media/sessions/slow\",\"expiresAt\":\"2026-10-03T14:00:00Z\"}"));
        Assert.Equal("/api/v1/media/sessions/slow", (await slow).Path);
    }

    [Fact]
    public async Task ConcurrentRequestsForOneCameraShareOneSessionCreation()
    {
        var creates = 0;
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncFixtureHandler(request =>
        {
            if (request.Method == HttpMethod.Post) { Interlocked.Increment(ref creates); return release.Task; }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var api = CreateApi(handler);

        var first = api.OpenMediaAsync("sample-camera-01");
        var second = api.OpenMediaAsync("sample-camera-01");
        release.SetResult(Json("{\"path\":\"/api/v1/media/sessions/shared\",\"expiresAt\":\"2026-10-03T14:00:00Z\"}"));
        var leases = await Task.WhenAll(first, second);

        Assert.Equal(1, creates);
        Assert.Equal(leases[0].Path, leases[1].Path);
    }

    [Fact]
    public async Task AFailedCreationIsNotCachedAndCanBeRetried()
    {
        var attempts = 0;
        var handler = new FixtureHandler(_ => ++attempts == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Json("{\"path\":\"/api/v1/media/sessions/retry\",\"expiresAt\":\"2026-10-03T14:00:00Z\"}"));
        var api = CreateApi(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => api.OpenMediaAsync("sample-camera-01"));
        Assert.Equal("/api/v1/media/sessions/retry", (await api.OpenMediaAsync("sample-camera-01")).Path);
    }

    [Fact]
    public async Task CorrectedBootstrapAndIncidentContractsPreserveAuthorityEnablementAndOpaqueSnapshots()
    {
        var handler = new FixtureHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/bootstrap" => Json("""
                {
                  "stateSequence":12,"configurationRevision":7,
                  "cameras":[{"id":"sample-camera-01","provider":"Reolink","primaryEligible":true,"persistentLive":true,"enabled":false}],
                  "identity":{"userId":"user-1","role":"user","capabilities":{"monitor":true,"manageThisInstallation":true,"manageOwnPushSubscription":true,"operateAlarm":true,"manageGlobalConfiguration":false,"manageOtherInstallations":false,"viewSensitiveDiagnostics":false,"viewFullAudit":false}},
                  "health":{"process":"healthy","homeAssistant":"connected","cameraSources":"healthy","mediaDelivery":"healthy","storage":"healthy"},
                  "alarm":{"state":"stopped"}
                }
                """),
            "/api/v1/incidents" => Json("""
                {"items":[{"id":"22222222-2222-2222-2222-222222222222","startedAt":"2026-08-31T12:00:00+00:00","lastEventAt":"2026-08-31T12:00:01+00:00","highestPriority":"Person","cameraIds":["sample-camera-01"],"events":[{"cameraId":"sample-camera-01","activity":"Person","occurredAt":"2026-08-31T12:00:00+00:00"}],"snapshotIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}]}
                """),
            _ => new(HttpStatusCode.NotFound),
        });
        var api = CreateApi(handler);

        var bootstrap = await api.GetBootstrapAsync();

        Assert.Equal("user-1", bootstrap.Identity.UserId);
        Assert.Equal("user", bootstrap.Identity.Role);
        Assert.False(bootstrap.Capabilities.ManageGlobalConfiguration);
        Assert.False(Assert.Single(bootstrap.Cameras).Enabled);
        var incident = Assert.Single(bootstrap.RecentIncidents);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", incident.SnapshotId);
        Assert.Equal("Person", Assert.Single(incident.Events!).Activity);
    }

    [Fact]
    public async Task CorrectedAlarmPushAndRevisionConflictContractsRemainTruthful()
    {
        var subscriptionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var handler = new FixtureHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/alarm/intents" => Json("""
                {"intentId":"33333333-3333-3333-3333-333333333333","expiresAt":"2026-08-31T12:00:30+00:00","enabledSirens":["Sample Camera 04 Siren","Sample Camera 08 Siren"]}
                """),
            "/api/v1/push/subscriptions" => Json($$"""
                {"items":[{"id":"{{subscriptionId}}","ownerId":"user-1","installationId":"app-a","installationName":"Sample Display","lastDeliveryAt":"2026-08-31T12:00:00+00:00","lastDeliveryResult":"unavailable","expired":false}]}
                """),
            "/api/v1/configuration" when request.Method == HttpMethod.Put => new(HttpStatusCode.Conflict),
            _ => new(HttpStatusCode.NotFound),
        });
        var api = CreateApi(handler);

        var intent = await api.CreateAlarmIntentAsync();
        var push = Assert.Single(await api.GetPushInstallationsAsync(false));

        Assert.Equal(["Sample Camera 04 Siren", "Sample Camera 08 Siren"], intent.EnabledSirens);
        Assert.Equal("unavailable", push.LastDeliveryResult);
        Assert.DoesNotContain("endpoint", System.Text.Json.JsonSerializer.Serialize(push), StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<ConfigurationRevisionConflictException>(() => api.UpdateConfigurationAsync(
            new(1, ["sample-camera-01"], ["sample-camera-04"])));
    }

    [Fact]
    public async Task NamedInventoryEnablementConflictIsDistinctFromARevisionConflict()
    {
        var handler = new FixtureHandler(request => request.RequestUri!.AbsolutePath == "/api/v1/configuration"
            ? new(HttpStatusCode.Conflict)
            {
                Content = new StringContent(
                    """{"error":"camera-enablement-managed-by-inventory","currentRevision":4}""",
                    System.Text.Encoding.UTF8,
                    "application/json"),
            }
            : new(HttpStatusCode.NotFound));
        var api = CreateApi(handler);

        await Assert.ThrowsAsync<CameraEnablementManagedByInventoryException>(() => api.UpdateConfigurationAsync(
            new(1, ["sample-camera-01"], ["sample-camera-04"])));
    }

    [Fact]
    public async Task SecurityHandlerAddsCsrfAndNeverStartsLoginOnUnauthorizedApiResponse()
    {
        string? observedCsrf = null;
        var js = new RecordingJsRuntime();
        var inner = new FixtureHandler(request =>
        {
            observedCsrf = request.Headers.GetValues("X-CSRF-Token").Single();
            return new(HttpStatusCode.Unauthorized);
        });
        var baseAddress = new Uri("https://dashboard.test:18443/");
        using var http = new HttpClient(new DashboardSecurityHandler(js, inner, baseAddress))
        {
            BaseAddress = baseAddress,
        };

        using var response = await http.PostAsync("api/v1/alarm/stop", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("proof", observedCsrf);
        // Ingress has no login flow: a 401 means "not opened from the sidebar", and nothing may navigate.
        Assert.DoesNotContain("watchfloorSecurity.beginLogin", js.Identifiers);
    }

    private static HttpDashboardApi CreateApi(HttpMessageHandler handler) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://dashboard.test/") },
        new NoOpJsRuntime());

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class AsyncFixtureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => response(request);
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(response(request));
    }

    private sealed class RecordingJsRuntime : IJSRuntime
    {
        public List<string> Identifiers { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            Identifiers.Add(identifier);
            object? value = identifier == "watchfloorSecurity.csrfToken" ? "proof" : default(TValue);
            return ValueTask.FromResult((TValue?)value!);
        }
    }

    private sealed class NoOpJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }
}
