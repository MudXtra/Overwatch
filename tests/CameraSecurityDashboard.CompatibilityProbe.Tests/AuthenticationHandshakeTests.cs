using System.Net;
using System.Text;
using CameraSecurityDashboard.CompatibilityProbe;

namespace CameraSecurityDashboard.CompatibilityProbe.Tests;

public sealed class AuthenticationHandshakeTests
{
    [Theory]
    [InlineData("/auth/login_flow/disposable-flow", 307)]
    [InlineData("/auth/login_flow/disposable-flow", 308)]
    [InlineData("/auth/token", 307)]
    [InlineData("/auth/token", 308)]
    [InlineData("/auth/revoke", 307)]
    [InlineData("/auth/revoke", 308)]
    public async Task SecretBearingAuthenticationRequestsRejectRedirects(string redirectedPath, int statusCode)
    {
        foreach (var target in new[] { "https://ha.invalid/redirected", "https://attacker.invalid/capture" })
        {
            var handler = new RedirectingAuthenticationHandler(redirectedPath, (HttpStatusCode)statusCode, target);
            using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
            var client = new HomeAssistantAuthenticationClient(httpClient, new SessionProbe());

            var exception = await Assert.ThrowsAsync<ProbeStageException>(
                () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

            Assert.DoesNotContain(target, exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("/redirected", handler.Paths);
            Assert.DoesNotContain("/capture", handler.Paths);
        }
    }

    [Fact]
    public void LiveHttpHandlerDisablesAutomaticRedirects()
    {
        using var handler = ProbeProgram.CreateLiveHttpHandler();

        Assert.False(handler.AllowAutoRedirect);
    }

    [Theory]
    [InlineData("/auth/login_flow/disposable-flow", 307)]
    [InlineData("/auth/login_flow/disposable-flow", 308)]
    [InlineData("/auth/token", 307)]
    [InlineData("/auth/token", 308)]
    [InlineData("/auth/revoke", 307)]
    [InlineData("/auth/revoke", 308)]
    public async Task LiveHttpHandlerNeverForwardsSecretBearingRedirects(string redirectedPath, int statusCode)
    {
        foreach (var crossOrigin in new[] { false, true })
        {
            await using var destination = new LoopbackAuthenticationServer();
            var location = crossOrigin ? new Uri(destination.Origin, "capture") : new Uri("/capture", UriKind.Relative);
            await using var source = new LoopbackAuthenticationServer(redirectedPath, (HttpStatusCode)statusCode, location);
            using var httpClient = new HttpClient(ProbeProgram.CreateLiveHttpHandler()) { BaseAddress = source.Origin };
            var client = new HomeAssistantAuthenticationClient(httpClient, new SessionProbe());

            var exception = await Assert.ThrowsAsync<ProbeStageException>(
                () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

            Assert.DoesNotContain(source.ReceivedRequests, request => request.Path == "/capture");
            Assert.Empty(destination.ReceivedRequests);
            Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("/auth/login_flow")]
    [InlineData("/auth/token")]
    public async Task AuthenticationJsonBodiesRejectDeclaredAndChunkedOverLimitResponses(string path)
    {
        foreach (var declareLength in new[] { true, false })
        {
            using var httpClient = new HttpClient(new OversizedAuthenticationHandler(path, declareLength))
            {
                BaseAddress = new Uri("https://ha.invalid/"),
            };
            var client = new HomeAssistantAuthenticationClient(httpClient, new SessionProbe());

            var exception = await Assert.ThrowsAsync<ProbeStageException>(
                () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

            Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
        }
    }
    [Fact]
    public async Task DisposableAuthorizationCodeSessionPropagatesAdminThenRevokes()
    {
        var handler = new AuthenticationHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        var sessionProbe = new SessionProbe();
        var client = new HomeAssistantAuthenticationClient(httpClient, sessionProbe);

        var evidence = await client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None);

        Assert.True(evidence.AdministratorClaimPropagated);
        Assert.True(evidence.AuthenticatedWebSocketClosed);
        Assert.True(evidence.RevocationRejectedToken);
        Assert.Equal(["/auth/login_flow", "/auth/login_flow/disposable-flow", "/auth/token", "/auth/revoke"], handler.Paths);
        Assert.Equal("application/x-www-form-urlencoded", handler.ContentTypes["/auth/revoke"]);
        Assert.Equal("fixture-access-token", sessionProbe.ProbedAccessToken);
        Assert.Equal("fixture-access-token", sessionProbe.RejectedAccessToken);
        Assert.DoesNotContain("fixture", evidence.Mechanism, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AuthenticationFailureDoesNotEchoResponseBodyOrCredentials()
    {
        using var httpClient = new HttpClient(new FailureHandler()) { BaseAddress = new Uri("https://ha.invalid/") };
        var client = new HomeAssistantAuthenticationClient(httpClient, new SessionProbe());

        var exception = await Assert.ThrowsAsync<ProbeStageException>(
            () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

        Assert.Equal("login-flow-start", exception.Stage);
        Assert.DoesNotContain("fixture-password", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-secret-body", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ha.invalid", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InternalAuthenticationCancellationIsSanitizedAtTheAuthenticationStage()
    {
        using var httpClient = new HttpClient(new InternallyCancelledAuthenticationHandler())
        {
            BaseAddress = new Uri("https://ha.invalid/"),
        };
        var client = new HomeAssistantAuthenticationClient(httpClient, new SessionProbe());

        var exception = await Assert.ThrowsAsync<ProbeStageException>(
            () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

        Assert.Equal("login-flow-start", exception.Stage);
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostExchangeFailureStillRevokesOnlyTheProbeCreatedRefreshToken()
    {
        var handler = new AuthenticationHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        var client = new HomeAssistantAuthenticationClient(httpClient, new FailingSessionProbe());

        var exception = await Assert.ThrowsAsync<ProbeStageException>(
            () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

        Assert.Equal("administrator-role-session", exception.Stage);
        Assert.Contains("/auth/revoke", handler.Paths);
        Assert.Equal("fixture-refresh-token", handler.RevokedToken);
        Assert.NotEqual("fixture-pre-existing-token", handler.RevokedToken);
        Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SessionFailureKind.CurrentUserParsing)]
    [InlineData(SessionFailureKind.WebSocketClose)]
    public async Task EveryPostExchangeSessionFailureRevokesOnlyTheReturnedRefreshToken(SessionFailureKind failureKind)
    {
        var handler = new AuthenticationHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        var client = new HomeAssistantAuthenticationClient(httpClient, new StageSpecificFailingSessionProbe(failureKind));

        var exception = await Assert.ThrowsAsync<ProbeStageException>(
            () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

        Assert.Equal("administrator-role-session", exception.Stage);
        Assert.Equal("fixture-refresh-token", handler.RevokedToken);
        Assert.NotEqual("fixture-pre-existing-token", handler.RevokedToken);
        Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationAfterExchangeUsesIndependentCleanupToken()
    {
        var handler = new AuthenticationHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        using var cancellation = new CancellationTokenSource();
        var client = new HomeAssistantAuthenticationClient(httpClient, new CancellingSessionProbe(cancellation));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.ProbeAsync("fixture-user", "fixture-password", cancellation.Token));

        Assert.Equal("fixture-refresh-token", handler.RevokedToken);
        Assert.False(handler.RevokeCancellationRequested);
    }

    [Fact]
    public async Task CallerCancellationAfterSessionProbeCannotCancelRevocation()
    {
        var handler = new AuthenticationHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        using var cancellation = new CancellationTokenSource();
        var client = new HomeAssistantAuthenticationClient(httpClient, new SuccessfulCancellingSessionProbe(cancellation));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.ProbeAsync("fixture-user", "fixture-password", cancellation.Token));

        Assert.Equal("fixture-refresh-token", handler.RevokedToken);
        Assert.False(handler.RevokeCancellationRequested);
    }

    [Fact]
    public async Task CleanupFailurePreservesPrimarySanitizedStage()
    {
        var handler = new AuthenticationHandler(rejectRevocation: true);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        var client = new HomeAssistantAuthenticationClient(httpClient, new FailingSessionProbe());

        var exception = await Assert.ThrowsAsync<ProbeStageException>(
            () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

        Assert.Equal("administrator-role-session", exception.Stage);
        Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InternalNormalRevocationCancellationIsSanitizedAsSessionRevoke()
    {
        var handler = new InternallyCancelledRevocationHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        var client = new HomeAssistantAuthenticationClient(httpClient, new SessionProbe());

        var exception = await Assert.ThrowsAsync<ProbeStageException>(
            () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

        Assert.Equal("session-revoke", exception.Stage);
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InternalBestEffortRevocationCancellationPreservesPrimarySessionStage()
    {
        var handler = new InternallyCancelledRevocationHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        var client = new HomeAssistantAuthenticationClient(httpClient, new FailingSessionProbe());

        var exception = await Assert.ThrowsAsync<ProbeStageException>(
            () => client.ProbeAsync("fixture-user", "fixture-password", CancellationToken.None));

        Assert.Equal("administrator-role-session", exception.Stage);
        Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IntegrationVersionsUseCoreVersionAndSanitizedDeviceRegistryMetadata()
    {
        const string config = """
            {"version":"2026.8.1","components":["reolink","reolink.camera","mqtt","mqtt.camera","go2rtc"]}
            """;
        const string devices = """
            [
              {"manufacturer":"tsightler/ring-mqtt","model":"Ring Camera","sw_version":"5.8.0","name":"Private camera name"},
              {"manufacturer":"Reolink","model":"RLC fixture","sw_version":"v3.1 fixture","name":"Private Reolink name"}
            ]
            """;

        var integrations = LiveEvidenceMapper.MapIntegrations(config, devices);

        Assert.Equal(["Reolink", "Ring-MQTT", "go2rtc"], integrations.Select(item => item.Provider));
        Assert.Equal("Home Assistant Core 2026.8.1", integrations[0].Version);
        Assert.Equal("5.8.0", integrations[1].Version);
        Assert.DoesNotContain(integrations, item => item.ToString().Contains("Private", StringComparison.Ordinal));
    }

    private sealed class SessionProbe : IHomeAssistantSessionProbe
    {
        public string? ProbedAccessToken { get; private set; }

        public string? RejectedAccessToken { get; private set; }

        public Task<CurrentUserSessionEvidence> ProbeAndCloseAsync(string accessToken, CancellationToken cancellationToken)
        {
            ProbedAccessToken = accessToken;
            return Task.FromResult(new CurrentUserSessionEvidence(true, true, true));
        }

        public Task<bool> IsRejectedAsync(string accessToken, CancellationToken cancellationToken)
        {
            RejectedAccessToken = accessToken;
            return Task.FromResult(true);
        }
    }

    private sealed class FailingSessionProbe : IHomeAssistantSessionProbe
    {
        public Task<CurrentUserSessionEvidence> ProbeAndCloseAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("fixture-pre-existing-token must not escape");

        public Task<bool> IsRejectedAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected rejection probe.");
    }

    public enum SessionFailureKind
    {
        CurrentUserParsing,
        WebSocketClose,
    }

    private sealed class StageSpecificFailingSessionProbe(SessionFailureKind failureKind) : IHomeAssistantSessionProbe
    {
        public Task<CurrentUserSessionEvidence> ProbeAndCloseAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(failureKind == SessionFailureKind.CurrentUserParsing
                ? "fixture current-user parse failure"
                : "fixture WebSocket close failure");

        public Task<bool> IsRejectedAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected rejection probe.");
    }

    private sealed class CancellingSessionProbe(CancellationTokenSource cancellation) : IHomeAssistantSessionProbe
    {
        public Task<CurrentUserSessionEvidence> ProbeAndCloseAsync(string accessToken, CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            return Task.FromCanceled<CurrentUserSessionEvidence>(cancellationToken);
        }

        public Task<bool> IsRejectedAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected rejection probe.");
    }

    private sealed class SuccessfulCancellingSessionProbe(CancellationTokenSource cancellation) : IHomeAssistantSessionProbe
    {
        public Task<CurrentUserSessionEvidence> ProbeAndCloseAsync(string accessToken, CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            return Task.FromResult(new CurrentUserSessionEvidence(true, true, true));
        }

        public Task<bool> IsRejectedAsync(string accessToken, CancellationToken cancellationToken) =>
            Task.FromCanceled<bool>(cancellationToken);
    }

    private class AuthenticationHandler(bool rejectRevocation = false) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        public Dictionary<string, string?> ContentTypes { get; } = new(StringComparer.Ordinal);

        public string? RevokedToken { get; private set; }

        public bool RevokeCancellationRequested { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            Paths.Add(path);
            ContentTypes[path] = request.Content?.Headers.ContentType?.MediaType;
            if (path == "/auth/revoke")
            {
                RevokeCancellationRequested = cancellationToken.IsCancellationRequested;
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                RevokedToken = form == "token=fixture-refresh-token" ? "fixture-refresh-token" : "unexpected";
            }
            var body = path switch
            {
                "/auth/login_flow" => "{\"flow_id\":\"disposable-flow\",\"type\":\"form\",\"step_id\":\"user\"}",
                "/auth/login_flow/disposable-flow" => "{\"type\":\"create_entry\",\"result\":\"fixture-authorization-code\"}",
                "/auth/token" => "{\"access_token\":\"fixture-access-token\",\"refresh_token\":\"fixture-refresh-token\",\"token_type\":\"Bearer\",\"expires_in\":1800}",
                "/auth/revoke" => "{}",
                _ => throw new InvalidOperationException("Unexpected test request."),
            };

            return new HttpResponseMessage(path == "/auth/revoke" && rejectRevocation
                ? HttpStatusCode.BadRequest
                : HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class FailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("fixture-secret-body", Encoding.UTF8, "text/plain"),
            });
    }

    private sealed class InternallyCancelledAuthenticationHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException("fixture authentication timeout detail"));
    }

    private sealed class InternallyCancelledRevocationHandler : AuthenticationHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri?.AbsolutePath == "/auth/revoke"
                ? Task.FromException<HttpResponseMessage>(new TaskCanceledException("fixture revocation timeout detail"))
                : base.SendAsync(request, cancellationToken);
    }

    private sealed class RedirectingAuthenticationHandler(string redirectedPath, HttpStatusCode statusCode, string target) : AuthenticationHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == redirectedPath)
            {
                Paths.Add(redirectedPath);
                var response = new HttpResponseMessage(statusCode);
                response.Headers.Location = new Uri(target);
                return response;
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class OversizedAuthenticationHandler(string oversizedPath, bool declareLength) : AuthenticationHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == oversizedPath)
            {
                var content = new ByteArrayContent(new byte[BoundedHttpContentReader.MaximumBytes + 1]);
                if (!declareLength)
                {
                    content.Headers.ContentLength = null;
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class LoopbackAuthenticationServer : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private readonly CancellationTokenSource cancellation = new();
        private readonly string? redirectedPath;
        private readonly HttpStatusCode redirectStatus;
        private readonly Uri? redirectLocation;
        private readonly Task serverTask;

        public LoopbackAuthenticationServer(
            string? redirectedPath = null,
            HttpStatusCode redirectStatus = HttpStatusCode.TemporaryRedirect,
            Uri? redirectLocation = null)
        {
            this.redirectedPath = redirectedPath;
            this.redirectStatus = redirectStatus;
            this.redirectLocation = redirectLocation;
            Origin = new Uri($"http://127.0.0.1:{ReservePort()}/");
            listener.Prefixes.Add(Origin.AbsoluteUri);
            listener.Start();
            serverTask = ServeAsync();
        }

        public Uri Origin { get; }

        public List<(string Path, string Body)> ReceivedRequests { get; } = [];

        public async ValueTask DisposeAsync()
        {
            await cancellation.CancelAsync();
            listener.Stop();
            await serverTask;
            listener.Close();
            cancellation.Dispose();
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync();
                    _ = RespondAsync(context);
                }
            }
            catch (HttpListenerException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (cancellation.IsCancellationRequested)
            {
            }
        }

        private async Task RespondAsync(HttpListenerContext context)
        {
            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
            var path = context.Request.Url?.AbsolutePath ?? string.Empty;
            ReceivedRequests.Add((path, await reader.ReadToEndAsync(cancellation.Token)));
            if (path == redirectedPath)
            {
                context.Response.StatusCode = (int)redirectStatus;
                context.Response.RedirectLocation = redirectLocation!.IsAbsoluteUri
                    ? redirectLocation.AbsoluteUri
                    : redirectLocation.OriginalString;
                context.Response.Close();
                return;
            }

            var body = path switch
            {
                "/auth/login_flow" => "{\"flow_id\":\"disposable-flow\"}",
                "/auth/login_flow/disposable-flow" => "{\"result\":\"fixture-authorization-code\"}",
                "/auth/token" => "{\"access_token\":\"fixture-access-token\",\"refresh_token\":\"fixture-refresh-token\"}",
                "/auth/revoke" => "{}",
                _ => "{}",
            };
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = (int)HttpStatusCode.OK;
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, cancellation.Token);
            context.Response.Close();
        }

        private static int ReservePort()
        {
            var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            return port;
        }
    }
}
