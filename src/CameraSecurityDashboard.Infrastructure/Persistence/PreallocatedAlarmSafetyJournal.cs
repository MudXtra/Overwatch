using System.Text.Json;
using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Application.Audit;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class PreallocatedAlarmSafetyJournal : IAlarmSafetyJournal, IDisposable
{
    private readonly int _maxEntries;
    private readonly long _reserveBytes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PreallocatedAlarmSafetyJournal(string path, int maxEntries)
    {
        Path = System.IO.Path.GetFullPath(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _maxEntries = maxEntries;
        _reserveBytes = checked(maxEntries * 2048L);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        EnsureReserve();
    }

    public string Path { get; }

    public string ReservePath => $"{Path}.reserve";

    public async ValueTask<bool> TryAppendAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await WriteCoreAsync(envelope, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            try
            {
                File.Delete(ReservePath);
                await WriteCoreAsync(envelope, cancellationToken);
                EnsureReserve();
                return true;
            }
            catch (Exception retryException) when (retryException is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<IReadOnlyList<AuditEnvelope>> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<AuditEnvelope>> ReadCoreAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(Path))
        {
            return [];
        }

        var entries = new List<AuditEnvelope>();
        foreach (var line in await File.ReadAllLinesAsync(Path, cancellationToken))
        {
            var entry = JsonSerializer.Deserialize<AuditEnvelope>(line);
            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private async Task WriteCoreAsync(AuditEnvelope envelope, CancellationToken cancellationToken)
    {
        var entries = (await ReadCoreAsync(cancellationToken)).TakeLast(_maxEntries - 1).Append(envelope).ToArray();
        var lines = entries.Select(entry => JsonSerializer.Serialize(entry));
        await File.WriteAllLinesAsync(Path, lines, cancellationToken);
    }

    private void EnsureReserve()
    {
        using var reserve = new FileStream(ReservePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        reserve.SetLength(_reserveBytes);
    }

    public void Dispose() => _gate.Dispose();
}
