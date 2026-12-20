using System.Text.Json;
using CameraSecurityDashboard.Application.Incidents;
using Microsoft.EntityFrameworkCore;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class SqliteIncidentReadStore(string databasePath) : IIncidentReadStore
{
    public async ValueTask SaveAsync(IncidentProjection incident, CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var record = await db.Incidents.FindAsync([incident.Id], cancellationToken);
        if (record is null)
        {
            db.Incidents.Add(new IncidentRecord
            {
                Id = incident.Id,
                StartedAt = incident.StartedAt,
                LastEventAt = incident.LastEventAt,
                Json = JsonSerializer.Serialize(incident),
                SearchText = BuildSearchText(incident),
            });
        }
        else
        {
            record.LastEventAt = incident.LastEventAt;
            record.Json = JsonSerializer.Serialize(incident);
            record.SearchText = BuildSearchText(incident);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    public async ValueTask<IReadOnlyList<IncidentProjection>> QueryAsync(
        IncidentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Page, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.PageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.PageSize, 100);
        var cutoff = query.Now.AddDays(-7);
        await using var db = DashboardDbContext.Create(databasePath);
        var records = db.Incidents.AsNoTracking()
            .Where(incident => incident.LastEventAt >= cutoff);
        if (query.CameraId is not null)
        {
            var cameraToken = $"|camera:{query.CameraId}|";
            records = records.Where(incident => incident.SearchText.Contains(cameraToken));
        }
        if (query.Activity is not null)
        {
            var activityToken = $"|activity:{query.Activity}|";
            records = records.Where(incident => incident.SearchText.Contains(activityToken));
        }

        var rows = await records
            .OrderByDescending(incident => incident.LastEventAt)
            .Skip(checked(query.Page * query.PageSize))
            .Take(query.PageSize)
            .Select(incident => new { incident.Id, incident.Json })
            .ToArrayAsync(cancellationToken);
        var ids = rows.Select(row => row.Id).ToArray();
        var snapshots = await db.Snapshots.AsNoTracking()
            .Where(snapshot => snapshot.IncidentId != null && ids.Contains(snapshot.IncidentId.Value))
            .Select(snapshot => new { IncidentId = snapshot.IncidentId!.Value, snapshot.Id, snapshot.CapturedAt })
            .ToArrayAsync(cancellationToken);
        var byIncident = snapshots.GroupBy(snapshot => snapshot.IncidentId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)group
                    .OrderBy(snapshot => snapshot.CapturedAt)
                    .Select(snapshot => snapshot.Id)
                    .ToArray());
        return rows.Select(row => Deserialize(row.Json) with
        {
            SnapshotIds = byIncident.GetValueOrDefault(row.Id, []),
        }).ToArray();
    }

    public async ValueTask<IncidentProjection?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var json = await db.Incidents.AsNoTracking()
            .Where(incident => incident.Id == id)
            .Select(incident => incident.Json)
            .SingleOrDefaultAsync(cancellationToken);
        if (json is null) return null;
        var snapshots = await db.Snapshots.AsNoTracking()
            .Where(snapshot => snapshot.IncidentId == id)
            .Select(snapshot => new { snapshot.Id, snapshot.CapturedAt })
            .ToArrayAsync(cancellationToken);
        var snapshotIds = snapshots
            .OrderBy(snapshot => snapshot.CapturedAt)
            .Select(snapshot => snapshot.Id)
            .ToArray();
        return Deserialize(json) with { SnapshotIds = snapshotIds };
    }

    private static IncidentProjection Deserialize(string json) =>
        JsonSerializer.Deserialize<IncidentProjection>(json)
        ?? throw new InvalidDataException("The durable incident projection is invalid.");

    private static string BuildSearchText(IncidentProjection incident) => string.Concat(
        incident.CameraIds.Select(camera => $"|camera:{camera}|")) + string.Concat(
        incident.Events.Select(@event => $"|activity:{@event.Activity}|"));
}
