namespace CameraSecurityDashboard.Server.Security;

public sealed record MediaSessionRequest(string CameraId);

public sealed record RingActivationRequest(bool Confirmed);
