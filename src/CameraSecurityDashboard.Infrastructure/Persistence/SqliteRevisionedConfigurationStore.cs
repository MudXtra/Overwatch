using System.Text.Json;
using System.Text.Json.Nodes;
using CameraSecurityDashboard.Application.Configuration;
using Microsoft.EntityFrameworkCore;

namespace CameraSecurityDashboard.Infrastructure.Persistence;

public sealed class SqliteRevisionedConfigurationStore(string databasePath) : IDashboardConfigurationStore
{
    /// <summary>Bound on the stored configuration document; generous for the camera-count bound, finite for untrusted rows.</summary>
    private const int MaxDocumentCharacters = 262_144;

    private static readonly string[] InventoryExtensionKeys = ["SchemaVersion", "CameraInventory", "MonitoringMode"];

    public async ValueTask InitializeAsync(
        DashboardConfiguration initial,
        CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        await db.Database.ExecuteSqlAsync(
            $"INSERT OR IGNORE INTO Configurations (Id, Revision, Json) VALUES (1, 0, {Serialize(initial)})",
            cancellationToken);
    }

    /// <summary>
    /// Atomically creates the first durable row with the complete validated candidate at revision 1 — the same
    /// revision the historical initialize-then-update pair produced — in one guarded INSERT, so a racing second
    /// creator loses by <see cref="ConfigurationUpdateResult.Conflict"/> and no placeholder, partial or
    /// overwritten row can ever exist. Nothing is deleted on any failure path; the insert either commits whole
    /// or leaves no row.
    /// </summary>
    public async ValueTask<ConfigurationUpdateResult> TryCreateAsync(
        DashboardConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        await using var db = DashboardDbContext.Create(databasePath);
        var affected = await db.Database.ExecuteSqlAsync(
            $"INSERT OR IGNORE INTO Configurations (Id, Revision, Json) VALUES (1, 1, {Serialize(configuration)})",
            cancellationToken);
        return affected == 1 ? ConfigurationUpdateResult.Updated : ConfigurationUpdateResult.Conflict;
    }

    /// <summary>The saved revision, or <c>null</c> when no durable configuration row exists yet (nothing was ever seeded).</summary>
    public async ValueTask<long?> TryReadRevisionAsync(CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var record = await db.Configurations.AsNoTracking()
            .SingleOrDefaultAsync(configuration => configuration.Id == 1, cancellationToken);
        return record?.Revision;
    }

