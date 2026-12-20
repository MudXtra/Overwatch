namespace CameraSecurityDashboard.Application.Storage;

public enum StorageCapacityState
{
    Unconfigured,
    Healthy,
    Insufficient,
}

public sealed record StorageCapacityDecision(
    StorageCapacityState State,
    bool AllowSnapshotWrites,
    long FreeBytes,
    long ProjectedSevenDayBytes,
    long? ApprovedThresholdBytes,
    long PeakWriteReserveBytes);

public sealed class StorageCapacityPolicy
{
    private readonly long? _approvedThresholdBytes;

    public StorageCapacityPolicy(long? approvedThresholdBytes)
    {
        if (approvedThresholdBytes is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(approvedThresholdBytes));
        }

        _approvedThresholdBytes = approvedThresholdBytes;
    }

    public StorageCapacityDecision Evaluate(
        long freeBytes,
        long projectedSevenDayBytes,
        long peakWriteReserveBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(freeBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(projectedSevenDayBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(peakWriteReserveBytes);

        if (_approvedThresholdBytes is null)
        {
            return new(StorageCapacityState.Unconfigured, false, freeBytes, projectedSevenDayBytes, null, peakWriteReserveBytes);
        }

        var required = checked(_approvedThresholdBytes.Value + projectedSevenDayBytes + peakWriteReserveBytes);
        var healthy = freeBytes >= required;
        return new(
            healthy ? StorageCapacityState.Healthy : StorageCapacityState.Insufficient,
            healthy,
            freeBytes,
            projectedSevenDayBytes,
            _approvedThresholdBytes,
            peakWriteReserveBytes);
    }
}
