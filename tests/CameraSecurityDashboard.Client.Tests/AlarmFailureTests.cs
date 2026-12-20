using System.Net;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;

namespace CameraSecurityDashboard.Client.Tests;

public sealed class AlarmFailureTests
{
    [Theory]
    [InlineData("intent", 409)]
    [InlineData("intent", 401)]
    [InlineData("intent", 403)]
    [InlineData("intent", 429)]
    [InlineData("intent", 503)]
    [InlineData("confirm", 409)]
    [InlineData("confirm", 403)]
    [InlineData("confirm", 500)]
    [InlineData("stop", 401)]
    [InlineData("stop", 403)]
    [InlineData("stop", 503)]
    public async Task FailedAlarmHttpPathDoesNotEscapeUiEvent(string action, int status)
    {
        using var http = new HttpClient(new StubHttpHandler(_ => new((HttpStatusCode)status)
        {
            Content = new StringContent("{\"error\":\"no-verified-sirens-enabled\"}"),
        }))
        { BaseAddress = new Uri(DocumentBases.Ingress) };
        await using var realApi = new HttpDashboardApi(http, new JsCallRecorder());
        var api = new AlarmApi(realApi, action);
        await using var state = new DashboardClientState(api, new InMemoryPreferenceStore());
        await state.InitializeAsync();
        if (action == "confirm") await state.RequestAlarmConfirmationAsync();

        await (action switch
        {
            "intent" => state.RequestAlarmConfirmationAsync(),
            "confirm" => state.ConfirmAlarmAsync(),
            _ => state.StopAlarmAsync(),
        });

        Assert.Null(state.PendingAlarmIntent);
        Assert.NotNull(state.AlarmError);
        Assert.False(state.AlarmRequestPending);
        Assert.DoesNotContain("no-verified-sirens-enabled", state.AlarmError, StringComparison.Ordinal);
        if (action != "intent") Assert.Equal(AlarmState.Unknown, state.Bootstrap!.Alarm.State);
    }

    [Theory]
    [InlineData("intent", "network")]
    [InlineData("confirm", "timeout")]
    [InlineData("stop", "network")]
    [InlineData("intent", "malformed")]
    [InlineData("confirm", "malformed")]
    [InlineData("stop", "malformed")]
    public async Task AlarmTransportFailuresAreContained(string action, string failure)
    {
        using var http = new HttpClient(new StubHttpHandler(_ => failure switch
        {
            "network" => throw new HttpRequestException("fixture only"),
            "timeout" => throw new TaskCanceledException("fixture only"),
            _ => StubHttpHandler.Json("{}"),
        }))
        { BaseAddress = new Uri(DocumentBases.Ingress) };
        await using var realApi = new HttpDashboardApi(http, new JsCallRecorder());
        await using var state = new DashboardClientState(new AlarmApi(realApi, action), new InMemoryPreferenceStore());
        await state.InitializeAsync();
        if (action == "confirm") await state.RequestAlarmConfirmationAsync();
        await (action == "intent" ? state.RequestAlarmConfirmationAsync() : action == "confirm" ? state.ConfirmAlarmAsync() : state.StopAlarmAsync());
        Assert.Equal(AlarmState.Unknown, state.Bootstrap!.Alarm.State);
        Assert.NotNull(state.AlarmError);
        Assert.Null(state.PendingAlarmIntent);
        state.CancelAlarmConfirmation();
        Assert.Equal(AlarmState.Unknown, state.Bootstrap.Alarm.State);
    }

    [Fact]
    public async Task EmptyEnabledSetBlocksIntentWithoutHttp()
    {
        var calls = 0;
        using var http = new HttpClient(new StubHttpHandler(_ => { calls++; return new(HttpStatusCode.OK); }))
        { BaseAddress = new Uri(DocumentBases.Ingress) };
        await using var realApi = new HttpDashboardApi(http, new JsCallRecorder());
        await using var state = new DashboardClientState(new AlarmApi(realApi, "intent", false), new InMemoryPreferenceStore());
        await state.InitializeAsync();
        await state.RequestAlarmConfirmationAsync();
        Assert.Equal(0, calls);
        Assert.NotNull(state.AlarmError);
        Assert.Null(state.PendingAlarmIntent);
    }

    private sealed class AlarmApi(IDashboardApi http, string failedAction, bool hasEnabledSirens = true) : IDashboardApi
    {
        public Task<DashboardBootstrap> GetBootstrapAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(DashboardBootstrap.CreateFixture() with { Cameras = [], HasEnabledSirens = hasEnabledSirens });
        public Task<IAsyncDisposable> ConnectLiveAsync(Func<DashboardLiveEvent, Task> onEvent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAsyncDisposable>(new Resource());
        public Task<IDashboardMediaLease> OpenMediaAsync(string cameraId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AlarmIntent> CreateAlarmIntentAsync(CancellationToken cancellationToken = default) => failedAction == "intent"
            ? http.CreateAlarmIntentAsync(cancellationToken)
            : Task.FromResult(new AlarmIntent(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1), ["Sample Camera 04 Siren"]));
        public Task<AlarmState> ConfirmAlarmAsync(Guid intentId, CancellationToken cancellationToken = default) => http.ConfirmAlarmAsync(intentId, cancellationToken);
        public Task<AlarmState> StopAlarmAsync(CancellationToken cancellationToken = default) => http.StopAlarmAsync(cancellationToken);
        private sealed class Resource : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }
}
