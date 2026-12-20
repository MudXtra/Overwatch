using CameraSecurityDashboard.Application.Notifications;

namespace CameraSecurityDashboard.Server.Security;

public sealed class FailClosedPushTestDeliveryPort : IPushTestDeliveryPort
{
    public ValueTask<PushTestDeliveryResult> SendTestAsync(
        string endpoint,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(PushTestDeliveryResult.Unavailable);
}
