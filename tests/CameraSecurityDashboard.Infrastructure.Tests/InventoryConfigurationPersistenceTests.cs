using System.Text.Json;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CameraSecurityDashboard.Infrastructure.Tests;

/// <summary>
/// R1 pass 1: the durable configuration row gains an additive, schema-versioned camera inventory while every
/// legacy document, byte and revision is preserved exactly. Schema version is the document shape; the CAS
/// revision is concurrency. These fixtures exercise the real SQLite store, never mocks.
/// </summary>
public sealed class InventoryConfigurationPersistenceTests : IDisposable
{
    private const string SampleLegacyJson =
        """{"EnabledCameras":["sample-camera-01","sample-camera-02","sample-camera-03","sample-camera-04","sample-camera-05","sample-camera-06","sample-camera-07","sample-camera-08"],"EnabledSirens":["sample-camera-04","sample-camera-08"]}""";

    private const string SeededLegacyJson =
        """{"EnabledCameras":["sample-camera-01","sample-camera-02","sample-camera-03","sample-camera-04","sample-camera-05","sample-camera-06","sample-camera-07","sample-camera-08"],"EnabledSirens":[]}""";

    private static readonly string[] AllLegacyCameraIds =
    [
        "sample-camera-01", "sample-camera-02", "sample-camera-03", "sample-camera-04",
        "sample-camera-05", "sample-camera-06", "sample-camera-07", "sample-camera-08",
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"camera-dashboard-inventory-{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<string> CreateMigratedDatabaseAsync(string name)
    {
        Directory.CreateDirectory(_root);
        var databasePath = Path.Combine(_root, name);
        await using var db = DashboardDbContext.Create(databasePath);
        await db.Database.MigrateAsync();
        return databasePath;
    }

    private static async Task InsertRowAsync(string databasePath, long revision, string json)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO Configurations (Id, Revision, Json) VALUES (1, {revision}, {json})");
    }

