using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CameraSecurityDashboard.CompatibilityProbe;

namespace CameraSecurityDashboard.CompatibilityProbe.Tests;

public sealed class LiveCollectorTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void ResponseCapsKeepAuthenticationTightAndAllowMeasuredMetadata()
    {
        Assert.Equal(256 * 1024, BoundedHttpContentReader.MaximumBytes);
        Assert.Equal(1024 * 1024, BoundedHttpContentReader.MaximumMetadataBytes);
        Assert.True(BoundedHttpContentReader.MaximumMetadataBytes > 547_619);
    }

    [Fact]
    public async Task CollectorUsesOnlyAllowlistedReadsAndReturnsSanitizedEvidence()
    {
        var handler = new MetadataHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        var registry = new RegistryProbe();
        var authentication = new AuthenticationProbe();
        var collector = new HomeAssistantLiveProbe(httpClient, registry, authentication);

        var evidence = await collector.CollectAsync(
            "fixture-existing-access-token",
            "fixture-user",
            "fixture-password",
            CancellationToken.None);

        Assert.Equal(["/api/config", "/api/states", "/api/services"], handler.Paths);
        Assert.All(handler.AuthorizationValues, value => Assert.Equal("Bearer fixture-existing-access-token", value));
        Assert.Equal("fixture-existing-access-token", registry.AccessToken);
        Assert.Equal(8, evidence.Cameras.Length);
        Assert.Equal("5.8.0", evidence.Integrations.Single(item => item.Provider == "Ring-MQTT").Version);
        Assert.True(evidence.Authentication.AdministratorClaimPropagated);
        Assert.DoesNotContain("fixture-existing-access-token", EvidenceReportRenderer.Render(evidence, EvidenceKind.Live), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, true, true, "administrator-claim")]
    [InlineData(true, false, true, "authenticated-websocket-closure")]
    [InlineData(true, true, false, "post-revocation-rejection")]
    public async Task CollectorLabelsAnIncompleteAuthenticationBoundaryWithoutSensitiveDetail(
        bool administrator,
        bool sessionClosed,
        bool rejectedAfterRevocation,
        string expectedStage)
    {
        var handler = new MetadataHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://ha.invalid/") };
        var collector = new HomeAssistantLiveProbe(
            httpClient,
            new RegistryProbe(),
            new IncompleteAuthenticationProbe(administrator, sessionClosed, rejectedAfterRevocation));

        var exception = await Assert.ThrowsAsync<ProbeStageException>(() => collector.CollectAsync(
            "fixture-existing-access-token",
            "fixture-user",
            "fixture-password",
            CancellationToken.None));

        Assert.Equal(expectedStage, exception.Stage);
        Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://ha.invalid", "wss://ha.invalid/api/websocket")]
    [InlineData("http://ha.invalid:8123/", "ws://ha.invalid:8123/api/websocket")]
    public void WebSocketUriUsesTheHomeAssistantOriginWithoutExposingItElsewhere(string origin, string expected) =>
        Assert.Equal(new Uri(expected), HomeAssistantWebSocketClient.CreateWebSocketUri(new Uri(origin)));

    [Theory]
    [InlineData("ftp://ha.invalid")]
    [InlineData("https://user:password@ha.invalid")]
    [InlineData("https://ha.invalid/path")]
    [InlineData("https://ha.invalid/?query=value")]
    public void WebSocketUriRejectsUnsafeOrigins(string origin) =>
        Assert.Throws<ArgumentException>(() => HomeAssistantWebSocketClient.CreateWebSocketUri(new Uri(origin)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MetadataBodiesRejectDeclaredAndChunkedOverLimitResponses(bool declareLength)
    {
        using var httpClient = new HttpClient(new OversizedMetadataHandler(declareLength)) { BaseAddress = new Uri("https://ha.invalid/") };
        var collector = new HomeAssistantLiveProbe(httpClient, new RegistryProbe(), new AuthenticationProbe());

        var exception = await Assert.ThrowsAsync<ProbeStageException>(() => collector.CollectAsync(
            "fixture-existing-access-token", "fixture-user", "fixture-password", CancellationToken.None));

        Assert.Equal("metadata-config", exception.Stage);
        Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InternalMetadataCancellationIsSanitizedAtTheMetadataStage()
    {
        using var httpClient = new HttpClient(new InternallyCancelledMetadataHandler())
        {
            BaseAddress = new Uri("https://ha.invalid/"),
        };
        var collector = new HomeAssistantLiveProbe(httpClient, new RegistryProbe(), new AuthenticationProbe());

        var exception = await Assert.ThrowsAsync<ProbeStageException>(() => collector.CollectAsync(
            "fixture-existing-access-token", "fixture-user", "fixture-password", CancellationToken.None));

        Assert.Equal("metadata-config", exception.Stage);
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        Assert.DoesNotContain("fixture", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationPropagatesFromTheMetadataStage()
    {
        using var cancellation = new CancellationTokenSource();
        using var httpClient = new HttpClient(new CallerCancellingMetadataHandler(cancellation))
        {
            BaseAddress = new Uri("https://ha.invalid/"),
        };
        var collector = new HomeAssistantLiveProbe(httpClient, new RegistryProbe(), new AuthenticationProbe());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collector.CollectAsync(
            "fixture-existing-access-token", "fixture-user", "fixture-password", cancellation.Token));
    }

    private sealed class MetadataHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        public List<string> AuthorizationValues { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            Paths.Add(path);
            AuthorizationValues.Add(request.Headers.Authorization?.ToString() ?? string.Empty);
            var body = path switch
            {
                "/api/config" => "{\"version\":\"2026.8.1\",\"components\":[\"reolink\",\"mqtt\",\"go2rtc\"]}",
                "/api/states" => File.ReadAllText(Fixture("synthetic-states.json")),
                "/api/services" => File.ReadAllText(Fixture("synthetic-services.json")),
                _ => throw new InvalidOperationException("Unexpected metadata request."),
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class OversizedMetadataHandler(bool declareLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(new byte[BoundedHttpContentReader.MaximumMetadataBytes + 1]);
            if (!declareLength)
            {
                content.Headers.ContentLength = null;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class InternallyCancelledMetadataHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException("fixture metadata timeout detail"));
    }

    private sealed class CallerCancellingMetadataHandler(CancellationTokenSource cancellation) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(cancellationToken);
        }
    }

    private sealed class RegistryProbe : IHomeAssistantRegistryProbe
    {
        public string? AccessToken { get; private set; }

        public Task<string> GetDeviceRegistryJsonAsync(string accessToken, CancellationToken cancellationToken)
        {
            AccessToken = accessToken;
            return Task.FromResult("[{\"manufacturer\":\"tsightler/ring-mqtt\",\"sw_version\":\"5.8.0\",\"name\":\"Private camera\"}]");
        }
    }

    private sealed class AuthenticationProbe : IHomeAssistantAuthenticationProbe
    {
        public Task<AuthenticationEvidence> ProbeAsync(string username, string password, CancellationToken cancellationToken) =>
            Task.FromResult(new AuthenticationEvidence("Home Assistant OAuth authorization-code flow", true, true, true));
    }

    private sealed class IncompleteAuthenticationProbe(
        bool administrator,
        bool sessionClosed,
        bool rejectedAfterRevocation) : IHomeAssistantAuthenticationProbe
    {
        public Task<AuthenticationEvidence> ProbeAsync(string username, string password, CancellationToken cancellationToken) =>
            Task.FromResult(new AuthenticationEvidence(
                "Home Assistant OAuth authorization-code flow",
                administrator,
                sessionClosed,
                rejectedAfterRevocation));
    }
}
