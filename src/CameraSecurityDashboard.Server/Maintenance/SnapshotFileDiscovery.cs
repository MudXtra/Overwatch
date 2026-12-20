namespace CameraSecurityDashboard.Server.Maintenance;

public sealed record SnapshotFileDiscoveryBatch(IReadOnlyList<string> Files, int InspectedCount);

public interface ISnapshotFileDiscovery
{
    SnapshotFileDiscoveryBatch Discover(string directory, int inspectionBudget);
}

public sealed class BoundedSnapshotFileDiscovery : ISnapshotFileDiscovery
{
    public SnapshotFileDiscoveryBatch Discover(string directory, int inspectionBudget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inspectionBudget, 1);
        var files = new List<string>(inspectionBudget);
        using var enumerator = Directory.EnumerateFiles(
                directory, "*", SearchOption.TopDirectoryOnly)
            .GetEnumerator();
        while (files.Count < inspectionBudget && enumerator.MoveNext())
        {
            files.Add(enumerator.Current);
        }

        return new(files, files.Count);
    }
}
