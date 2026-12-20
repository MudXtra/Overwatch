using Microsoft.AspNetCore.SignalR;

namespace CameraSecurityDashboard.Server.Live;

public sealed class StateHub(LiveStateService liveState) : Hub
{
    public ValueTask<LiveStateBootstrap> Bootstrap() => liveState.BootstrapAsync(Context.ConnectionAborted);

    public ValueTask<LiveStateDelta> Resync(long afterSequence) =>
        liveState.ResyncAsync(afterSequence, Context.ConnectionAborted);
}