    public async ValueTask<RevisionedConfiguration> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var record = await db.Configurations.AsNoTracking().SingleAsync(configuration => configuration.Id == 1, cancellationToken);
        return new(record.Revision, Deserialize(record.Json));
    }

    public async ValueTask<ConfigurationUpdateResult> TryUpdateAsync(
        long expectedRevision,
        DashboardConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        ArgumentNullException.ThrowIfNull(configuration);
        await using var db = DashboardDbContext.Create(databasePath);
        var record = await db.Configurations.AsNoTracking()
            .SingleOrDefaultAsync(current => current.Id == 1, cancellationToken);
        if (record is null || record.Revision != expectedRevision)
        {
            return ConfigurationUpdateResult.Conflict;
        }

        // Every write first proves the stored document's shape is one this build understands: a future schema is
        // refused by name instead of being overwritten, whatever the candidate carries.
        var stored = ParseGuardedDocument(record.Json);
        var json = Serialize(configuration);
        if (!configuration.CarriesInventoryExtensions && CarriesInventoryExtensionKey(stored))
        {
            // The enable-only legacy seam carries the stored inventory subtree forward as saved — a structural,
            // value-preserving copy that keeps even fields this build does not model — so an old client can keep
            // editing enable lists without erasing roles. An explicit inventory candidate replaces them instead.
            var merged = (JsonObject)JsonNode.Parse(json)!;
            foreach (var key in InventoryExtensionKeys)
            {
                if (stored.TryGetPropertyValue(key, out var value) && value is not null)
                {
                    merged[key] = value.DeepClone();
                }
            }

            json = merged.ToJsonString();
            if (json.Length > MaxDocumentCharacters)
            {
                throw new InvalidDataException("The merged dashboard configuration document exceeds the size bound.");
            }
        }

        var affected = await db.Database.ExecuteSqlAsync(
            $"UPDATE Configurations SET Revision = Revision + 1, Json = {json} WHERE Id = 1 AND Revision = {expectedRevision}",
            cancellationToken);
        return affected == 1 ? ConfigurationUpdateResult.Updated : ConfigurationUpdateResult.Conflict;
    }

    private static bool CarriesInventoryExtensionKey(JsonObject document) =>
        InventoryExtensionKeys.Any(document.ContainsKey);

    private static string Serialize(DashboardConfiguration configuration)
    {
        var json = JsonSerializer.Serialize(configuration);
        return json.Length <= MaxDocumentCharacters
            ? json
            : throw new InvalidDataException("The dashboard configuration document exceeds the size bound.");
    }

    private static DashboardConfiguration Deserialize(string json)
    {
        ParseGuardedDocument(json);
        try
        {
            return JsonSerializer.Deserialize<DashboardConfiguration>(json)
                ?? throw new InvalidDataException("The durable dashboard configuration is invalid.");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            throw new InvalidDataException("The durable dashboard configuration is invalid.", exception);
        }
    }

    /// <summary>
    /// Parses a stored document far enough to prove this build may interpret it: bounded size, a JSON object, and
    /// either the legacy shape (no schema version and no inventory field) or exactly the current schema version.
    /// A declared future schema fails by name so it is never misread as an empty configuration and never
    /// overwritten; schema shape is checked before typed deserialization so unknown fields cannot be dropped
    /// silently. An extension key spelled with any other casing is refused outright — this build only ever writes
    /// the PascalCase spellings, so a case-varied key is a foreign document that must not be read as legacy or
    /// erased by a later write.
    /// </summary>
    private static JsonObject ParseGuardedDocument(string json)
    {
        if (json.Length > MaxDocumentCharacters)
        {
            throw new InvalidDataException(
                $"The durable dashboard configuration document is larger than the {MaxDocumentCharacters}-character bound.");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
            // Duplicate properties surface from JsonNode as ArgumentException, and only when an object's
            // properties are materialized — which otherwise happens at whatever consumer touches the duplicate
            // level first (top-level checks here, nested subtrees during carry-forward cloning). Materializing
            // the whole tree inside this guard makes every duplicate-key document one named refusal instead of
            // an ArgumentException escaping from an arbitrary later access.
            MaterializeObjects(root);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The durable dashboard configuration is not valid JSON.", exception);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("The durable dashboard configuration carries duplicate JSON keys.", exception);
        }

        if (root is not JsonObject document)
        {
            throw new InvalidDataException("The durable dashboard configuration must be a JSON object.");
        }

        foreach (var property in document)
        {
            foreach (var extensionKey in InventoryExtensionKeys)
            {
                if (string.Equals(property.Key, extensionKey, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(property.Key, extensionKey, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"The durable dashboard configuration carries inventory field '{property.Key}' with unrecognized casing; this build reads and writes '{extensionKey}' only.");
                }
            }
        }

        if (document.TryGetPropertyValue("SchemaVersion", out var schemaNode))
        {
            if (schemaNode is not JsonValue value || !value.TryGetValue<int>(out var schemaVersion))
            {
                throw new InvalidDataException("The durable dashboard configuration schema version is not an integer.");
            }

            if (!DashboardConfigurationSchema.IsSupported(schemaVersion))
            {
                throw new UnknownConfigurationSchemaException(schemaVersion);
            }
        }
        else if (document.ContainsKey("CameraInventory") || document.ContainsKey("MonitoringMode"))
        {
            throw new InvalidDataException(
                "The durable dashboard configuration carries inventory fields without a schema version.");
        }

        return document;
    }

    /// <summary>Forces every nested object's lazy property materialization; parse depth bounds the recursion.</summary>
    private static void MaterializeObjects(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject document:
                foreach (var property in document)
                {
                    MaterializeObjects(property.Value);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    MaterializeObjects(item);
                }

                break;
            default:
                break;
        }
    }
}
