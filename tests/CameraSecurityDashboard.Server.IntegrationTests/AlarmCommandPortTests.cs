using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Server.Alarms;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace CameraSecurityDashboard.Server.IntegrationTests;

public sealed class AlarmCommandPortTests
{
    [Fact]
    public async Task ProductionPortStopsMappedSiren()
    {
        var sent = new List<string>();
        using var http = new HttpClient(new Handler(async request =>
        {
            sent.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal("switch.sample_camera_04_siren", body.RootElement.GetProperty("entity_id").GetString());
                Assert.Single(body.RootElement.EnumerateObject());
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { state = "off" }) };
        }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var store = new RevisionedConfigurationStore(new([], ["sample-camera-04"]));
        var port = new HomeAssistantAlarmCommandPort(http, store);
        Assert.True(await port.SetAsync("sample-camera-04", false, null, CancellationToken.None));
        Assert.Equal(["POST /api/services/switch/turn_off"], sent);
    }

    [Theory]
    [InlineData("sample-camera-04", "switch.sample_camera_04_siren", true)]
    [InlineData("sample-camera-04", "switch.sample_camera_04_siren", false)]
    [InlineData("sample-camera-08", "switch.sample_camera_08_siren", true)]
    [InlineData("sample-camera-08", "switch.sample_camera_08_siren", false)]
    public async Task ExactMappingAndOnOffService(string id, string entity, bool on)
    {
        var requests = new List<string>();
        using var http = new HttpClient(new Handler(async request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal(entity, body.RootElement.GetProperty("entity_id").GetString());
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { state = on ? "on" : "off" }) };
        }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var port = new HomeAssistantAlarmCommandPort(http, new RevisionedConfigurationStore(new([], [id])));
        Assert.True(await port.SetAsync(id, on, on ? TimeSpan.FromSeconds(30) : null, CancellationToken.None));
        Assert.Equal([$"/api/services/switch/turn_{(on ? "on" : "off")}"], requests);
    }

    [Theory]
    [InlineData("sample-camera-04", false, true, 30)]
    [InlineData("sample-camera-08", false, true, 30)]
    [InlineData("switch.sample_camera_04_siren", true, true, 30)]
    [InlineData("sample-camera-01", true, false, 0)]
    [InlineData("Sample-Camera-04", true, true, 30)]
    [InlineData("sample-camera-04", true, true, 0)]
    [InlineData("sample-camera-04", true, true, 31)]
    public async Task UnenabledOnUnmappedOrUnboundedCommandsNeverReachTransport(string id, bool configured, bool on, int seconds)
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(_ => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var port = new HomeAssistantAlarmCommandPort(http, new RevisionedConfigurationStore(new([], configured ? [id] : [])));
        Assert.False(await port.SetAsync(id, on, seconds == 0 ? null : TimeSpan.FromSeconds(seconds), CancellationToken.None));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("post-failed")]
    [InlineData("network")]
    [InlineData("timeout")]
    public async Task UncertainDeliveryFailsClosedWithoutRetry(string failure)
    {
        var posts = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                if (failure == "network") throw new HttpRequestException("fixture");
                if (failure == "timeout") throw new TaskCanceledException("fixture");
                return Task.FromResult(new HttpResponseMessage(failure == "post-failed" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
            }
            return Task.FromResult(new HttpResponseMessage(failure == "state-failed" ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = failure == "malformed" ? new StringContent("not-json") : JsonContent.Create(new { state = failure == "opposite" ? "on" : "unknown" }),
            });
        }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var port = new HomeAssistantAlarmCommandPort(http, new RevisionedConfigurationStore(new([], ["sample-camera-04"])));
        Assert.False(await port.SetAsync("sample-camera-04", false, null, CancellationToken.None));
        Assert.Equal(1, posts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAcceptedServiceCallIsSuccessWithoutReadingTheStaleSwitchState(bool on)
    {
        // ring-mqtt's switch state lags and is set locally by ring-client-api; it cannot judge the command.
        var requests = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            requests.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { state = on ? "off" : "on" }) });
        }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var port = new HomeAssistantAlarmCommandPort(http, new RevisionedConfigurationStore(new([], ["sample-camera-08"])));

        Assert.True(await port.SetAsync("sample-camera-08", on, on ? TimeSpan.FromSeconds(30) : null, CancellationToken.None));
        Assert.Equal([$"POST /api/services/switch/turn_{(on ? "on" : "off")}"], requests);
    }

    [Fact]
    public async Task EveryMappedSirenIsExposedAndTheCompanionScriptsAreCalled()
    {
        var posts = new List<string>();
        using var http = new HttpClient(new Handler(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts.Add(request.RequestUri!.AbsolutePath + " " + await request.Content!.ReadAsStringAsync());
                return new(HttpStatusCode.OK);
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { state = "on" }) };
        }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var port = new HomeAssistantAlarmCommandPort(http, new RevisionedConfigurationStore(new([], [])));

        Assert.Equal(["sample-camera-04", "sample-camera-08"], port.MappedSirens);
        await port.CompanionAsync(true, CancellationToken.None);
        await port.CompanionAsync(false, CancellationToken.None);
        Assert.Equal([
            "/api/services/script/turn_on {\"entity_id\":\"script.sample_alert\"}",
            "/api/services/script/turn_on {\"entity_id\":\"script.sample_alert_stop\"}",
        ], posts);
    }

    [Fact]
    public async Task RechecksConfigurationForEveryOnCommand()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(_ => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { state = "on" }) }); }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var store = new RevisionedConfigurationStore(new([], ["sample-camera-04"]));
        var port = new HomeAssistantAlarmCommandPort(http, store);
        Assert.True(await port.SetAsync("sample-camera-04", true, TimeSpan.FromSeconds(30), CancellationToken.None));
        store.TryUpdate(0, new([], []));
        Assert.False(await port.SetAsync("sample-camera-04", true, TimeSpan.FromSeconds(30), CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("sample-camera-04", "switch.sample_camera_04_siren")]
    [InlineData("sample-camera-08", "switch.sample_camera_08_siren")]
    public async Task MappedOffSucceedsAfterSirenIsDisabled(string id, string entity)
    {
        var requests = new List<string>();
        using var http = new HttpClient(new Handler(async request =>
        {
            requests.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal(entity, body.RootElement.GetProperty("entity_id").GetString());
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { state = "off" }) };
        }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var store = new RevisionedConfigurationStore(new([], [id]));
        var port = new HomeAssistantAlarmCommandPort(http, store);
        Assert.Equal(ConfigurationUpdateResult.Updated, store.TryUpdate(0, new([], [])));

        Assert.True(await port.SetAsync(id, false, null, CancellationToken.None));
        Assert.Equal(["POST /api/services/switch/turn_off"], requests);
    }

    [Theory]
    [InlineData("sample-camera-04", "switch.sample_camera_04_siren")]
    [InlineData("sample-camera-08", "switch.sample_camera_08_siren")]
    public async Task MappedOffNeverReadsThrowingConfigurationStore(string id, string entity)
    {
        var requests = new List<string>();
        using var http = new HttpClient(new Handler(async request =>
        {
            requests.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(entity, body.RootElement.GetProperty("entity_id").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var store = new ThrowingConfigurationStore();
        var port = new HomeAssistantAlarmCommandPort(http, store);

        var stopped = await port.SetAsync(id, false, null, CancellationToken.None);
        Assert.Equal(0, store.Reads);
        Assert.True(stopped);
        Assert.Equal(["POST /api/services/switch/turn_off"], requests);
    }

    [Theory]
    [InlineData("sample-camera-01")]
    [InlineData("switch.sample_camera_04_siren")]
    [InlineData("Sample-Camera-04")]
    public async Task UnmappedOffNeverReadsConfigurationOrReachesTransport(string id)
    {
        var calls = 0;
        using var http = new HttpClient(new Handler(_ => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }))
        { BaseAddress = new Uri("http://fake.invalid/api/") };
        var store = new ThrowingConfigurationStore();
        var port = new HomeAssistantAlarmCommandPort(http, store);

        Assert.False(await port.SetAsync(id, false, null, CancellationToken.None));
        Assert.Equal(0, store.Reads);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ComposedHostUsesAdapterWithExistingConfigurationAndFakeTransportOnly()
    {
        var commands = new List<string>();
        var on = false;
        using var factory = new IngressFactory(configure: services =>
            services.AddHttpClient("home-assistant-media").ConfigurePrimaryHttpMessageHandler(() => new Handler(request =>
            {
                if (request.Method == HttpMethod.Post)
                {
                    commands.Add(request.RequestUri!.AbsolutePath);
                    if (request.RequestUri.AbsolutePath.Contains("/switch/", StringComparison.Ordinal))
                        on = request.RequestUri.AbsolutePath.EndsWith("turn_on", StringComparison.Ordinal);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { state = on ? "on" : "off" }) });
            })));
        using var client = factory.CreateIngressClient(Supervisor.AdminId);
        Assert.IsType<HomeAssistantAlarmCommandPort>(factory.Services.GetRequiredService<IAlarmCommandPort>());
        var configuration = factory.Services.GetRequiredService<IDashboardConfigurationStore>();
        var current = await configuration.ReadAsync();
        Assert.Empty(current.Configuration.EnabledSirens);
        Assert.Equal(ConfigurationUpdateResult.Updated, await configuration.TryUpdateAsync(current.Revision, new(current.Configuration.EnabledCameras, ["sample-camera-04", "sample-camera-08"])));
        var alarm = factory.Services.GetRequiredService<AlarmApiRuntime>();
        var intent = await alarm.CreateIntentAsync(CancellationToken.None);
        Assert.NotNull(intent);
        Assert.True(await alarm.ConfirmAsync(intent.Id, CancellationToken.None));
        await alarm.StopAsync(CancellationToken.None);
        // The sample companion script starts with the alarm and stops with it.
        Assert.Equal(["/core/api/services/switch/turn_on", "/core/api/services/switch/turn_on", "/core/api/services/script/turn_on",
            "/core/api/services/switch/turn_off", "/core/api/services/switch/turn_off", "/core/api/services/script/turn_on"], commands);
    }

    private sealed class ThrowingConfigurationStore : IDashboardConfigurationStore
    {
        public int Reads { get; private set; }

        public ValueTask<RevisionedConfiguration> ReadAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            throw new InvalidOperationException("fixture configuration unavailable");
        }

        public ValueTask<ConfigurationUpdateResult> TryUpdateAsync(
            long expectedRevision, DashboardConfiguration configuration, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("fixture configuration unavailable");

        public ValueTask<ConfigurationUpdateResult> TryCreateAsync(
            DashboardConfiguration configuration, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("fixture configuration unavailable");
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
