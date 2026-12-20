using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CameraSecurityDashboard.Application.Audit;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Infrastructure.Persistence;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CameraSecurityDashboard.Server.IntegrationTests;

/// <summary>
/// R1 pass 3 correction 1, composed host: first-save integrity on a genuinely fresh setup installation. No
/// durable row may exist before the complete candidate has validated and the audit has authorized the write;
/// the first row is created atomically inside the audited action, only by the explicit Inventory activation.
/// Invalid candidates, draft saves, audit unavailability and cancellation before the commit all leave NO row,
/// so the install still answers setup after a restart instead of silently becoming the compiled legacy world.
/// Synthetic throughout: no real Home Assistant, camera, siren or switch is ever contacted.
/// </summary>
public sealed class InventoryFirstSaveIntegrityTests : IDisposable
{
    private readonly string _dataDirectory = Directory.CreateTempSubdirectory("camera-dashboard-firstsave-").FullName;

    public InventoryFirstSaveIntegrityTests()
    {
        // The demo-exit marker makes the fresh install a genuine setup host instead of a demo.
        File.WriteAllText(Path.Combine(_dataDirectory, "demo-exit.marker"), "2026-01-01T00:00:00Z\n");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string DatabasePath => Path.Combine(_dataDirectory, "dashboard.db");

    private IngressFactory CreateSetupFactory(Action<IServiceCollection>? configure = null) => new(
        roles: new TestRoleResolver(new Dictionary<string, bool?>
        {
            ["admin-1"] = true,
            [Supervisor.UserId] = false,
        }),
        configure: configure,
        settings: new Dictionary<string, string?> { ["Dashboard:DataDirectory"] = _dataDirectory },
        freshInstall: true);

    private static HttpRequestMessage InventoryPut(long revision, string? monitoringMode, params object[] cameras)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration/inventory")
        {
            Content = JsonContent.Create(new { monitoringMode, cameras }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
        return request;
    }

    private async Task<long?> ReadDurableRevisionAsync() =>
        await new SqliteRevisionedConfigurationStore(DatabasePath).TryReadRevisionAsync();

    private async Task AssertRestartStillAnswersSetupAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        await using var restarted = CreateSetupFactory();
        using var client = restarted.CreateIngressClient();
        using var response = await client.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bootstrap = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("setup", bootstrap.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task InvalidFirstSavesLeaveNoRowAndSetupSurvivesRestart()
    {
        await using (var factory = CreateSetupFactory())
        {
            using var admin = factory.CreateIngressClient("admin-1");

            using var emptyName = await admin.SendAsync(InventoryPut(0, "Inventory",
                new { displayName = "", displayOrder = 0, enabled = false }));
            Assert.Equal(HttpStatusCode.BadRequest, emptyName.StatusCode);
            Assert.Contains("camera-inventory-invalid", await emptyName.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Null(await ReadDurableRevisionAsync());

            using var unknownId = await admin.SendAsync(InventoryPut(0, "Inventory",
                new { id = "camera-deadbeef", displayName = "Ghost", displayOrder = 0, enabled = false }));
            Assert.Equal(HttpStatusCode.BadRequest, unknownId.StatusCode);
            Assert.Contains("camera-unknown-id", await unknownId.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Null(await ReadDurableRevisionAsync());

            using var sourceless = await admin.SendAsync(InventoryPut(0, "Inventory",
                new { displayName = "Porch", displayOrder = 0, enabled = true }));
            Assert.Equal(HttpStatusCode.BadRequest, sourceless.StatusCode);
            Assert.Contains("enabled-camera-needs-display-source", await sourceless.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Null(await ReadDurableRevisionAsync());
        }

        await AssertRestartStillAnswersSetupAsync();
    }

    [Fact]
    public async Task DraftFirstSaveIsRefusedByNameAndLeavesNoRow()
    {
        await using (var factory = CreateSetupFactory())
        {
            using var admin = factory.CreateIngressClient("admin-1");

            using var draft = await admin.SendAsync(InventoryPut(0, "Legacy",
                new { displayName = "Porch", displayOrder = 0, enabled = true, snapshotEntityId = "camera.porch_snap" }));
            Assert.Equal(HttpStatusCode.Conflict, draft.StatusCode);
            Assert.Contains("setup-requires-activation", await draft.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Null(await ReadDurableRevisionAsync());

            using var emptyDraft = await admin.SendAsync(InventoryPut(0, "Legacy"));
            Assert.Equal(HttpStatusCode.Conflict, emptyDraft.StatusCode);
            Assert.Contains("setup-requires-activation", await emptyDraft.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Null(await ReadDurableRevisionAsync());
        }

        await AssertRestartStillAnswersSetupAsync();
    }

    private sealed class FailingAuditWriter : IAuditWriter
    {
        public ValueTask WriteAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default) =>
            throw new IOException("audit storage unavailable");
    }

    [Fact]
    public async Task AuditUnavailableFirstSaveLeavesNoRow()
    {
        await using (var factory = CreateSetupFactory(services =>
        {
            services.RemoveAll<IAuditWriter>();
            services.AddSingleton<IAuditWriter>(new FailingAuditWriter());
        }))
        {
            using var admin = factory.CreateIngressClient("admin-1");
            using var refused = await admin.SendAsync(InventoryPut(0, "Inventory",
                new { displayName = "Porch", displayOrder = 0, enabled = true, snapshotEntityId = "camera.porch_snap" }));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Null(await ReadDurableRevisionAsync());
        }

        await AssertRestartStillAnswersSetupAsync();
    }

    /// <summary>Audits successfully, then aborts the request, so the protected action runs with a cancelled token.</summary>
    private sealed class AbortingAuditWriter(IHttpContextAccessor accessor) : IAuditWriter
    {
        public ValueTask WriteAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (envelope.Action == "configuration-inventory-update")
            {
                accessor.HttpContext?.Abort();
            }

            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task CancellationBeforeTheFirstCommitLeavesNoRow()
    {
        await using (var factory = CreateSetupFactory(services =>
        {
            services.AddHttpContextAccessor();
            services.RemoveAll<IAuditWriter>();
            services.AddSingleton<IAuditWriter>(provider =>
                new AbortingAuditWriter(provider.GetRequiredService<IHttpContextAccessor>()));
        }))
        {
            using var admin = factory.CreateIngressClient("admin-1");
            try
            {
                using var response = await admin.SendAsync(InventoryPut(0, "Inventory",
                    new { displayName = "Porch", displayOrder = 0, enabled = true, snapshotEntityId = "camera.porch_snap" }));
                // An aborted in-memory request may still surface a status; the durable facts below decide.
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
            {
            }

            Assert.Null(await ReadDurableRevisionAsync());
        }

        await AssertRestartStillAnswersSetupAsync();
    }

    [Fact]
    public async Task NumericOrUndefinedMonitoringModeIsRefusedBeforeAnyRowExists()
    {
        await using (var factory = CreateSetupFactory())
        {
            using var admin = factory.CreateIngressClient("admin-1");
            foreach (var mode in new string?[] { "0", "1", "7", "2", "unknown", null })
            {
                using var refused = await admin.SendAsync(InventoryPut(0, mode,
                    new { displayName = "Porch", displayOrder = 0, enabled = false }));
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("unsupported-monitoring-mode", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                Assert.Null(await ReadDurableRevisionAsync());
            }
        }

        await AssertRestartStillAnswersSetupAsync();
    }

    [Fact]
    public async Task ConcurrentFirstActivationsCommitExactlyOneRow()
    {
        string? winnerName;
        await using (var factory = CreateSetupFactory())
        {
            using var first = factory.CreateIngressClient("admin-1");
            using var second = factory.CreateIngressClient("admin-1");
            using var requestA = InventoryPut(0, "Inventory",
                new { displayName = "Alpha", displayOrder = 0, enabled = true, snapshotEntityId = "camera.alpha_snap" });
            using var requestB = InventoryPut(0, "Inventory",
                new { displayName = "Beta", displayOrder = 0, enabled = true, snapshotEntityId = "camera.beta_snap" });
            var sendA = first.SendAsync(requestA);
            var sendB = second.SendAsync(requestB);
            var responses = await Task.WhenAll(sendA, sendB);
            using var responseA = responses[0];
            using var responseB = responses[1];

            var statuses = new[] { responseA.StatusCode, responseB.StatusCode };
            Assert.Contains(HttpStatusCode.OK, statuses);
            Assert.Contains(HttpStatusCode.Conflict, statuses);

            var winner = responseA.StatusCode == HttpStatusCode.OK ? responseA : responseB;
            var payload = JsonElement.Parse(await winner.Content.ReadAsStringAsync());
            Assert.Equal(1, payload.GetProperty("revision").GetInt64());
            winnerName = payload.GetProperty("cameras").EnumerateArray().Single().GetProperty("displayName").GetString();

            var loser = responseA.StatusCode == HttpStatusCode.OK ? responseB : responseA;
            var conflict = JsonElement.Parse(await loser.Content.ReadAsStringAsync());
            Assert.Equal(1, conflict.GetProperty("currentRevision").GetInt64());

            var durable = await new SqliteRevisionedConfigurationStore(DatabasePath).ReadAsync();
            Assert.Equal(1, durable.Revision);
            Assert.Equal(winnerName,
                Assert.Single(durable.Configuration.CameraInventory!.Cameras).DisplayName);
        }

        // The committed activation converges to live on restart with exactly the winner's camera.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        await using var restarted = CreateSetupFactory();
        using var client = restarted.CreateIngressClient();
        using var bootstrapResponse = await client.GetAsync("/api/v1/bootstrap");
        var bootstrap = JsonElement.Parse(await bootstrapResponse.Content.ReadAsStringAsync());
        Assert.Equal("live", bootstrap.GetProperty("mode").GetString());
        var camera = Assert.Single(bootstrap.GetProperty("cameras").EnumerateArray());
        Assert.Equal(winnerName, camera.GetProperty("name").GetString());
    }

    [Fact]
    public async Task ExplicitEmptyInventoryActivationIsValidAndPresenceIsAuthoritative()
    {
        await using (var factory = CreateSetupFactory())
        {
            using var admin = factory.CreateIngressClient("admin-1");
            using var activation = await admin.SendAsync(InventoryPut(0, "Inventory"));
            Assert.Equal(HttpStatusCode.OK, activation.StatusCode);
            var saved = JsonElement.Parse(await activation.Content.ReadAsStringAsync());
            Assert.Equal(1, saved.GetProperty("revision").GetInt64());
            Assert.False(saved.GetProperty("applied").GetBoolean());
            Assert.Equal("Inventory", saved.GetProperty("monitoringMode").GetString());
            // Presence is authoritative: an explicitly saved empty inventory is present, not absent.
            Assert.True(saved.GetProperty("hasInventory").GetBoolean());
            Assert.Empty(saved.GetProperty("cameras").EnumerateArray());
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        await using var restarted = CreateSetupFactory();
        using var client = restarted.CreateIngressClient("admin-1");
        using var bootstrapResponse = await client.GetAsync("/api/v1/bootstrap");
        var bootstrap = JsonElement.Parse(await bootstrapResponse.Content.ReadAsStringAsync());
        Assert.Equal("live", bootstrap.GetProperty("mode").GetString());
        Assert.Empty(bootstrap.GetProperty("cameras").EnumerateArray());
        using var inventoryResponse = await client.GetAsync("/api/v1/configuration/inventory");
        var inventory = JsonElement.Parse(await inventoryResponse.Content.ReadAsStringAsync());
        Assert.Equal(1, inventory.GetProperty("revision").GetInt64());
        Assert.True(inventory.GetProperty("hasInventory").GetBoolean());
        Assert.Empty(inventory.GetProperty("cameras").EnumerateArray());
        Assert.Equal("Inventory", inventory.GetProperty("monitoringMode").GetString());
    }

    [Fact]
    public async Task ModeAwareStoreDelegatesCreationToTheModeOwnedStoreWhichAlwaysHoldsARow()
    {
        var setupStore = new RevisionedConfigurationStore(new DashboardConfiguration([], []));
        var demoStore = new RevisionedConfigurationStore(new DashboardConfiguration([], []));
        var marker = Path.Combine(_dataDirectory, "mode-aware.marker");
        var mode = new CameraSecurityDashboard.Server.Shell.DashboardModeState(
            DashboardMode.Setup,
            CameraSecurityDashboard.Domain.Cameras.CameraRegistry.CreateDefault(),
            CameraSecurityDashboard.Server.Demo.DemoCameraCatalog.Cameras,
            marker);
        var store = new CameraSecurityDashboard.Server.Shell.ModeAwareConfigurationStore(mode, demoStore, setupStore);
        Assert.Equal(ConfigurationUpdateResult.Conflict,
            await store.TryCreateAsync(new DashboardConfiguration([], [])));
    }
}
