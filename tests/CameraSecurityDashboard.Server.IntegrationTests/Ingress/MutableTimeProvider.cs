namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>A clock that only moves when the test says so (no new package: FakeTimeProvider is not a pinned dependency).</summary>
internal sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
{
    private long _utcTicks = start.UtcTicks;

    public static DateTimeOffset Epoch { get; } = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _utcTicks, by.Ticks);
}