    private static async Task<(long Revision, string Json)> ReadRowAsync(string databasePath)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        var record = await db.Configurations.AsNoTracking().SingleAsync(configuration => configuration.Id == 1);
        return (record.Revision, record.Json);
    }

    private static CameraInventory BuildInventory(int count) => new(
        [.. Enumerable.Range(0, count).Select(index => new InventoryCamera(
            $"camera-{index}",
            $"Camera {index}",
            index,
            enabled: index % 3 != 0,
            snapshotEntityId: $"camera.snapshot_{index}",
            liveEntityId: index % 2 == 0 ? $"camera.live_{index}" : null,
            motionEntityId: $"binary_sensor.motion_{index}"))]);

    [Theory]
    [InlineData(0, SampleLegacyJson)]
    [InlineData(1, SampleLegacyJson)]
    [InlineData(0, SeededLegacyJson)]
    public async Task LegacyRowBytesRevisionAndSirensSurviveReadAndStartupSeed(long revision, string json)
    {
        var databasePath = await CreateMigratedDatabaseAsync($"legacy-{revision}-{json.Length}.db");
        await InsertRowAsync(databasePath, revision, json);

        var store = new SqliteRevisionedConfigurationStore(databasePath);
        var read = await store.ReadAsync();
        Assert.Equal(revision, read.Revision);
        Assert.Equal(AllLegacyCameraIds, read.Configuration.EnabledCameras);
        Assert.Null(read.Configuration.CameraInventory);
        Assert.Null(read.Configuration.SchemaVersion);
        Assert.False(read.Configuration.CarriesInventoryExtensions);
        if (json == SampleLegacyJson)
        {
            Assert.Equal(["sample-camera-04", "sample-camera-08"], read.Configuration.EnabledSirens);
        }

        // The live startup path re-runs the seed on every boot; it must never touch an existing row.
        await store.InitializeAsync(new DashboardConfiguration(AllLegacyCameraIds, []));
        Assert.Equal(revision, await store.TryReadRevisionAsync());
        var row = await ReadRowAsync(databasePath);
        Assert.Equal(revision, row.Revision);
        Assert.Equal(json, row.Json);
    }

    [Fact]
    public async Task FreshSeedStillWritesTheExactLegacyShapedDocument()
    {
        var databasePath = await CreateMigratedDatabaseAsync("fresh-seed.db");
        var store = new SqliteRevisionedConfigurationStore(databasePath);
        await store.InitializeAsync(new DashboardConfiguration(AllLegacyCameraIds, []));

        var row = await ReadRowAsync(databasePath);
        Assert.Equal(0, row.Revision);
        Assert.Equal(SeededLegacyJson, row.Json);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    public async Task InventoryRoundTripsThroughSqliteWithCompareAndSwap(int count)
    {
        var databasePath = await CreateMigratedDatabaseAsync($"roundtrip-{count}.db");
        var store = new SqliteRevisionedConfigurationStore(databasePath);
        await store.InitializeAsync(new DashboardConfiguration(AllLegacyCameraIds, []));

        var candidate = new DashboardConfiguration(
            ["sample-camera-01"], [], DashboardConfigurationSchema.CurrentVersion, BuildInventory(count));
        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryUpdateAsync(0, candidate));

        var read = await store.ReadAsync();
        Assert.Equal(1, read.Revision);
        Assert.Equal(DashboardConfigurationSchema.CurrentVersion, read.Configuration.SchemaVersion);
        Assert.NotNull(read.Configuration.CameraInventory);
        Assert.Equal(count, read.Configuration.CameraInventory.Cameras.Count);
        Assert.Equal(candidate.CameraInventory!.Cameras, read.Configuration.CameraInventory.Cameras);

        // A stale writer must lose without changing the row.
        var before = await ReadRowAsync(databasePath);
        Assert.Equal(ConfigurationUpdateResult.Conflict,
            await store.TryUpdateAsync(0, new DashboardConfiguration(["sample-camera-05"], [])));
        var after = await ReadRowAsync(databasePath);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task LegacyEnableOnlyWritePreservesInventorySubtreeVerbatim()
    {
        var databasePath = await CreateMigratedDatabaseAsync("carry-forward.db");
        const string storedJson =
            """{"EnabledCameras":["sample-camera-01"],"EnabledSirens":["sample-camera-04"],"SchemaVersion":2,"CameraInventory":{"Cameras":[{"Id":"sample-camera-01","DisplayName":"Sample Camera 01","DisplayOrder":0,"Enabled":true,"FutureRole":"event.future_feature"}]},"MonitoringMode":"Inventory"}""";
        await InsertRowAsync(databasePath, 5, storedJson);

        var store = new SqliteRevisionedConfigurationStore(databasePath);
        Assert.Equal(ConfigurationUpdateResult.Updated,
            await store.TryUpdateAsync(5, new DashboardConfiguration(["sample-camera-05"], ["sample-camera-04", "sample-camera-08"])));

        var row = await ReadRowAsync(databasePath);
        Assert.Equal(6, row.Revision);
        Assert.Contains("\"FutureRole\":\"event.future_feature\"", row.Json, StringComparison.Ordinal);
        Assert.Contains("\"MonitoringMode\":\"Inventory\"", row.Json, StringComparison.Ordinal);

        var read = await store.ReadAsync();
        Assert.Equal(["sample-camera-05"], read.Configuration.EnabledCameras);
        Assert.Equal(["sample-camera-04", "sample-camera-08"], read.Configuration.EnabledSirens);
        // The stored document was written at schema 2; the carry-forward preserves it as saved, never upgrades it.
        Assert.Equal(DashboardConfigurationSchema.InventoryIntroducedVersion, read.Configuration.SchemaVersion);
        Assert.Equal("sample-camera-01", read.Configuration.CameraInventory!.Cameras.Single().Id);
        Assert.Equal(CameraMonitoringMode.Inventory, read.Configuration.MonitoringMode);
    }

    [Fact]
    public async Task SupportedSchemaTwoAndSchemaThreeRowsBothReadWithoutLoss()
    {
        // Pass 2 introduces the doorbell role as schema 3; schema 2 rows written by pass 1 stay readable as saved.
        var schemaTwoPath = await CreateMigratedDatabaseAsync("supported-schema2.db");
        const string schemaTwoJson =
            """{"EnabledCameras":["sample-camera-01"],"EnabledSirens":["sample-camera-04"],"SchemaVersion":2,"CameraInventory":{"Cameras":[{"Id":"sample-camera-01","DisplayName":"Sample Camera 01","DisplayOrder":0,"Enabled":true,"MotionEntityId":"binary_sensor.sample_camera_01_motion"}]}}""";
        await InsertRowAsync(schemaTwoPath, 2, schemaTwoJson);
        var schemaTwo = await new SqliteRevisionedConfigurationStore(schemaTwoPath).ReadAsync();
        Assert.Equal(2, schemaTwo.Configuration.SchemaVersion);
        Assert.Equal("sample-camera-01", schemaTwo.Configuration.CameraInventory!.Cameras.Single().Id);
        Assert.Equal((2L, schemaTwoJson), await ReadRowAsync(schemaTwoPath));

        var schemaThreePath = await CreateMigratedDatabaseAsync("supported-schema3.db");
        const string schemaThreeJson =
            """{"EnabledCameras":[],"EnabledSirens":[],"SchemaVersion":3,"CameraInventory":{"Cameras":[{"Id":"gate","DisplayName":"Gate","DisplayOrder":0,"Enabled":true,"DoorbellEntityId":"binary_sensor.gate_ding"}]}}""";
        await InsertRowAsync(schemaThreePath, 1, schemaThreeJson);
        var schemaThree = await new SqliteRevisionedConfigurationStore(schemaThreePath).ReadAsync();
        Assert.Equal(3, schemaThree.Configuration.SchemaVersion);
        Assert.Equal("binary_sensor.gate_ding", schemaThree.Configuration.CameraInventory!.Cameras.Single().DoorbellEntityId);
    }

    [Fact]
    public async Task SchemaTwoRowEvolvesToSchemaThreeOnTypedWriteWithoutDroppingData()
    {
        var databasePath = await CreateMigratedDatabaseAsync("schema-evolution.db");
        const string schemaTwoJson =
            """{"EnabledCameras":["sample-camera-01"],"EnabledSirens":["sample-camera-04"],"SchemaVersion":2,"CameraInventory":{"Cameras":[{"Id":"sample-camera-01","DisplayName":"Sample Camera 01","DisplayOrder":0,"Enabled":true,"SnapshotEntityId":"camera.sample_camera_01_snapshots","MotionEntityId":"binary_sensor.sample_camera_01_motion"}]},"MonitoringMode":"Inventory"}""";
        await InsertRowAsync(databasePath, 6, schemaTwoJson);

        var store = new SqliteRevisionedConfigurationStore(databasePath);
        var read = await store.ReadAsync();
        var existing = read.Configuration.CameraInventory!.Cameras.Single();
        var candidate = new DashboardConfiguration(
            read.Configuration.EnabledCameras,
            read.Configuration.EnabledSirens,
            DashboardConfigurationSchema.CurrentVersion,
            new CameraInventory([
                existing,
                new InventoryCamera("porch", "Porch", 1, true, doorbellEntityId: "binary_sensor.porch_ding"),
            ]),
            read.Configuration.MonitoringMode);
        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryUpdateAsync(6, candidate));

        var evolved = await store.ReadAsync();
        Assert.Equal(7, evolved.Revision);
        Assert.Equal(DashboardConfigurationSchema.CurrentVersion, evolved.Configuration.SchemaVersion);
        Assert.Equal(CameraMonitoringMode.Inventory, evolved.Configuration.MonitoringMode);
        var carried = evolved.Configuration.CameraInventory!.Cameras.Single(camera => camera.Id == "sample-camera-01");
        Assert.Equal("camera.sample_camera_01_snapshots", carried.SnapshotEntityId);
        Assert.Equal("binary_sensor.sample_camera_01_motion", carried.MotionEntityId);
        Assert.Null(carried.DoorbellEntityId);
        Assert.Contains("\"SchemaVersion\":3", (await ReadRowAsync(databasePath)).Json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownFutureSchemaFailsNamedAndIsNeverOverwritten()
    {
        var databasePath = await CreateMigratedDatabaseAsync("unknown-schema.db");
        const string futureJson =
            """{"EnabledCameras":["sample-camera-01"],"EnabledSirens":[],"SchemaVersion":4,"CameraInventory":{"Cameras":[]},"FutureTopLevel":true}""";
        await InsertRowAsync(databasePath, 2, futureJson);

        var store = new SqliteRevisionedConfigurationStore(databasePath);
        var readFailure = await Assert.ThrowsAsync<UnknownConfigurationSchemaException>(
            async () => await store.ReadAsync());
        Assert.Equal(4, readFailure.SchemaVersion);

        await Assert.ThrowsAsync<UnknownConfigurationSchemaException>(async () =>
            await store.TryUpdateAsync(2, new DashboardConfiguration(["sample-camera-05"], [])));
        await Assert.ThrowsAsync<UnknownConfigurationSchemaException>(async () =>
            await store.TryUpdateAsync(2, new DashboardConfiguration(
                [], [], DashboardConfigurationSchema.CurrentVersion, BuildInventory(1))));

        Assert.Equal(2, await store.TryReadRevisionAsync());
        var row = await ReadRowAsync(databasePath);
        Assert.Equal(2, row.Revision);
        Assert.Equal(futureJson, row.Json);
    }

    [Fact]
    public async Task InventoryWithoutSchemaVersionIsMalformedAndRefusedWithoutOverwrite()
    {
        var databasePath = await CreateMigratedDatabaseAsync("missing-schema.db");
        const string malformedJson =
            """{"EnabledCameras":[],"EnabledSirens":[],"CameraInventory":{"Cameras":[]}}""";
        await InsertRowAsync(databasePath, 1, malformedJson);

        var store = new SqliteRevisionedConfigurationStore(databasePath);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await store.ReadAsync());
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.TryUpdateAsync(1, new DashboardConfiguration(["sample-camera-05"], [])));

        var row = await ReadRowAsync(databasePath);
        Assert.Equal((1, malformedJson), row);
    }

    [Fact]
    public async Task SemanticallyInvalidStoredInventoryFailsClosedOnReadYetLegacyWritePreservesIt()
    {
        var databasePath = await CreateMigratedDatabaseAsync("semantic-invalid.db");
        const string duplicateIdsJson =
            """{"EnabledCameras":[],"EnabledSirens":["sample-camera-04"],"SchemaVersion":2,"CameraInventory":{"Cameras":[{"Id":"twin","DisplayName":"Twin A","DisplayOrder":0,"Enabled":true},{"Id":"twin","DisplayName":"Twin B","DisplayOrder":1,"Enabled":true}]}}""";
        await InsertRowAsync(databasePath, 3, duplicateIdsJson);

        var store = new SqliteRevisionedConfigurationStore(databasePath);
        var failure = await Assert.ThrowsAnyAsync<InvalidDataException>(async () => await store.ReadAsync());
        Assert.IsNotType<UnknownConfigurationSchemaException>(failure);

        // The enable-only seam is structural: it carries the stored inventory subtree forward verbatim instead of
        // revalidating or erasing it, so no stored data is lost while the typed read path stays failed-closed.
        Assert.Equal(ConfigurationUpdateResult.Updated,
            await store.TryUpdateAsync(3, new DashboardConfiguration(["sample-camera-05"], ["sample-camera-04"])));
        var row = await ReadRowAsync(databasePath);
        Assert.Equal(4, row.Revision);
        Assert.Contains("\"Twin A\"", row.Json, StringComparison.Ordinal);
        Assert.Contains("\"Twin B\"", row.Json, StringComparison.Ordinal);
        Assert.Contains("\"sample-camera-05\"", row.Json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitEmptyInventoryIsDistinctFromAbsentLegacyInventory()
    {
        var databasePath = await CreateMigratedDatabaseAsync("explicit-empty.db");
        const string explicitEmptyJson =
            """{"EnabledCameras":[],"EnabledSirens":[],"SchemaVersion":2,"CameraInventory":{"Cameras":[]}}""";
        await InsertRowAsync(databasePath, 1, explicitEmptyJson);
        var explicitEmpty = await new SqliteRevisionedConfigurationStore(databasePath).ReadAsync();
        Assert.NotNull(explicitEmpty.Configuration.CameraInventory);
        Assert.Empty(explicitEmpty.Configuration.CameraInventory.Cameras);

        var legacyPath = await CreateMigratedDatabaseAsync("absent-legacy.db");
        await InsertRowAsync(legacyPath, 1, SampleLegacyJson);
        var legacy = await new SqliteRevisionedConfigurationStore(legacyPath).ReadAsync();
        Assert.Null(legacy.Configuration.CameraInventory);
    }

    [Fact]
    public async Task OversizedConfigurationDocumentIsRefusedWithoutOverwrite()
    {
        var databasePath = await CreateMigratedDatabaseAsync("oversized.db");
        var oversizedJson =
            $$"""{"EnabledCameras":[],"EnabledSirens":[],"Padding":"{{new string('x', 300_000)}}"}""";
        await InsertRowAsync(databasePath, 7, oversizedJson);

        var store = new SqliteRevisionedConfigurationStore(databasePath);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await store.ReadAsync());
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.TryUpdateAsync(7, new DashboardConfiguration(["sample-camera-05"], [])));
        var row = await ReadRowAsync(databasePath);
        Assert.Equal(7, row.Revision);
        Assert.Equal(oversizedJson.Length, row.Json.Length);
    }

    [Fact]
    public async Task BackupRestoreFixtureReturnsTheExactLegacyRowAndStaysWritable()
    {
        var databasePath = await CreateMigratedDatabaseAsync("restore.db");
        await InsertRowAsync(databasePath, 1, SampleLegacyJson);

        SqliteConnection.ClearAllPools();
        var backupPath = databasePath + ".backup";
        File.Copy(databasePath, backupPath);

        var store = new SqliteRevisionedConfigurationStore(databasePath);
        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryUpdateAsync(1, new DashboardConfiguration(
            ["sample-camera-01"], ["sample-camera-04", "sample-camera-08"], DashboardConfigurationSchema.CurrentVersion, BuildInventory(8))));
        Assert.Equal(2, (await store.ReadAsync()).Revision);

        SqliteConnection.ClearAllPools();
        File.Copy(backupPath, databasePath, overwrite: true);

        var restored = new SqliteRevisionedConfigurationStore(databasePath);
        var read = await restored.ReadAsync();
        Assert.Equal(1, read.Revision);
        Assert.Null(read.Configuration.CameraInventory);
        Assert.Equal(["sample-camera-04", "sample-camera-08"], read.Configuration.EnabledSirens);
        Assert.Equal((1, SampleLegacyJson), await ReadRowAsync(databasePath));

        Assert.Equal(ConfigurationUpdateResult.Updated,
            await restored.TryUpdateAsync(1, new DashboardConfiguration(["sample-camera-01"], ["sample-camera-04", "sample-camera-08"])));
        Assert.Equal(2, await restored.TryReadRevisionAsync());
    }

    /// <summary>
    /// Each row plants one or more inventory-extension keys whose casing differs from the written PascalCase
    /// spelling: camel, lower and upper variants, the reviewer's future-schema-plus-inventory probe, and a valid
    /// current-schema document carrying one case-varied key alongside exact ones.
    /// </summary>
    public static TheoryData<int, string> CaseVariedExtensionDocuments => new()
    {
        { 0, """{"EnabledCameras":[],"EnabledSirens":[],"schemaVersion":3,"cameraInventory":{"Cameras":[]}}""" },
        { 1, """{"EnabledCameras":[],"EnabledSirens":[],"schemaVersion":2}""" },
        { 2, """{"EnabledCameras":[],"EnabledSirens":[],"schemaversion":2}""" },
        { 3, """{"EnabledCameras":[],"EnabledSirens":[],"SCHEMAVERSION":2}""" },
        { 4, """{"EnabledCameras":[],"EnabledSirens":[],"cameraInventory":{"Cameras":[]}}""" },
        { 5, """{"EnabledCameras":[],"EnabledSirens":[],"CameraINVENTORY":{"Cameras":[]}}""" },
        { 6, """{"EnabledCameras":[],"EnabledSirens":[],"monitoringMode":"Inventory"}""" },
        { 7, """{"EnabledCameras":[],"EnabledSirens":[],"MONITORINGMODE":"Legacy"}""" },
        { 8, """{"EnabledCameras":[],"EnabledSirens":[],"SchemaVersion":2,"CameraInventory":{"Cameras":[]},"monitoringMode":"Inventory"}""" },
    };

    [Theory]
    [MemberData(nameof(CaseVariedExtensionDocuments))]
    public async Task CaseVariedInventoryExtensionKeysAreRefusedOnReadAndWriteWithoutDataLoss(int index, string storedJson)
    {
        var databasePath = await CreateMigratedDatabaseAsync($"case-varied-{index}.db");
        await InsertRowAsync(databasePath, 4, storedJson);
        var store = new SqliteRevisionedConfigurationStore(databasePath);

        // The read must refuse: a case-varied extension key can never be interpreted as a plain legacy document.
        await Assert.ThrowsAsync<InvalidDataException>(async () => await store.ReadAsync());

        // Neither an enable-only candidate nor an explicit inventory candidate may overwrite the row.
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.TryUpdateAsync(4, new DashboardConfiguration(["sample-camera-05"], [])));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.TryUpdateAsync(4, new DashboardConfiguration(
                [], [], DashboardConfigurationSchema.CurrentVersion, BuildInventory(1))));

        Assert.Equal((4L, storedJson), await ReadRowAsync(databasePath));
    }

    [Fact]
    public async Task InventoryRoundTripSurvivesStoreRestart()
    {
        var databasePath = await CreateMigratedDatabaseAsync("restart.db");
        var store = new SqliteRevisionedConfigurationStore(databasePath);
        await store.InitializeAsync(new DashboardConfiguration(AllLegacyCameraIds, []));
        var candidate = new DashboardConfiguration(
            ["sample-camera-01"], [], DashboardConfigurationSchema.CurrentVersion, BuildInventory(12), CameraMonitoringMode.Inventory);
        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryUpdateAsync(0, candidate));

        var restarted = new SqliteRevisionedConfigurationStore(databasePath);
        var read = await restarted.ReadAsync();
        Assert.Equal(1, read.Revision);
        Assert.Equal(CameraMonitoringMode.Inventory, read.Configuration.MonitoringMode);
        Assert.Equal(candidate.CameraInventory!.Cameras, read.Configuration.CameraInventory!.Cameras);
        var roundTripped = JsonSerializer.Deserialize<DashboardConfiguration>(
            JsonSerializer.Serialize(read.Configuration));
        Assert.Equal(read.Configuration.CameraInventory.Cameras, roundTripped!.CameraInventory!.Cameras);
    }

    /// <summary>
    /// Pass 2 correction 1: duplicate JSON keys surface from <c>JsonNode</c> as <see cref="ArgumentException"/>,
    /// and only when an object's properties are materialized — which can happen at parse-time access or at any
    /// later lazy access (the nested case). The store's guard owns the seam, so every path must see the named
    /// <see cref="InvalidDataException"/> refusal and the row must never be mutated.
    /// </summary>
    [Theory]
    [InlineData("top-level-cameras", """{"EnabledCameras":["sample-camera-01"],"EnabledCameras":["sample-camera-07"],"EnabledSirens":[]}""")]
    [InlineData("top-level-sirens", """{"EnabledCameras":["sample-camera-01"],"EnabledSirens":["sample-camera-04"],"EnabledSirens":["sample-camera-08"]}""")]
    [InlineData("top-level-schema", """{"EnabledCameras":[],"EnabledSirens":[],"SchemaVersion":3,"SchemaVersion":3,"CameraInventory":{"Cameras":[]},"MonitoringMode":"Inventory"}""")]
    [InlineData("nested-lazy-access", """{"EnabledCameras":[],"EnabledSirens":[],"SchemaVersion":3,"CameraInventory":{"Cameras":[],"Cameras":[]},"MonitoringMode":"Inventory"}""")]
    public async Task DuplicateJsonKeysAreRefusedAsUnreadableOnReadAndWriteWithoutRowMutation(string label, string storedJson)
    {
        var databasePath = await CreateMigratedDatabaseAsync($"duplicate-{label}.db");
        await InsertRowAsync(databasePath, 5, storedJson);
        var store = new SqliteRevisionedConfigurationStore(databasePath);

        await Assert.ThrowsAsync<InvalidDataException>(async () => await store.ReadAsync());

        // A write against the duplicate-key row is the same named refusal — including the enable-only path,
        // whose carry-forward clones the stored inventory subtree and would otherwise trip the lazy access.
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await store.TryUpdateAsync(5, new DashboardConfiguration(AllLegacyCameraIds, [])));

        Assert.Equal((5L, storedJson), await ReadRowAsync(databasePath));
    }

    /// <summary>
    /// Pass 3 correction 1: the atomic first-row seam. Creation commits the complete validated candidate at
    /// revision 1 in one statement; absence is the expectation, so any existing row — even the revision-0 seed —
    /// answers Conflict and is never overwritten or deleted.
    /// </summary>
    [Fact]
    public async Task TryCreateCommitsTheCompleteCandidateAtRevisionOne()
    {
        var databasePath = await CreateMigratedDatabaseAsync("create-first.db");
        var store = new SqliteRevisionedConfigurationStore(databasePath);
        Assert.Null(await store.TryReadRevisionAsync());

        var candidate = new DashboardConfiguration(
            [], [],
            DashboardConfigurationSchema.CurrentVersion,
            new CameraInventory([new InventoryCamera("camera-00000001", "Porch", 0, true, "camera.porch_snap")]),
            CameraMonitoringMode.Inventory);
        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryCreateAsync(candidate));

        var stored = await store.ReadAsync();
        Assert.Equal(1, stored.Revision);
        Assert.Equal(CameraMonitoringMode.Inventory, stored.Configuration.MonitoringMode);
        Assert.Equal("Porch", Assert.Single(stored.Configuration.CameraInventory!.Cameras).DisplayName);
    }

    [Fact]
    public async Task TryCreateConflictsAgainstAnyExistingRowWithoutMutatingIt()
    {
        var databasePath = await CreateMigratedDatabaseAsync("create-existing.db");
        await InsertRowAsync(databasePath, 0, SeededLegacyJson);
        var store = new SqliteRevisionedConfigurationStore(databasePath);

        Assert.Equal(ConfigurationUpdateResult.Conflict, await store.TryCreateAsync(new DashboardConfiguration(
            [], [],
            DashboardConfigurationSchema.CurrentVersion,
            new CameraInventory([]),
            CameraMonitoringMode.Inventory)));

        Assert.Equal((0L, SeededLegacyJson), await ReadRowAsync(databasePath));
    }

    [Fact]
    public async Task RacingCreatesCommitExactlyTheFirstCandidate()
    {
        var databasePath = await CreateMigratedDatabaseAsync("create-race.db");
        var store = new SqliteRevisionedConfigurationStore(databasePath);
        var first = new DashboardConfiguration(
            [], [], DashboardConfigurationSchema.CurrentVersion, new CameraInventory([]), CameraMonitoringMode.Inventory);
        var second = new DashboardConfiguration(
            ["sample-camera-01"], [], DashboardConfigurationSchema.CurrentVersion, new CameraInventory([]), CameraMonitoringMode.Inventory);

        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryCreateAsync(first));
        Assert.Equal(ConfigurationUpdateResult.Conflict, await store.TryCreateAsync(second));

        var stored = await store.ReadAsync();
        Assert.Equal(1, stored.Revision);
        Assert.Empty(stored.Configuration.EnabledCameras);
    }

    [Fact]
    public async Task CancelledCreateLeavesNoRow()
    {
        var databasePath = await CreateMigratedDatabaseAsync("create-cancelled.db");
        var store = new SqliteRevisionedConfigurationStore(databasePath);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.TryCreateAsync(
            new DashboardConfiguration(
                [], [], DashboardConfigurationSchema.CurrentVersion, new CameraInventory([]), CameraMonitoringMode.Inventory),
            cancelled.Token));

        Assert.Null(await store.TryReadRevisionAsync());
    }

    [Fact]
    public async Task InMemoryStoreAlwaysHoldsARowSoCreationConflicts()
    {
        var store = new RevisionedConfigurationStore(new DashboardConfiguration([], []));
        Assert.Equal(ConfigurationUpdateResult.Conflict, await store.TryCreateAsync(new DashboardConfiguration(
            [], [], DashboardConfigurationSchema.CurrentVersion, new CameraInventory([]), CameraMonitoringMode.Inventory)));
        Assert.Equal(0, (await store.ReadAsync()).Revision);
    }
}
