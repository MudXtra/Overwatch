using System.Net;
using System.Net.Http.Json;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Application.Audit;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Application.Events;
using CameraSecurityDashboard.Application.Incidents;
using CameraSecurityDashboard.Application.Notifications;
using CameraSecurityDashboard.Domain.Incidents;
using CameraSecurityDashboard.Server.Security;
using CameraSecurityDashboard.Server.Media;
using CameraSecurityDashboard.Server.Live;
using CameraSecurityDashboard.Domain.Media;
using CameraSecurityDashboard.Domain.Cameras;
using CameraSecurityDashboard.Infrastructure.Files;
using CameraSecurityDashboard.Infrastructure.Media;
using CameraSecurityDashboard.Infrastructure.Persistence;
using CameraSecurityDashboard.Server.Maintenance;
using CameraSecurityDashboard.Server.IntegrationTests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CameraSecurityDashboard.Server.IntegrationTests;

public sealed class BackendSecurityTests
{
    private static readonly string[] SampleCamera01 = ["sample-camera-01"];
    private static readonly string[] SampleCameras01And05 = ["sample-camera-01", "sample-camera-05"];
    private static readonly string[] SyntheticSirens = ["sample-camera-04", "sample-camera-08"];

    public static IEnumerable<object[]> CanonicalCameras => CameraRegistry.CreateDefault()
        .Select(camera => new object[] { camera.Id, camera.Provider });

    public static TheoryData<string, string, string> InvalidSnapshotMoveJournals
    {
        get
        {
            const string id = "0123456789abcdef0123456789abcdef";
            const string fileName = id + ".jpg";
            var target = SnapshotStorageLayout.ManagedRelativePath(fileName);
            var alternateSeparator = Path.DirectorySeparatorChar == '/' ? '\\' : '/';
            return new()
            {
                { "not-an-opaque-id", fileName, target },
                { "fedcba9876543210fedcba9876543210", fileName, target },
                { id, Path.Combine("nested", fileName), target },
                { id, Path.GetFullPath(Path.Combine(Path.GetTempPath(), fileName)), target },
                { id, fileName, Path.Combine(".managed", "00", fileName) },
                { id, fileName, Path.Combine("..", "snapshots-prefix", target) },
                { id, fileName, Path.GetFullPath(Path.Combine(Path.GetTempPath(), target)) },
                { id.ToUpperInvariant(), fileName.ToUpperInvariant(),
                    SnapshotStorageLayout.ManagedRelativePath(fileName.ToUpperInvariant()) },
                { id, id + ".jpeg", SnapshotStorageLayout.ManagedRelativePath(id + ".jpeg") },
                { id, $"nested{alternateSeparator}{fileName}",
                    SnapshotStorageLayout.ManagedRelativePath($"nested{alternateSeparator}{fileName}") },
            };
        }
    }

    [Fact]
    public async Task ProcessHealthIsBoundedAndRequiresAUsableMigratedDatabase()
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("healthy", body, StringComparison.Ordinal);
        Assert.DoesNotContain("/", body, StringComparison.Ordinal);
        Assert.DoesNotContain("database", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DefaultAlarmConfigurationIsDisabledAndIntentFailsClosed()
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient();
        AddAuth(client, "valid-admin", csrf: "proof");

        using var response = await client.PostAsync("/api/v1/alarm/intents", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task AlarmIntentConfirmationReplayAndImmediateStopAreServerOwned()
    {
        await using var factory = new DashboardFactory(enableSyntheticSirens: true);
        using var client = factory.CreateClient();
        AddAuth(client, "valid-admin", csrf: "proof");

        using var intentResponse = await client.PostAsync("/api/v1/alarm/intents", null);
        Assert.Equal(HttpStatusCode.OK, intentResponse.StatusCode);
        var intentPayload = await intentResponse.Content.ReadFromJsonAsync<JsonElement>();
        var intentId = intentPayload.GetProperty("intentId").GetGuid();

        using var confirmation = await client.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId });
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        using var replay = await client.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId });
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);

        using var state = await client.GetAsync("/api/v1/alarm");
        Assert.Contains("on", await state.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        using var stop = await client.PostAsync("/api/v1/alarm/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);

        var commands = factory.Services.GetRequiredService<SyntheticAlarmPort>();
        Assert.All(commands.Commands.Where(command => command.Enabled),
            command => Assert.Equal(TimeSpan.FromSeconds(30), command.MaximumOnDuration));
        Assert.Equal(2, commands.Commands.Count(command => !command.Enabled));
    }

    [Fact]
    public async Task AlarmRejectsChangedConfirmationSetAndActiveSessionStopsOriginalSet()
    {
        await using var changedFactory = new DashboardFactory(enableSyntheticSirens: true);
        using var changedClient = changedFactory.CreateClient();
        AddAuth(changedClient, "valid-admin", csrf: "proof");
        var intent = await changedClient.PostAsync("/api/v1/alarm/intents", null);
        var intentId = (await intent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("intentId").GetGuid();
        var store = changedFactory.Services.GetRequiredService<IDashboardConfigurationStore>();
        Assert.Equal(ConfigurationUpdateResult.Updated, await store.TryUpdateAsync(
            0, new DashboardConfiguration(SampleCamera01, ["sample-camera-04"])));
        Assert.Equal(HttpStatusCode.Conflict,
            (await changedClient.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId })).StatusCode);
        Assert.Empty(changedFactory.Services.GetRequiredService<SyntheticAlarmPort>().Commands);

        await using var activeFactory = new DashboardFactory(enableSyntheticSirens: true);
        using var activeClient = activeFactory.CreateClient();
        AddAuth(activeClient, "valid-admin", csrf: "proof");
        var activeIntent = await activeClient.PostAsync("/api/v1/alarm/intents", null);
        var activeIntentId = (await activeIntent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("intentId").GetGuid();
        Assert.Equal(HttpStatusCode.OK,
            (await activeClient.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId = activeIntentId })).StatusCode);
        var activeStore = activeFactory.Services.GetRequiredService<IDashboardConfigurationStore>();
        Assert.Equal(ConfigurationUpdateResult.Updated, await activeStore.TryUpdateAsync(
            0, new DashboardConfiguration(SampleCamera01, ["sample-camera-04"])));
        Assert.Equal(HttpStatusCode.OK, (await activeClient.PostAsync("/api/v1/alarm/stop", null)).StatusCode);
        Assert.Equal(SyntheticSirens, activeFactory.Services.GetRequiredService<SyntheticAlarmPort>().Commands
            .Where(command => !command.Enabled).Select(command => command.SirenId).ToArray());
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("valid-user", HttpStatusCode.OK)]
    [InlineData("valid-admin", HttpStatusCode.OK)]
    public async Task CumulativeAuthenticationFailsClosed(string? session, HttpStatusCode expected)
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        AddAuth(client, session);

        using var response = await client.GetAsync("/api/v1/bootstrap");

        Assert.Equal(expected, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task HomeAssistantRoleChangesAreCheckedOnEveryRequest(bool? laterAnswer)
    {
        var answers = new Dictionary<string, bool?> { [Supervisor.UserId] = false, [Supervisor.AdminId] = true };
        var roles = new TestRoleResolver(answers);
        await using var factory = new DashboardFactory(roles: roles);
        using var client = factory.CreateClient();
        AddAuth(client, "valid-admin");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/admin/diagnostics")).StatusCode);
        var askedBefore = AskedCount(roles);

        answers[Supervisor.AdminId] = laterAnswer;

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/diagnostics")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/diagnostics")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/configuration")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/push/subscriptions")).StatusCode);
        var identity = (await client.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap")).GetProperty("identity");
        Assert.Equal("admin-1", identity.GetProperty("userId").GetString());
        Assert.Equal("user", identity.GetProperty("role").GetString());
        Assert.False(identity.GetProperty("capabilities").GetProperty("manageGlobalConfiguration").GetBoolean());
        Assert.InRange(AskedCount(roles), askedBefore + 6, int.MaxValue);
        lock (roles.Asked)
        {
            Assert.All(roles.Asked, userId => Assert.Equal(Supervisor.AdminId, userId));
        }

        answers[Supervisor.AdminId] = true;

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/admin/diagnostics")).StatusCode);
    }

    [Fact]
    public async Task CorsAndWebSocketOriginsAreExplicitAndCannotBeSpoofedByForwardingHeaders()
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "127.0.0.1");

        using var valid = await client.GetAsync("/api/v1/bootstrap");
        Assert.Equal("https://dashboard.test", valid.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("true", valid.Headers.GetValues("Access-Control-Allow-Credentials").Single());
        Assert.Contains("Origin", valid.Headers.Vary);

        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", "https://evil.test");
        using var foreign = await client.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        Assert.False(foreign.Headers.Contains("Access-Control-Allow-Origin"));
        using var socket = new HttpRequestMessage(HttpMethod.Get, "/hubs/state");
        socket.Headers.Add("Connection", "Upgrade");
        socket.Headers.Add("Upgrade", "websocket");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(socket)).StatusCode);

        client.DefaultRequestHeaders.Remove("Origin");
        using var withoutOrigin = await client.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.OK, withoutOrigin.StatusCode);
        Assert.False(withoutOrigin.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task AdminRoleRevocationHostOriginAndAntiforgeryAreEnforced()
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/diagnostics")).StatusCode);

        client.DefaultRequestHeaders.Remove("Cookie");
        AddAuth(client, "valid-admin");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/admin/diagnostics")).StatusCode);
        AddAuth(client, "valid-user");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/diagnostics")).StatusCode);
        AddAuth(client, "valid-admin");

        // Host pinning is gone (the peer gate replaced it): the Origin must be the authority the browser addressed, which is the
        // X-Forwarded-Host set by the trusted Supervisor. The raw Host header never matters.
        using var badHost = new HttpRequestMessage(HttpMethod.Get, "/api/v1/bootstrap");
        badHost.Headers.Host = "evil.test";
        badHost.Headers.Add("X-Forwarded-Host", "evil.test");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badHost)).StatusCode);
        using var containerHost = new HttpRequestMessage(HttpMethod.Get, "/api/v1/bootstrap");
        containerHost.Headers.Host = "camera-dashboard:8099";
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(containerHost)).StatusCode);

        using var missingCsrf = await client.PostAsJsonAsync("/api/v1/alarm/intents", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingCsrf.StatusCode);

        using var mismatchedCsrf = factory.CreateClient();
        AddAuth(mismatchedCsrf, "valid-admin", csrf: "proof");
        mismatchedCsrf.DefaultRequestHeaders.Remove("X-CSRF-Token");
        mismatchedCsrf.DefaultRequestHeaders.Add("X-CSRF-Token", "different");
        using var wrongCsrf = await mismatchedCsrf.PostAsJsonAsync("/api/v1/alarm/intents", new { });
        Assert.Equal(HttpStatusCode.BadRequest, wrongCsrf.StatusCode);

        using var originlessClient = factory.CreateClient();
        AddAuth(originlessClient, "valid-admin", csrf: "proof");
        originlessClient.DefaultRequestHeaders.Remove("Origin");
        using var missingOrigin = await originlessClient.PostAsJsonAsync("/api/v1/alarm/intents", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingOrigin.StatusCode);

        using var foreignWriter = factory.CreateClient();
        AddAuth(foreignWriter, "valid-admin", csrf: "proof");
        foreignWriter.DefaultRequestHeaders.Remove("Origin");
        foreignWriter.DefaultRequestHeaders.Add("Origin", "https://evil.test");
        using var crossOrigin = await foreignWriter.PostAsJsonAsync("/api/v1/alarm/intents", new { });
        Assert.Equal(HttpStatusCode.BadRequest, crossOrigin.StatusCode);
        Assert.DoesNotContain(
            factory.Services.GetRequiredService<InMemoryAuditWriter>().Entries,
            entry => entry.Action == "alarm-intent");

        client.DefaultRequestHeaders.Add("Origin", "https://evil.test");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/bootstrap")).StatusCode);
    }

    [Fact]
    public async Task ValidMutationIsRateLimitedAndAuditedWithoutSecrets()
    {
        await using var factory = new DashboardFactory(enableSyntheticSirens: true);
        using var client = factory.CreateClient();
        AddAuth(client, "valid-admin", csrf: "proof");

        var first = await client.PostAsJsonAsync("/api/v1/alarm/intents", new { });
        var second = await client.PostAsJsonAsync("/api/v1/alarm/intents", new { });
        var third = await client.PostAsJsonAsync("/api/v1/alarm/intents", new { });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        var audit = factory.Services.GetRequiredService<InMemoryAuditWriter>();
        Assert.Equal(2, audit.Entries.Count(entry => entry.Action == "alarm-intent"));
        Assert.All(audit.Entries, entry => Assert.DoesNotContain(Supervisor.AdminId, entry.Target, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProtectedActionAuditRetainsTheIngressIdentityWithoutTokens()
    {
        await using var factory = new DashboardFactory(enableSyntheticSirens: true);
        using var client = factory.CreateClient();
        AddAuth(client, "valid-admin", csrf: "proof");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "127.0.0.1");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ingress-audit-client/1.0");

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/v1/alarm/intents", null)).StatusCode);

        var entry = Assert.Single(factory.Services.GetRequiredService<InMemoryAuditWriter>().Entries);
        Assert.Equal(Supervisor.AdminId, entry.ActorId);
        Assert.True(entry.IsAdministrator);
        Assert.Equal("ingress", entry.Ingress);
        Assert.Null(entry.CloudflareIdentity);
        Assert.Equal(Supervisor.Peer, entry.ObservedSourceAddress);
        Assert.Equal("ingress-audit-client/1.0", entry.ClientDescription);
        var ingressToken = Supervisor.PathBase[(Supervisor.PathBase.LastIndexOf('/') + 1)..];
        Assert.NotEmpty(ingressToken);
        var serialized = JsonSerializer.Serialize(entry);
        Assert.DoesNotContain(ingressToken, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("proof", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OptedInInitialRingActivationIsPostOnlyOwnerIsolatedAndConfirmed()
    {
        var commands = new RingCommandRecorder();
        await using var factory = new DashboardFactory(mediaCommands: commands);
        using var owner = factory.CreateClient();
        AddAuth(owner, "valid-user", csrf: "proof");
        var created = await owner.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-02" });
        var path = AppVisibleMediaPath(await created.Content.ReadFromJsonAsync<JsonElement>());
        _ = await owner.GetAsync(path);
        Assert.Empty(commands.Changes);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path + "/activate", new { confirmed = false })).StatusCode);
        Assert.Empty(commands.Changes);
        using var unprotected = factory.CreateClient();
        AddAuth(unprotected, "valid-user");
        Assert.Equal(HttpStatusCode.BadRequest, (await unprotected.PostAsJsonAsync(path + "/activate", new { confirmed = true })).StatusCode);
        using var other = factory.CreateClient();
        AddAuth(other, "valid-admin", csrf: "proof");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(path + "/activate", new { confirmed = true })).StatusCode);
        owner.DefaultRequestHeaders.Remove("Origin");
        owner.DefaultRequestHeaders.Add("Origin", "https://other.invalid");
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path + "/activate", new { confirmed = true })).StatusCode);
        Assert.Empty(commands.Changes);
        owner.DefaultRequestHeaders.Remove("Origin");
        owner.DefaultRequestHeaders.Add("Origin", "https://dashboard.test");
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsJsonAsync(path + "/activate", new { confirmed = true })).StatusCode);
        Assert.Equal([true], commands.Changes);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await owner.PostAsJsonAsync(path + "/activate", new { confirmed = true })).StatusCode);
        Assert.Equal([true], commands.Changes);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(path)).StatusCode);
        Assert.Equal([true, false], commands.Changes);
    }

    private sealed class RingCommandRecorder : IHomeAssistantMediaCommands
    {
        public List<bool> Changes { get; } = [];
        public Task<string?> GetStreamAsync(string entityId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<bool?> GetSwitchAsync(string entityId, CancellationToken cancellationToken) => Task.FromResult<bool?>(false);
        public Task<bool> SetSwitchAsync(string entityId, bool enabled, CancellationToken cancellationToken)
        {
            Assert.Equal("switch.sample_camera_02_live_stream", entityId);
            Changes.Add(enabled);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task RingActivationRequiresProtectedOwnerBoundConfirmation()
    {
        await using var factory = new DashboardFactory();
        using var owner = factory.CreateClient();
        AddAuth(owner, "valid-user", csrf: "proof");
        var created = await owner.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-02" });
        var path = AppVisibleMediaPath(await created.Content.ReadFromJsonAsync<JsonElement>());
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path + "/activate", new { confirmed = false })).StatusCode);
        using var unprotected = factory.CreateClient();
        AddAuth(unprotected, "valid-user");
        Assert.Equal(HttpStatusCode.BadRequest, (await unprotected.PostAsJsonAsync(path + "/activate", new { confirmed = true })).StatusCode);
        using var other = factory.CreateClient();
        AddAuth(other, "valid-admin", csrf: "proof");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(path + "/activate", new { confirmed = true })).StatusCode);
        owner.DefaultRequestHeaders.Remove("Origin");
        owner.DefaultRequestHeaders.Add("Origin", "https://other.invalid");
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path + "/activate", new { confirmed = true })).StatusCode);
    }

    [Fact]
    public async Task ApprovedEightSurfaceInitializationFitsBoundedMediaCreationLimit()
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user", csrf: "proof");
        foreach (var camera in CameraRegistry.CreateDefault())
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = camera.Id })).StatusCode);
        for (var attempt = 0; attempt < 8; attempt++)
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" })).StatusCode);
    }

    [Fact]
    public async Task MediaEndpointIsOpaqueSameOriginAndRejectsUnknownCamera()
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user", csrf: "proof");

        var valid = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" });
        var invalid = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "http://private-ha.invalid" });

        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        var payload = await valid.Content.ReadAsStringAsync();
        Assert.DoesNotContain("sample-camera-01", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("http://", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", payload, StringComparison.OrdinalIgnoreCase);
        _ = AppVisibleMediaPath(JsonSerializer.Deserialize<JsonElement>(payload));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task AuthorizedOpaqueMediaFetchReleaseAndEventProjectionAreComposed()
    {
        await using var factory = new DashboardFactory(syntheticMedia: true);
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user", csrf: "proof");

        var created = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" });
        var mediaPath = AppVisibleMediaPath(await created.Content.ReadFromJsonAsync<JsonElement>());
        using var media = await client.GetAsync(mediaPath);
        Assert.Equal(HttpStatusCode.OK, media.StatusCode);
        Assert.Equal("live", media.Headers.GetValues("X-Media-State").Single());
        Assert.Equal([1, 2, 3, 4], await media.Content.ReadAsByteArrayAsync());
        var mediaAudit = factory.Services.GetRequiredService<InMemoryAuditWriter>().Entries
            .Where(entry => entry.Action.StartsWith("media-fetch", StringComparison.Ordinal)).ToArray();
        Assert.Contains(mediaAudit, entry => entry.Result == "attempted");
        await WaitForAuditAsync(factory.Services.GetRequiredService<InMemoryAuditWriter>(), "available");
        Assert.DoesNotContain(
            factory.Services.GetRequiredService<InMemoryAuditWriter>().Entries,
            entry => entry.Result == "delivered");

        var liveState = factory.Services.GetRequiredService<LiveStateService>();
        Assert.Equal(HomeAssistantIngestionResult.Accepted, await liveState.IngestFromHomeAssistantAsync(
            "binary_sensor.sample_camera_01_person", true, DateTimeOffset.UtcNow, default));
        var incidents = await client.GetFromJsonAsync<JsonElement>("/api/v1/incidents?page=0&pageSize=10&cameraId=sample-camera-01");
        Assert.Single(incidents.GetProperty("items").EnumerateArray());
        var bootstrap = await client.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap");
        Assert.Equal(1, bootstrap.GetProperty("stateSequence").GetInt64());
        var resync = await client.GetFromJsonAsync<JsonElement>("/api/v1/state/resync?afterSequence=0");
        Assert.Equal(1, resync.GetProperty("events").GetArrayLength());

        using var released = await client.DeleteAsync(mediaPath);
        Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(mediaPath)).StatusCode);
    }

    [Theory]
    [InlineData(MediaAdapterBehavior.Null)]
    [InlineData(MediaAdapterBehavior.Throw)]
    public async Task FailedMediaFetchNeverClaimsContentDelivery(MediaAdapterBehavior behavior)
    {
        await using var factory = new DashboardFactory(mediaAdapterBehavior: behavior);
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user", csrf: "proof");
        var created = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" });
        var path = AppVisibleMediaPath(await created.Content.ReadFromJsonAsync<JsonElement>());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(path)).StatusCode);
        var fetchAudit = factory.Services.GetRequiredService<InMemoryAuditWriter>().Entries
            .Where(entry => entry.Action.StartsWith("media-fetch", StringComparison.Ordinal)).ToArray();
        Assert.Contains(fetchAudit, entry => entry.Result == "attempted");
        await WaitForAuditAsync(
            factory.Services.GetRequiredService<InMemoryAuditWriter>(),
            behavior is MediaAdapterBehavior.Null ? "unavailable" : "failed");
        Assert.DoesNotContain(fetchAudit, entry => entry.Result is "released" or "delivered");
    }

    [Theory]
    [InlineData(MediaOutcomeAuditBehavior.Throw)]
    [InlineData(MediaOutcomeAuditBehavior.Block)]
    [InlineData(MediaOutcomeAuditBehavior.OverBound)]
    public async Task MediaOutcomeAuditCannotInterlockAvailableContent(MediaOutcomeAuditBehavior behavior)
    {
        var audit = new OutcomeControlledAuditWriter(behavior);
        await using var factory = new DashboardFactory(
            syntheticMedia: true, auditWriter: audit);
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user", csrf: "proof");
        var created = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" });
        var path = AppVisibleMediaPath(await created.Content.ReadFromJsonAsync<JsonElement>());

        var fetch = client.GetAsync(path);
        var timeout = Task.Delay(TimeSpan.FromSeconds(1));
        var completed = await Task.WhenAny(fetch, timeout);
        audit.Release();

        Assert.Same(fetch, completed);
        using var response = await fetch;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([1, 2, 3, 4], await response.Content.ReadAsByteArrayAsync());
        Assert.DoesNotContain(audit.Entries, entry => entry.Result == "delivered");
    }

    [Fact]
    public async Task ResponseBodyFailureNeverClaimsDeliveredMedia()
    {
        await using var factory = new DashboardFactory(
            syntheticMedia: true, failMediaResponseBody: true);
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user", csrf: "proof");
        var created = await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" });
        var path = AppVisibleMediaPath(await created.Content.ReadFromJsonAsync<JsonElement>());

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync(path));

        Assert.DoesNotContain(
            factory.Services.GetRequiredService<InMemoryAuditWriter>().Entries,
            entry => entry.Result == "delivered");
    }

    [Fact]
    public async Task SnapshotDiscoveryIsWorkBoundedRestartSafeAndEventuallyCoversNewEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-maintenance-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
                for (var index = 0; index < 1001; index++)
                {
                    var fileName = $"a-valid-{index:D4}.jpg";
                    await File.WriteAllBytesAsync(Path.Combine(snapshotDirectory, fileName), [1]);
                    db.Snapshots.Add(new SnapshotRecord
                    {
                        Id = $"a-valid-{index:D4}",
                        CameraId = "sample-camera-01",
                        CapturedAt = DateTimeOffset.UtcNow,
                        IsBaseline = false,
                        FileName = fileName,
                    });
                }

                db.Snapshots.Add(new SnapshotRecord
                {
                    Id = "z-missing",
                    CameraId = "sample-camera-01",
                    CapturedAt = DateTimeOffset.UtcNow,
                    IsBaseline = false,
                    FileName = "z-missing.jpg",
                });
                await db.SaveChangesAsync();
            }
            var orphanPath = Path.Combine(snapshotDirectory, "z-orphan.jpg");
            await File.WriteAllBytesAsync(orphanPath, [1]);
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            var discovery = new InstrumentedSnapshotFileDiscovery();
            using (var firstPass = new SqliteBackendMaintenanceTask(
                       databasePath, snapshotDirectory, broker, fileDiscovery: discovery))
            {
                await firstPass.RunAsync(DateTimeOffset.UtcNow, default);
            }
            var behindPath = Path.Combine(snapshotDirectory, "000-new-orphan.jpg");
            var aheadPath = Path.Combine(snapshotDirectory, "zzz-new-orphan.jpg");
            await File.WriteAllBytesAsync(behindPath, [1]);
            await File.WriteAllBytesAsync(aheadPath, [1]);
            using (var restartedPass = new SqliteBackendMaintenanceTask(
                       databasePath, snapshotDirectory, broker, fileDiscovery: discovery))
            {
                await restartedPass.RunAsync(DateTimeOffset.UtcNow, default);
            }
            using (var finalPass = new SqliteBackendMaintenanceTask(
                       databasePath, snapshotDirectory, broker, fileDiscovery: discovery))
            {
                await finalPass.RunAsync(DateTimeOffset.UtcNow, default);
            }

            await using var verified = DashboardDbContext.Create(databasePath);
            Assert.False(await verified.Snapshots.AnyAsync(snapshot => snapshot.Id == "z-missing"));
            Assert.False(File.Exists(orphanPath));
            Assert.False(File.Exists(behindPath));
            Assert.False(File.Exists(aheadPath));
            Assert.Equal(1001, await verified.Snapshots.CountAsync());
            Assert.Equal(1001, Directory.EnumerateFiles(snapshotDirectory, "*.jpg", SearchOption.AllDirectories).Count());
            Assert.Equal(3, discovery.InspectedPerPass.Count);
            Assert.All(discovery.InspectedPerPass, inspected => Assert.InRange(inspected, 1, 500));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(ReconciliationFaultBoundary.BeforeCommit, true)]
    [InlineData(ReconciliationFaultBoundary.BeforeCommit, false)]
    [InlineData(ReconciliationFaultBoundary.AfterCommit, false)]
    public async Task ReconciliationCheckpointAndMissingRowsAreAtomicAcrossFailures(
        ReconciliationFaultBoundary boundary,
        bool cancellation)
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-cursor-retry-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await SeedManagedSnapshotsAsync(databasePath, snapshotDirectory, 1001, missingIndex: 250);
            using var ownership = new SnapshotStorageOwnership(snapshotDirectory);
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            var fault = new FailOnceReconciliationTransaction(boundary, cancellation);
            using var maintenance = new SqliteBackendMaintenanceTask(
                databasePath, ownership, broker, reconciliationCommitter: fault);

            await Assert.ThrowsAnyAsync<Exception>(() =>
                maintenance.RunAsync(DateTimeOffset.UtcNow, default).AsTask());

            await using (var observed = DashboardDbContext.Create(databasePath))
            {
                var checkpoint = await observed.MaintenanceCheckpoints.SingleAsync();
                var missingExists = await observed.Snapshots.AnyAsync(snapshot =>
                    snapshot.Id == "000000000000000000000000000000fa");
                if (boundary is ReconciliationFaultBoundary.BeforeCommit)
                {
                    Assert.Null(checkpoint.SnapshotCursor);
                    Assert.True(missingExists);
                }
                else
                {
                    Assert.Equal("000000000000000000000000000001f3", checkpoint.SnapshotCursor);
                    Assert.False(missingExists);
                }
            }

            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);

            await using var verified = DashboardDbContext.Create(databasePath);
            Assert.False(await verified.Snapshots.AnyAsync(snapshot =>
                snapshot.Id == "000000000000000000000000000000fa"));
            var expectedAfterRetry = boundary is ReconciliationFaultBoundary.BeforeCommit
                ? "000000000000000000000000000001f3"
                : "000000000000000000000000000003e7";
            Assert.Equal(expectedAfterRetry,
                (await verified.MaintenanceCheckpoints.SingleAsync()).SnapshotCursor);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReconciliationAcrossMoreThanTwoBatchesDoesNotSkipAndWrapsCheckpoint()
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-cursor-volume-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await SeedManagedSnapshotsAsync(databasePath, snapshotDirectory, 1001, missingIndex: 250);
            using var ownership = new SnapshotStorageOwnership(snapshotDirectory);
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(databasePath, ownership, broker);

            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);
            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);
            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);

            await using var verified = DashboardDbContext.Create(databasePath);
            Assert.False(await verified.Snapshots.AnyAsync(record =>
                record.Id == "000000000000000000000000000000fa"));
            Assert.Equal(1000, await verified.Snapshots.CountAsync());
            Assert.Null((await verified.MaintenanceCheckpoints.SingleAsync()).SnapshotCursor);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReconciliationFailureRestartsFromTheSameSqlitePrefixWithFreshOwner()
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-checkpoint-restart-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await SeedManagedSnapshotsAsync(databasePath, snapshotDirectory, 1001, missingIndex: 250);
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using (var failed = new SqliteBackendMaintenanceTask(
                       databasePath,
                       snapshotDirectory,
                       broker,
                       reconciliationCommitter: new FailOnceReconciliationTransaction(
                           ReconciliationFaultBoundary.BeforeCommit, cancellation: false)))
            {
                await Assert.ThrowsAsync<IOException>(() =>
                    failed.RunAsync(DateTimeOffset.UtcNow, default).AsTask());
            }

            using (var restarted = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker))
            {
                await restarted.RunAsync(DateTimeOffset.UtcNow, default);
            }

            await using var verified = DashboardDbContext.Create(databasePath);
            Assert.False(await verified.Snapshots.AnyAsync(snapshot =>
                snapshot.Id == "000000000000000000000000000000fa"));
            Assert.Equal("000000000000000000000000000001f3",
                (await verified.MaintenanceCheckpoints.SingleAsync()).SnapshotCursor);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentReconciliationCallsAreSerializedAndAdvanceWholeBatches()
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-checkpoint-concurrent-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await SeedManagedSnapshotsAsync(databasePath, snapshotDirectory, 1001, missingIndex: 250);
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);

            await Task.WhenAll(
                maintenance.RunAsync(DateTimeOffset.UtcNow, default).AsTask(),
                maintenance.RunAsync(DateTimeOffset.UtcNow, default).AsTask());

            await using var verified = DashboardDbContext.Create(databasePath);
            Assert.False(await verified.Snapshots.AnyAsync(snapshot =>
                snapshot.Id == "000000000000000000000000000000fa"));
            Assert.Equal("000000000000000000000000000003e7",
                (await verified.MaintenanceCheckpoints.SingleAsync()).SnapshotCursor);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(SnapshotMoveFileState.SourceOnly)]
    [InlineData(SnapshotMoveFileState.TargetOnly)]
    [InlineData(SnapshotMoveFileState.SourceAndTarget)]
    [InlineData(SnapshotMoveFileState.Neither)]
    public async Task SnapshotMoveJournalRecoversEveryOwnedFileState(SnapshotMoveFileState fileState)
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-move-recovery-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            const string snapshotId = "0123456789abcdef0123456789abcdef";
            const string fileName = snapshotId + ".jpg";
            var targetRelative = SnapshotStorageLayout.ManagedRelativePath(fileName);
            var sourcePath = Path.Combine(snapshotDirectory, fileName);
            var targetPath = Path.Combine(snapshotDirectory, targetRelative);
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
                db.Snapshots.Add(new SnapshotRecord
                {
                    Id = snapshotId,
                    CameraId = "sample-camera-01",
                    CapturedAt = DateTimeOffset.UtcNow,
                    IsBaseline = false,
                    FileName = fileName,
                });
                await db.SaveChangesAsync();
            }
            if (fileState is SnapshotMoveFileState.SourceOnly or SnapshotMoveFileState.SourceAndTarget)
            {
                await File.WriteAllBytesAsync(sourcePath, [1]);
            }
            if (fileState is SnapshotMoveFileState.TargetOnly or SnapshotMoveFileState.SourceAndTarget)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                await File.WriteAllBytesAsync(targetPath, [1]);
            }
            await File.WriteAllTextAsync(
                Path.Combine(snapshotDirectory, ".snapshot-move.json"),
                JsonSerializer.Serialize(new
                {
                    SnapshotId = snapshotId,
                    SourceFileName = fileName,
                    TargetFileName = targetRelative,
                }));
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);

            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);

            await using var verified = DashboardDbContext.Create(databasePath);
            if (fileState is SnapshotMoveFileState.Neither)
            {
                Assert.Empty(await verified.Snapshots.ToArrayAsync());
                Assert.False(File.Exists(targetPath));
            }
            else
            {
                Assert.Equal(targetRelative, (await verified.Snapshots.SingleAsync()).FileName);
                Assert.True(File.Exists(targetPath));
            }
            Assert.False(File.Exists(sourcePath));
            Assert.False(File.Exists(Path.Combine(snapshotDirectory, ".snapshot-move.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ManagedMoveDirectorySyncFailureKeepsDatabaseOnDurablePrefixAndRestartRecovers()
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-move-sync-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        const string snapshotId = "0123456789abcdef0123456789abcdef";
        const string fileName = snapshotId + ".jpg";
        var targetRelative = SnapshotStorageLayout.ManagedRelativePath(fileName);
        Directory.CreateDirectory(root);
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
                db.Snapshots.Add(new SnapshotRecord
                {
                    Id = snapshotId,
                    CameraId = "sample-camera-01",
                    CapturedAt = DateTimeOffset.UtcNow,
                    FileName = fileName,
                });
                await db.SaveChangesAsync();
            }
            using (var seed = new SnapshotStorageOwnership(snapshotDirectory))
            {
                await seed.WriteNewFileAsync(seed.Resolve(fileName), new byte[] { 1 }, default);
            }
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using (var ownership = new SnapshotStorageOwnership(
                       snapshotDirectory, new FailingSnapshotDirectorySync($"move-source:{fileName}")))
            using (var failing = new SqliteBackendMaintenanceTask(databasePath, ownership, broker))
            {
                await Assert.ThrowsAsync<IOException>(() =>
                    failing.RunAsync(DateTimeOffset.UtcNow, default).AsTask());
            }

            await using (var durablePrefix = DashboardDbContext.Create(databasePath))
            {
                Assert.Equal(fileName, (await durablePrefix.Snapshots.SingleAsync()).FileName);
            }
            Assert.True(File.Exists(Path.Combine(snapshotDirectory, targetRelative)));
            Assert.True(File.Exists(Path.Combine(snapshotDirectory, ".snapshot-move.json")));

            using (var restarted = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker))
            {
                await restarted.RunAsync(DateTimeOffset.UtcNow, default);
            }
            await using var recovered = DashboardDbContext.Create(databasePath);
            Assert.Equal(targetRelative, (await recovered.Snapshots.SingleAsync()).FileName);
            Assert.False(File.Exists(Path.Combine(snapshotDirectory, ".snapshot-move.json")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredSnapshotJournalRecoveryLeavesNoFileMetadataOrArtifactAfterRestart(bool moveCompleted)
    {
        var state = await CreateJournalStateAsync(
            capturedAt: DateTimeOffset.UtcNow.AddDays(-8),
            moveCompleted,
            metadataUsesTarget: false);
        try
        {
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using (var first = new SqliteBackendMaintenanceTask(state.DatabasePath, state.Directory, broker))
            {
                await first.RunAsync(DateTimeOffset.UtcNow, default);
            }
            using (var restarted = new SqliteBackendMaintenanceTask(state.DatabasePath, state.Directory, broker))
            {
                await restarted.RunAsync(DateTimeOffset.UtcNow, default);
            }

            await using var verified = DashboardDbContext.Create(state.DatabasePath);
            Assert.Empty(await verified.Snapshots.ToArrayAsync());
            Assert.False(File.Exists(state.SourcePath));
            Assert.False(File.Exists(state.TargetPath));
            Assert.False(File.Exists(state.JournalPath));
        }
        finally
        {
            Directory.Delete(state.Root, recursive: true);
        }
    }

    [Fact]
    public async Task AmbiguousPersistedMoveIsIdempotentAcrossRepeatedMaintenance()
    {
        var state = await CreateJournalStateAsync(
            capturedAt: DateTimeOffset.UtcNow,
            moveCompleted: true,
            metadataUsesTarget: true);
        try
        {
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(state.DatabasePath, state.Directory, broker);

            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);
            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);

            await using var verified = DashboardDbContext.Create(state.DatabasePath);
            Assert.Equal(state.TargetRelative, (await verified.Snapshots.SingleAsync()).FileName);
            Assert.True(File.Exists(state.TargetPath));
            Assert.False(File.Exists(state.SourcePath));
            Assert.False(File.Exists(state.JournalPath));
        }
        finally
        {
            Directory.Delete(state.Root, recursive: true);
        }
    }

    [Fact]
    public async Task MissingRecordJournalDeletesOnlyItsValidatedManagedTargetWithoutShardTraversal()
    {
        var state = await CreateJournalStateAsync(
            capturedAt: DateTimeOffset.UtcNow,
            moveCompleted: true,
            metadataUsesTarget: false,
            createMetadata: false);
        try
        {
            var decoyDirectory = Path.Combine(state.Directory, ".managed", "decoys");
            Directory.CreateDirectory(decoyDirectory);
            for (var index = 0; index < 600; index++)
            {
                await File.WriteAllBytesAsync(Path.Combine(decoyDirectory, $"decoy-{index:D4}.jpg"), [1]);
            }
            var discovery = new InstrumentedSnapshotFileDiscovery();
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(
                state.DatabasePath, state.Directory, broker, fileDiscovery: discovery);

            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);

            Assert.False(File.Exists(state.TargetPath));
            Assert.False(File.Exists(state.JournalPath));
            Assert.Equal(600, Directory.EnumerateFiles(decoyDirectory).Count());
            Assert.Equal(0, Assert.Single(discovery.InspectedPerPass));
        }
        finally
        {
            Directory.Delete(state.Root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidMoveJournalTargetFailsWithoutDeletingOutsideTheSnapshotRoot(bool rootedTarget)
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-invalid-move-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        var outsidePath = Path.Combine(root, "outside.jpg");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
            }
            const string snapshotId = "0123456789abcdef0123456789abcdef";
            const string fileName = snapshotId + ".jpg";
            await File.WriteAllBytesAsync(outsidePath, [1]);
            var invalidTarget = rootedTarget ? outsidePath : "../outside.jpg";
            var journalPath = Path.Combine(snapshotDirectory, ".snapshot-move.json");
            await File.WriteAllTextAsync(journalPath, JsonSerializer.Serialize(new
            {
                SnapshotId = snapshotId,
                SourceFileName = fileName,
                TargetFileName = invalidTarget,
            }));
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
            {
                using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);
                await maintenance.RunAsync(DateTimeOffset.UtcNow, default);
            });

            Assert.True(File.Exists(outsidePath));
            Assert.True(File.Exists(journalPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SymlinkedManagedShardFailsClosedWithoutExternalDeletion()
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-symlink-move-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        var outsideDirectory = Path.Combine(root, "outside");
        const string snapshotId = "0123456789abcdef0123456789abcdef";
        const string fileName = snapshotId + ".jpg";
        var targetRelative = SnapshotStorageLayout.ManagedRelativePath(fileName);
        var targetPath = Path.Combine(snapshotDirectory, targetRelative);
        var shardPath = Path.GetDirectoryName(targetPath)!;
        var outsidePath = Path.Combine(outsideDirectory, fileName);
        var journalPath = Path.Combine(snapshotDirectory, ".snapshot-move.json");
        Directory.CreateDirectory(Path.Combine(snapshotDirectory, ".managed"));
        Directory.CreateDirectory(outsideDirectory);
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
            }
            Directory.CreateSymbolicLink(shardPath, outsideDirectory);
            await File.WriteAllBytesAsync(outsidePath, [1]);
            await File.WriteAllTextAsync(journalPath, JsonSerializer.Serialize(new
            {
                SnapshotId = snapshotId,
                SourceFileName = fileName,
                TargetFileName = targetRelative,
            }));
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                maintenance.RunAsync(DateTimeOffset.UtcNow, default).AsTask());

            Assert.True(File.Exists(outsidePath));
            Assert.True(File.Exists(journalPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(SnapshotLinkLocation.Parent)]
    [InlineData(SnapshotLinkLocation.Root)]
    [InlineData(SnapshotLinkLocation.ManagedDirectory)]
    [InlineData(SnapshotLinkLocation.ShardDirectory)]
    [InlineData(SnapshotLinkLocation.SourceFile)]
    [InlineData(SnapshotLinkLocation.TargetFile)]
    [InlineData(SnapshotLinkLocation.JournalFile)]
    [InlineData(SnapshotLinkLocation.BrokenJournalFile)]
    public async Task LinkedSnapshotRecoveryPathFailsClosedAndRetainsEvidence(SnapshotLinkLocation location)
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-linked-path-{Guid.NewGuid():N}");
        var databasePath = Path.Combine(root, "dashboard.db");
        var outsideDirectory = Path.Combine(root, "outside");
        const string snapshotId = "0123456789abcdef0123456789abcdef";
        const string fileName = snapshotId + ".jpg";
        var targetRelative = SnapshotStorageLayout.ManagedRelativePath(fileName);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outsideDirectory);

        string snapshotDirectory;
        if (location is SnapshotLinkLocation.Parent)
        {
            var actualParent = Path.Combine(outsideDirectory, "actual-parent");
            Directory.CreateDirectory(Path.Combine(actualParent, "snapshots"));
            var linkedParent = Path.Combine(root, "linked-parent");
            Directory.CreateSymbolicLink(linkedParent, actualParent);
            snapshotDirectory = Path.Combine(linkedParent, "snapshots");
        }
        else if (location is SnapshotLinkLocation.Root)
        {
            var actualRoot = Path.Combine(outsideDirectory, "actual-root");
            Directory.CreateDirectory(actualRoot);
            snapshotDirectory = Path.Combine(root, "snapshots");
            Directory.CreateSymbolicLink(snapshotDirectory, actualRoot);
        }
        else
        {
            snapshotDirectory = Path.Combine(root, "snapshots");
            Directory.CreateDirectory(snapshotDirectory);
        }

        var sourcePath = Path.Combine(snapshotDirectory, fileName);
        var targetPath = Path.Combine(snapshotDirectory, targetRelative);
        var journalPath = Path.Combine(snapshotDirectory, ".snapshot-move.json");
        var outsidePath = Path.Combine(outsideDirectory, "owned-outside.jpg");
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
            }

            switch (location)
            {
                case SnapshotLinkLocation.Parent:
                case SnapshotLinkLocation.Root:
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    outsidePath = targetPath;
                    await File.WriteAllBytesAsync(outsidePath, [1]);
                    break;
                case SnapshotLinkLocation.ManagedDirectory:
                    Directory.CreateSymbolicLink(
                        Path.Combine(snapshotDirectory, ".managed"), outsideDirectory);
                    outsidePath = Path.Combine(outsideDirectory, Path.GetFileName(Path.GetDirectoryName(targetPath)!), fileName);
                    Directory.CreateDirectory(Path.GetDirectoryName(outsidePath)!);
                    await File.WriteAllBytesAsync(outsidePath, [1]);
                    break;
                case SnapshotLinkLocation.ShardDirectory:
                    Directory.CreateDirectory(Path.Combine(snapshotDirectory, ".managed"));
                    Directory.CreateSymbolicLink(Path.GetDirectoryName(targetPath)!, outsideDirectory);
                    outsidePath = Path.Combine(outsideDirectory, fileName);
                    await File.WriteAllBytesAsync(outsidePath, [1]);
                    break;
                case SnapshotLinkLocation.SourceFile:
                    await File.WriteAllBytesAsync(outsidePath, [1]);
                    File.CreateSymbolicLink(sourcePath, outsidePath);
                    break;
                case SnapshotLinkLocation.TargetFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    await File.WriteAllBytesAsync(outsidePath, [1]);
                    File.CreateSymbolicLink(targetPath, outsidePath);
                    break;
                case SnapshotLinkLocation.JournalFile:
                    outsidePath = Path.Combine(outsideDirectory, ".snapshot-move.json");
                    await WriteMoveJournalAsync(outsidePath, snapshotId, fileName, targetRelative);
                    File.CreateSymbolicLink(journalPath, outsidePath);
                    break;
                case SnapshotLinkLocation.BrokenJournalFile:
                    outsidePath = Path.Combine(outsideDirectory, "missing-journal.json");
                    File.CreateSymbolicLink(journalPath, outsidePath);
                    break;
            }

            if (location is not SnapshotLinkLocation.JournalFile and not SnapshotLinkLocation.BrokenJournalFile)
            {
                await WriteMoveJournalAsync(journalPath, snapshotId, fileName, targetRelative);
            }
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
            {
                using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);
                await maintenance.RunAsync(DateTimeOffset.UtcNow, default);
            });

            if (location is not SnapshotLinkLocation.BrokenJournalFile)
            {
                Assert.True(File.Exists(outsidePath));
            }
            if (location is SnapshotLinkLocation.JournalFile or SnapshotLinkLocation.BrokenJournalFile)
            {
                Assert.NotNull(new FileInfo(journalPath).LinkTarget);
            }
            else
            {
                Assert.True(File.Exists(journalPath));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LinkedMaintenanceCursorTempFileFailsClosedWithoutOutsideOverwrite()
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-linked-cursor-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        var outsideDirectory = Path.Combine(root, "outside");
        var outsidePath = Path.Combine(outsideDirectory, "cursor.json");
        var cursorTempPath = Path.Combine(snapshotDirectory, ".reconciliation-cursor.json.tmp");
        Directory.CreateDirectory(snapshotDirectory);
        Directory.CreateDirectory(outsideDirectory);
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
            }
            await File.WriteAllTextAsync(outsidePath, "do-not-overwrite");
            File.CreateSymbolicLink(cursorTempPath, outsidePath);
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);

            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);

            Assert.Equal("do-not-overwrite", await File.ReadAllTextAsync(outsidePath));
            Assert.NotNull(new FileInfo(cursorTempPath).LinkTarget);
            await using var verified = DashboardDbContext.Create(databasePath);
            Assert.Null((await verified.MaintenanceCheckpoints.SingleAsync()).SnapshotCursor);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingCursorTempFileFailsClosedWithoutOverwrite(bool hardLink)
    {
        if (hardLink && !OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"camera-cursor-temp-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        var outsidePath = Path.Combine(root, "outside-cursor.json");
        var cursorTempPath = Path.Combine(snapshotDirectory, ".reconciliation-cursor.json.tmp");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
            }
            await File.WriteAllTextAsync(outsidePath, "outside-byte-identity");
            if (hardLink)
            {
                CreateHardLink(outsidePath, cursorTempPath);
            }
            else
            {
                await File.WriteAllTextAsync(cursorTempPath, "owned-interrupted-temp");
            }
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);

            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);

            Assert.Equal("outside-byte-identity", await File.ReadAllTextAsync(outsidePath));
            Assert.True(File.Exists(cursorTempPath));
            await using var verified = DashboardDbContext.Create(databasePath);
            Assert.Null((await verified.MaintenanceCheckpoints.SingleAsync()).SnapshotCursor);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"SnapshotId\":\"ffffffffffffffffffffffffffffffff\"}")]
    [InlineData("malformed-cursor-evidence")]
    public async Task RetiredCursorEvidenceCannotInfluenceSqliteCheckpoint(string evidence)
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-retired-cursor-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        var cursorPath = Path.Combine(snapshotDirectory, ".reconciliation-cursor.json");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
            }
            await File.WriteAllTextAsync(cursorPath, evidence);
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);

            await maintenance.RunAsync(DateTimeOffset.UtcNow, default);

            Assert.Equal(evidence, await File.ReadAllTextAsync(cursorPath));
            await using var verified = DashboardDbContext.Create(databasePath);
            Assert.Null((await verified.MaintenanceCheckpoints.SingleAsync()).SnapshotCursor);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingMoveJournalTempFileFailsClosedWithoutOverwrite(bool hardLink)
    {
        if (hardLink && !OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"camera-journal-temp-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        var outsidePath = Path.Combine(root, "outside-journal.json");
        var journalTempPath = Path.Combine(snapshotDirectory, ".snapshot-move.json.tmp");
        const string snapshotId = "0123456789abcdef0123456789abcdef";
        const string fileName = snapshotId + ".jpg";
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
                db.Snapshots.Add(new SnapshotRecord
                {
                    Id = snapshotId,
                    CameraId = "sample-camera-01",
                    CapturedAt = DateTimeOffset.UtcNow,
                    FileName = fileName,
                });
                await db.SaveChangesAsync();
            }
            await File.WriteAllBytesAsync(Path.Combine(snapshotDirectory, fileName), [1]);
            await File.WriteAllTextAsync(outsidePath, "outside-byte-identity");
            if (hardLink)
            {
                CreateHardLink(outsidePath, journalTempPath);
            }
            else
            {
                await File.WriteAllTextAsync(journalTempPath, "owned-interrupted-temp");
            }
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                maintenance.RunAsync(DateTimeOffset.UtcNow, default).AsTask());

            Assert.Equal("outside-byte-identity", await File.ReadAllTextAsync(outsidePath));
            Assert.True(File.Exists(journalTempPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ProductionSnapshotStorePersistsAcrossComposedHostRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-host-snapshots-{Guid.NewGuid():N}");
        try
        {
            string mediaId;
            await using (var first = new DashboardFactory(dataDirectory: root))
            {
                _ = first.CreateClient();
                var store = first.Services.GetRequiredService<OpaqueSnapshotStore>();
                mediaId = (await store.SaveAsync("sample-camera-01", new byte[] { 4, 5, 6 })).MediaId;
            }

            await using (var restarted = new DashboardFactory(dataDirectory: root))
            {
                _ = restarted.CreateClient();
                var store = restarted.Services.GetRequiredService<OpaqueSnapshotStore>();
                Assert.Equal([4, 5, 6], await store.ReadAsync(mediaId));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(InvalidSnapshotMoveJournals))]
    public async Task MalformedSnapshotMoveJournalFailsClosedBeforeMutation(
        string snapshotId,
        string sourceFileName,
        string targetFileName)
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-malformed-journal-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        var journalPath = Path.Combine(snapshotDirectory, ".snapshot-move.json");
        Directory.CreateDirectory(snapshotDirectory);
        try
        {
            await using (var db = DashboardDbContext.Create(databasePath))
            {
                await db.Database.MigrateAsync();
            }
            await WriteMoveJournalAsync(journalPath, snapshotId, sourceFileName, targetFileName);
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(databasePath, snapshotDirectory, broker);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                maintenance.RunAsync(DateTimeOffset.UtcNow, default).AsTask());

            Assert.True(File.Exists(journalPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MoveJournalCannotClaimMismatchedDurableRecord()
    {
        var state = await CreateJournalStateAsync(
            capturedAt: DateTimeOffset.UtcNow,
            moveCompleted: true,
            metadataUsesTarget: false);
        try
        {
            await using (var db = DashboardDbContext.Create(state.DatabasePath))
            {
                var record = await db.Snapshots.SingleAsync();
                record.FileName = "fedcba9876543210fedcba9876543210.jpg";
                await db.SaveChangesAsync();
            }
            var broker = new BoundedMediaSessionBroker(["sample-camera-01"], 1, TimeProvider.System);
            using var maintenance = new SqliteBackendMaintenanceTask(state.DatabasePath, state.Directory, broker);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                maintenance.RunAsync(DateTimeOffset.UtcNow, default).AsTask());

            Assert.True(File.Exists(state.TargetPath));
            Assert.True(File.Exists(state.JournalPath));
        }
        finally
        {
            Directory.Delete(state.Root, recursive: true);
        }
    }

    [Theory]
    [InlineData("valid-user")]
    [InlineData("valid-admin")]
    public async Task BrowserPrincipalsCannotInjectHomeAssistantEvents(string session)
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient();
        AddAuth(client, session, csrf: "proof");

        using var response = await client.PostAsJsonAsync("/api/v1/integrations/home-assistant/events", new
        {
            entityId = "binary_sensor.sample_camera_01_person",
            active = true,
            occurredAt = DateTimeOffset.UtcNow,
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task HomeAssistantIngestionBoundsRateAndTimestampSkew()
    {
        await using var factory = new DashboardFactory();
        _ = factory.CreateClient();
        var liveState = factory.Services.GetRequiredService<LiveStateService>();

        Assert.Equal(HomeAssistantIngestionResult.TimestampRejected,
            await liveState.IngestFromHomeAssistantAsync(
                "binary_sensor.sample_camera_01_person", true, DateTimeOffset.UtcNow.AddMinutes(-6), default));
        for (var index = 0; index < 120; index++)
        {
            Assert.Equal(HomeAssistantIngestionResult.Accepted,
                await liveState.IngestFromHomeAssistantAsync(
                    "binary_sensor.sample_camera_01_person", true, DateTimeOffset.UtcNow, default));
        }
        Assert.Equal(HomeAssistantIngestionResult.RateLimited,
            await liveState.IngestFromHomeAssistantAsync(
                "binary_sensor.sample_camera_01_person", true, DateTimeOffset.UtcNow, default));
    }

    [Fact]
    public async Task LiveStateRequiresFullStateForAheadGapAndRetainedHistoryAndIsConcurrencySafe()
    {
        await using var factory = new DashboardFactory();
        _ = factory.CreateClient();
        var liveState = factory.Services.GetRequiredService<LiveStateService>();

        Assert.True((await liveState.ResyncAsync(1, default)).FullStateRequired);
        for (var sequence = 1; sequence <= 520; sequence++)
        {
            Assert.Equal(SequenceResult.Accepted, await liveState.IngestNormalizedAsync(
                new(sequence, "sample-camera-01", SecurityActivity.Person, DateTimeOffset.UtcNow), default));
        }
        Assert.True((await liveState.ResyncAsync(1, default)).FullStateRequired);
        Assert.False((await liveState.ResyncAsync(8, default)).FullStateRequired);

        var gapFactory = new DashboardFactory();
        _ = gapFactory.CreateClient();
        var gapState = gapFactory.Services.GetRequiredService<LiveStateService>();
        Assert.Equal(SequenceResult.Gap, await gapState.IngestNormalizedAsync(
            new(2, "sample-camera-01", SecurityActivity.Person, DateTimeOffset.UtcNow), default));
        Assert.True((await gapState.ResyncAsync(0, default)).FullStateRequired);

        var reads = Enumerable.Range(0, 50).Select(index => liveState.ResyncAsync(index, default).AsTask());
        var writes = Enumerable.Range(521, 50).Select(sequence => liveState.IngestNormalizedAsync(
            new(sequence, "sample-camera-01", SecurityActivity.Person, DateTimeOffset.UtcNow), default).AsTask());
        await Task.WhenAll(reads.Concat<Task>(writes));
    }

    [Theory]
    [InlineData(IncidentSaveFailure.IOException)]
    [InlineData(IncidentSaveFailure.Cancellation)]
    public async Task LiveStateCommitsOnlyTheDurablePrefixAndReplayIsExactlyOnce(
        IncidentSaveFailure failure)
    {
        var incidentStore = new BoundaryFailingIncidentStore(failure);
        await using var factory = new DashboardFactory(incidentStore: incidentStore);
        _ = factory.CreateClient();
        var liveState = factory.Services.GetRequiredService<LiveStateService>();
        var first = new NormalizedCameraEvent(
            1, "sample-camera-01", SecurityActivity.Person, DateTimeOffset.UtcNow);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            liveState.IngestNormalizedAsync(first, default).AsTask());

        Assert.Equal(0, (await liveState.BootstrapAsync(default)).Sequence);
        var afterFailure = await liveState.ResyncAsync(0, default);
        Assert.Equal(0, afterFailure.Sequence);
        Assert.Empty(afterFailure.Events);
        Assert.Empty(await incidentStore.QueryAsync(
            new IncidentQuery(DateTimeOffset.UtcNow, 0, 10)));

        Assert.Equal(SequenceResult.Accepted,
            await liveState.IngestNormalizedAsync(first, default));
        Assert.Equal(SequenceResult.Duplicate,
            await liveState.IngestNormalizedAsync(first, default));
        Assert.Equal(SequenceResult.Accepted, await liveState.IngestNormalizedAsync(
            new NormalizedCameraEvent(
                2, "sample-camera-05", SecurityActivity.Vehicle, first.OccurredAt.AddSeconds(30)), default));
        var durable = Assert.Single(await incidentStore.QueryAsync(
            new IncidentQuery(DateTimeOffset.UtcNow, 0, 10)));
        Assert.Equal(2, durable.Events.Count);
        Assert.Equal(["sample-camera-01", "sample-camera-05"], durable.CameraIds);
        Assert.Equal(SecurityActivity.Person, durable.HighestPriority);
        Assert.Equal(2, (await liveState.BootstrapAsync(default)).Sequence);
    }

    [Fact]
    public async Task HomeAssistantRetryReusesTheUncommittedSequenceAfterPersistenceFailure()
    {
        var incidentStore = new BoundaryFailingIncidentStore(IncidentSaveFailure.IOException);
        await using var factory = new DashboardFactory(incidentStore: incidentStore);
        _ = factory.CreateClient();
        var liveState = factory.Services.GetRequiredService<LiveStateService>();
        var occurredAt = DateTimeOffset.UtcNow;

        await Assert.ThrowsAsync<IOException>(() => liveState.IngestFromHomeAssistantAsync(
            "binary_sensor.sample_camera_01_person", true, occurredAt, default).AsTask());
        Assert.Equal(0, (await liveState.BootstrapAsync(default)).Sequence);

        Assert.Equal(HomeAssistantIngestionResult.Accepted,
            await liveState.IngestFromHomeAssistantAsync(
                "binary_sensor.sample_camera_01_person", true, occurredAt, default));
        Assert.Equal(1, (await liveState.BootstrapAsync(default)).Sequence);
        Assert.Single(Assert.Single(await incidentStore.QueryAsync(
            new IncidentQuery(DateTimeOffset.UtcNow, 0, 10))).Events);
    }

    [Fact]
    public async Task LiveStateReconcilesCommitThenThrowWithoutDuplicateActivity()
    {
        var incidentStore = new CommitThenThrowIncidentStore();
        await using var factory = new DashboardFactory(incidentStore: incidentStore);
        _ = factory.CreateClient();
        var liveState = factory.Services.GetRequiredService<LiveStateService>();
        var normalized = new NormalizedCameraEvent(
            1, "sample-camera-01", SecurityActivity.Person, DateTimeOffset.UtcNow);

        Assert.Equal(SequenceResult.Accepted,
            await liveState.IngestNormalizedAsync(normalized, default));
        Assert.Equal(SequenceResult.Duplicate,
            await liveState.IngestNormalizedAsync(normalized, default));
        var durable = Assert.Single(await incidentStore.QueryAsync(
            new IncidentQuery(DateTimeOffset.UtcNow, 0, 10)));
        Assert.Single(durable.Events);
        Assert.Equal(1, (await liveState.BootstrapAsync(default)).Sequence);
    }

    [Fact]
    public async Task RestartExposesOnlyTheDurableIncidentPrefix()
    {
        var root = Path.Combine(Path.GetTempPath(), $"csd-live-prefix-{Guid.NewGuid():N}");
        try
        {
            var databasePath = Path.Combine(root, "dashboard.db");
            var failSecond = new FailNthIncidentStore(new SqliteIncidentReadStore(databasePath), 2);
            await using (var first = new DashboardFactory(
                dataDirectory: root, incidentStore: failSecond))
            {
                _ = first.CreateClient();
                var live = first.Services.GetRequiredService<LiveStateService>();
                var occurredAt = DateTimeOffset.UtcNow;
                Assert.Equal(SequenceResult.Accepted, await live.IngestNormalizedAsync(
                    new(1, "sample-camera-01", SecurityActivity.Person, occurredAt), default));
                await Assert.ThrowsAsync<IOException>(() => live.IngestNormalizedAsync(
                    new(2, "sample-camera-05", SecurityActivity.Vehicle, occurredAt.AddSeconds(30)), default).AsTask());
                Assert.Equal(1, (await live.BootstrapAsync(default)).Sequence);
            }

            await using var restarted = new DashboardFactory(dataDirectory: root);
            _ = restarted.CreateClient();
            var restartedLive = restarted.Services.GetRequiredService<LiveStateService>();
            Assert.Equal(0, (await restartedLive.BootstrapAsync(default)).Sequence);
            Assert.True((await restartedLive.ResyncAsync(1, default)).FullStateRequired);
            var durable = Assert.Single(await restarted.Services.GetRequiredService<IIncidentReadStore>()
                .QueryAsync(new IncidentQuery(DateTimeOffset.UtcNow, 0, 10)));
            Assert.Single(durable.Events);
            Assert.Equal("sample-camera-01", durable.Events[0].CameraId);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AllowlistedMediaAdapterFallsBackAndRestartsRingOnlyOnce()
    {
        var transport = new FallbackMediaTransport();
        using var adapter = new AllowlistedMediaSourceAdapter(transport, TimeProvider.System);

        Assert.Equal(MediaDeliveryKind.Hls, (await adapter.FetchAsync("sample-camera-01", default))?.Delivery);
        Assert.Equal(MediaDeliveryKind.Snapshot, (await adapter.FetchAsync("sample-camera-05", default))?.Delivery);
        Assert.Equal(MediaDeliveryKind.LowLatency, (await adapter.FetchAsync("sample-camera-02", default))?.Delivery);
        Assert.Equal(1, transport.RestartCount);
        Assert.Null(await adapter.FetchAsync("arbitrary-target", default));
    }

    [Theory]
    [MemberData(nameof(CanonicalCameras))]
    public async Task CanonicalProviderOwnsRingRestartLifecycle(string cameraId, CameraProvider provider)
    {
        var transport = new CanonicalLifecycleTransport();
        using var adapter = new AllowlistedMediaSourceAdapter(transport, TimeProvider.System);

        var first = await adapter.FetchAsync(cameraId, default);
        var second = await adapter.FetchAsync(cameraId, default);

        if (provider is CameraProvider.Ring)
        {
            Assert.NotNull(first);
            Assert.Null(second);
            Assert.Equal(1, transport.Restarts.GetValueOrDefault(cameraId));
        }
        else
        {
            Assert.Null(first);
            Assert.Null(second);
            Assert.False(transport.Restarts.ContainsKey(cameraId));
        }
    }

    [Fact]
    public async Task DurableConfigurationAndAuditSurviveComposedHostRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), $"csd-restart-{Guid.NewGuid():N}");
        try
        {
            await using (var first = new DashboardFactory(
                dataDirectory: root, syntheticAlarmOnly: true))
            using (var client = first.CreateClient())
            {
                AddAuth(client, "valid-admin", csrf: "proof");
                client.DefaultRequestHeaders.UserAgent.ParseAdd("synthetic-client/1.0");
                using var update = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
                {
                    Content = JsonContent.Create(new
                    {
                        enabledCameras = SampleCamera01,
                        enabledSirens = SyntheticSirens,
                    }),
                };
                update.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
                Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(update)).StatusCode);
                var intentResponse = await client.PostAsync("/api/v1/alarm/intents", null);
                var intentId = (await intentResponse.Content.ReadFromJsonAsync<JsonElement>())
                    .GetProperty("intentId").GetGuid();
                Assert.Equal(HttpStatusCode.OK,
                    (await client.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId })).StatusCode);
                Assert.Equal(HomeAssistantIngestionResult.Accepted,
                    await first.Services.GetRequiredService<LiveStateService>().IngestFromHomeAssistantAsync(
                        "binary_sensor.sample_camera_01_person", true, DateTimeOffset.UtcNow, default));
                Assert.Equal(HttpStatusCode.OK,
                    (await client.PostAsJsonAsync("/api/v1/push/subscriptions", new
                    {
                        installationName = "restart-proof",
                        endpoint = "https://push.example.test/opaque-restart-proof",
                    })).StatusCode);
            }

            await using var second = new DashboardFactory(
                dataDirectory: root, syntheticAlarmOnly: true);
            using var restartedClient = second.CreateClient();
            AddAuth(restartedClient, "valid-admin");
            var configuration = await restartedClient.GetFromJsonAsync<JsonElement>("/api/v1/configuration");
            Assert.Equal(1, configuration.GetProperty("revision").GetInt64());
            var audit = await restartedClient.GetFromJsonAsync<JsonElement>("/api/v1/audit");
            var configurationAudit = Assert.Single(
                audit.GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("action").GetString() == "configuration-update");
            Assert.Equal("admin-1", configurationAudit.GetProperty("actorId").GetString());
            Assert.Equal("ingress", configurationAudit.GetProperty("ingress").GetString());
            Assert.True(!configurationAudit.TryGetProperty("cloudflareIdentity", out var cloudflareIdentity) ||
                        cloudflareIdentity.ValueKind is JsonValueKind.Null);
            Assert.Equal(Supervisor.Peer, configurationAudit.GetProperty("observedSourceAddress").GetString());
            Assert.Equal("synthetic-client/1.0",
                configurationAudit.GetProperty("clientDescription").GetString());
            var incidents = await restartedClient.GetFromJsonAsync<JsonElement>(
                "/api/v1/incidents?page=0&pageSize=10&cameraId=sample-camera-01");
            Assert.Single(incidents.GetProperty("items").EnumerateArray());
            var push = await second.Services
                .GetRequiredService<SqlitePushSubscriptionStore>()
                .ListAsync("admin-1", true);
            var subscription = Assert.Single(push);
            Assert.Equal("restart-proof", subscription.InstallationName);
            Assert.NotEmpty(subscription.EndpointFingerprint);
            var restartedResync = await restartedClient.GetFromJsonAsync<JsonElement>(
                "/api/v1/state/resync?afterSequence=1");
            Assert.True(restartedResync.GetProperty("fullStateRequired").GetBoolean());
            var recoveryCommands = second.Services.GetRequiredService<SyntheticAlarmPort>().Commands;
            Assert.Equal(SyntheticSirens, recoveryCommands.Where(command => !command.Enabled)
                .Select(command => command.SirenId).ToArray());
            await using var db = CameraSecurityDashboard.Infrastructure.Persistence.DashboardDbContext.Create(
                Path.Combine(root, "dashboard.db"));
            var safetyGap = Assert.Single(await db.SafetyAuditGaps.ToArrayAsync());
            Assert.Equal("system-recovery", safetyGap.RecoveryActorId);
            Assert.Null(safetyGap.OriginalActorId);
            Assert.Null(safetyGap.OriginalIngress);
            Assert.False(safetyGap.ClaimsOriginalDelivery);
            Assert.Contains(await db.AlarmCommands.ToArrayAsync(), command => !command.Enabled);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FailingAuditPreventsConfigurationMediaAndPushMutation()
    {
        await using var factory = new DashboardFactory(failingAudit: true);
        using var client = factory.CreateClient();
        AddAuth(client, "valid-admin", csrf: "proof");
        using var update = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new { enabledCameras = SampleCamera01, enabledSirens = Array.Empty<string>() }),
        };
        update.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(update)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await client.PostAsJsonAsync("/api/v1/media/sessions", new { cameraId = "sample-camera-01" })).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await client.PostAsJsonAsync("/api/v1/push/subscriptions", new
            {
                installationName = "test",
                endpoint = "https://push.example.test/opaque",
            })).StatusCode);
        Assert.Equal(0, (await factory.Services.GetRequiredService<IDashboardConfigurationStore>().ReadAsync()).Revision);
        Assert.Equal(0, factory.Services.GetRequiredService<BoundedMediaSessionBroker>().ActiveCount);
        Assert.Empty(await factory.Services.GetRequiredService<CameraSecurityDashboard.Infrastructure.Persistence.SqlitePushSubscriptionStore>()
            .ListAsync("admin-1", true));
    }

    [Fact]
    public async Task GlobalConfigurationRequiresAdministratorAndCurrentRevision()
    {
        await using var factory = new DashboardFactory();
        using var ordinary = factory.CreateClient();
        AddAuth(ordinary, "valid-user", csrf: "proof");
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.GetAsync("/api/v1/configuration")).StatusCode);

        using var admin = factory.CreateClient();
        AddAuth(admin, "valid-admin", csrf: "proof");
        var configuration = new
        {
            enabledCameras = new[] { "sample-camera-01", "sample-camera-05" },
            enabledSirens = new[] { "sample-camera-04", "sample-camera-08" },
        };
        using var firstRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(configuration),
        };
        firstRequest.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(firstRequest)).StatusCode);

        using var staleRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(configuration),
        };
        staleRequest.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        Assert.Equal(HttpStatusCode.Conflict, (await admin.SendAsync(staleRequest)).StatusCode);
    }

    [Fact]
    public async Task GlobalConfigurationPutRejectsInventoryCarryingPayloadsInThisRelease()
    {
        await using var factory = new DashboardFactory();
        using var admin = factory.CreateClient();
        AddAuth(admin, "valid-admin", csrf: "proof");

        // R1 pass 1 owns the inventory document at the in-process store seam only; the admin HTTP surface stays
        // enable-lists until a later slice activates the editor, so an inventory payload is an explicit refusal.
        string[] carryingCameras = ["sample-camera-01"];
        using var carrying = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new
            {
                enabledCameras = carryingCameras,
                enabledSirens = Array.Empty<string>(),
                schemaVersion = 2,
                cameraInventory = new
                {
                    cameras = new[] { new { id = "sample-camera-01", displayName = "Sample Camera 01", displayOrder = 0, enabled = true } },
                },
            }),
        };
        carrying.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        using var carryingResponse = await admin.SendAsync(carrying);
        Assert.Equal(HttpStatusCode.BadRequest, carryingResponse.StatusCode);
        Assert.Contains("camera-inventory", await carryingResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // A structurally incoherent document (an inventory with no schema version) is a client error, never a 500.
        using var incoherent = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new
            {
                enabledCameras = Array.Empty<string>(),
                enabledSirens = Array.Empty<string>(),
                cameraInventory = new { cameras = Array.Empty<object>() },
            }),
        };
        incoherent.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(incoherent)).StatusCode);

        var store = factory.Services.GetRequiredService<IDashboardConfigurationStore>();
        Assert.Equal(0, (await store.ReadAsync()).Revision);
    }

    [Fact]
    public async Task GlobalConfigurationResponsesKeepTheLegacyShapeWhileNoInventoryExists()
    {
        await using var factory = new DashboardFactory();
        using var admin = factory.CreateClient();
        AddAuth(admin, "valid-admin", csrf: "proof");

        string[] legacyCameras = ["sample-camera-01", "sample-camera-05"];
        string[] legacySirens = ["sample-camera-04", "sample-camera-08"];
        using var legacyUpdate = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new
            {
                enabledCameras = legacyCameras,
                enabledSirens = legacySirens,
            }),
        };
        legacyUpdate.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        using var updateResponse = await admin.SendAsync(legacyUpdate);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updateBody = await updateResponse.Content.ReadAsStringAsync();

        using var read = await admin.GetAsync("/api/v1/configuration");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var readBody = await read.Content.ReadAsStringAsync();

        foreach (var body in new[] { updateBody, readBody })
        {
            Assert.Contains("enabledCameras", body, StringComparison.Ordinal);
            Assert.DoesNotContain("cameraInventory", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("schemaVersion", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("monitoringMode", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("carriesInventoryExtensions", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task PushEnrollmentResponseIsBoundedOwnedAndDoesNotExposeEndpoint()
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user", csrf: "proof");
        const string endpoint = "https://push.example.test/private/subscription-token";

        using var response = await client.PostAsJsonAsync("/api/v1/push/subscriptions", new
        {
            installationName = "Sample Display",
            endpoint,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(endpoint, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task VersionedReadModelsAndAdminProjectionsAreBoundedAndRedacted()
    {
        await using var factory = new DashboardFactory();
        using var ordinary = factory.CreateClient();
        AddAuth(ordinary, "valid-user");

        var bootstrap = await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap");
        Assert.Equal(8, bootstrap.GetProperty("cameras").GetArrayLength());
        Assert.True(bootstrap.TryGetProperty("configurationRevision", out _));
        Assert.True(bootstrap.TryGetProperty("alarm", out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.GetAsync("/api/v1/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.GetAsync("/api/v1/diagnostics")).StatusCode);

        using var admin = factory.CreateClient();
        AddAuth(admin, "valid-admin");
        using var audit = await admin.GetAsync("/api/v1/audit");
        using var diagnostics = await admin.GetAsync("/api/v1/diagnostics");
        Assert.Equal(HttpStatusCode.OK, audit.StatusCode);
        Assert.Equal(HttpStatusCode.OK, diagnostics.StatusCode);
        var payload = await diagnostics.Content.ReadAsStringAsync();
        Assert.DoesNotContain("token", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", payload, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IncidentApiIsPagedFilterableAndReturnsOpaqueIdentifiers()
    {
        await using var factory = new DashboardFactory();
        var now = DateTimeOffset.UtcNow;
        var aggregate = IncidentAggregate.Start(Guid.NewGuid(), "sample-camera-01", SecurityActivity.Person, now.AddMinutes(-1));
        Assert.True(aggregate.TryAdd("sample-camera-05", SecurityActivity.Vehicle, now));
        await factory.Services.GetRequiredService<IIncidentReadStore>()
            .SaveAsync(IncidentProjection.FromAggregate(aggregate));
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user");

        var response = await client.GetFromJsonAsync<JsonElement>(
            "/api/v1/incidents?page=0&pageSize=10&cameraId=sample-camera-05&activity=Vehicle");
        var item = response.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(aggregate.Id, item.GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/incidents/{aggregate.Id:D}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/incidents?pageSize=101")).StatusCode);
    }

    [Fact]
    public async Task OrdinaryUserAlarmIntentIsForbiddenAndAdministratorIntentNamesExactSirensWithoutDisclosingConfigurationIds()
    {
        await using var factory = new DashboardFactory(enableSyntheticSirens: true);
        using var ordinary = factory.CreateClient();
        AddAuth(ordinary, "valid-user", csrf: "proof");
        using var admin = factory.CreateClient();
        AddAuth(admin, "valid-admin", csrf: "proof");

        using var refused = await ordinary.PostAsync("/api/v1/alarm/intents", null);
        var refusedBody = await refused.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.DoesNotContain("Siren", refusedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("sample-camera-04", refusedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("sample-camera-08", refusedBody, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.GetAsync("/api/v1/configuration")).StatusCode);

        using var response = await admin.PostAsync("/api/v1/alarm/intents", null);
        var json = await response.Content.ReadAsStringAsync();
        var payload = JsonElement.Parse(json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["Sample Camera 04 Siren", "Sample Camera 08 Siren"],
            payload.GetProperty("enabledSirens").EnumerateArray().Select(item => item.GetString()!).ToArray());
        Assert.DoesNotContain("sample-camera-04", json, StringComparison.Ordinal);
        Assert.DoesNotContain("sample-camera-08", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdministratorCanOperateTheAlarmAndBootstrapAdvertisesTheCapability()
    {
        await using var factory = new DashboardFactory(enableSyntheticSirens: true);
        using var admin = factory.CreateClient();
        AddAuth(admin, "valid-admin", csrf: "proof");

        var identity = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap")).GetProperty("identity");
        Assert.Equal("administrator", identity.GetProperty("role").GetString());
        Assert.True(identity.GetProperty("capabilities").GetProperty("operateAlarm").GetBoolean());

        using var intent = await admin.PostAsync("/api/v1/alarm/intents", null);
        Assert.Equal(HttpStatusCode.OK, intent.StatusCode);
        var intentId = (await intent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("intentId").GetGuid();
        using var confirmation = await admin.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId });
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        Assert.Equal("on", (await admin.GetFromJsonAsync<JsonElement>("/api/v1/alarm")).GetProperty("state").GetString());
        using var stop = await admin.PostAsync("/api/v1/alarm/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        Assert.Equal("stopped", (await admin.GetFromJsonAsync<JsonElement>("/api/v1/alarm")).GetProperty("state").GetString());

        var commands = factory.Services.GetRequiredService<SyntheticAlarmPort>().Commands;
        Assert.Equal(SyntheticSirens, commands.Where(command => command.Enabled).Select(command => command.SirenId).ToArray());
        Assert.Equal(SyntheticSirens, commands.Where(command => !command.Enabled).Select(command => command.SirenId).ToArray());
    }

    [Fact]
    public async Task OrdinaryUserGets403OnEveryAlarmMutationAndBootstrapReportsOperateAlarmFalse()
    {
        await using var factory = new DashboardFactory(enableSyntheticSirens: true);
        using var admin = factory.CreateClient();
        AddAuth(admin, "valid-admin", csrf: "proof");
        using var ordinary = factory.CreateClient();
        AddAuth(ordinary, "valid-user", csrf: "proof");
        var commands = factory.Services.GetRequiredService<SyntheticAlarmPort>().Commands;

        // The administrator's intent is real and still pending, so a missing gate would answer 200 instead of hiding behind a 409.
        var intentId = (await (await admin.PostAsync("/api/v1/alarm/intents", null)).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("intentId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.PostAsync("/api/v1/alarm/intents", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await ordinary.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId })).StatusCode);
        Assert.Empty(commands);
        Assert.Equal("stopped", (await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/alarm")).GetProperty("state").GetString());

        // The refusal did not spend the intent: the administrator can still confirm it, and the alarm is then running for the stop.
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.PostAsync("/api/v1/alarm/stop", null)).StatusCode);
        Assert.Equal("on", (await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/alarm")).GetProperty("state").GetString());
        Assert.DoesNotContain(commands, command => !command.Enabled);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/v1/alarm/stop", null)).StatusCode);

        var identity = (await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap")).GetProperty("identity");
        Assert.Equal("user", identity.GetProperty("role").GetString());
        Assert.False(identity.GetProperty("capabilities").GetProperty("operateAlarm").GetBoolean());
        Assert.DoesNotContain(
            factory.Services.GetRequiredService<InMemoryAuditWriter>().Entries,
            entry => entry.ActorId == Supervisor.UserId);
    }

    [Fact]
    public async Task ResolverFailureDeniesEveryAlarmMutationUntilTheResolverAnswersAgain()
    {
        var answers = new Dictionary<string, bool?> { [Supervisor.UserId] = false, [Supervisor.AdminId] = true };
        await using var factory = new DashboardFactory(enableSyntheticSirens: true, roles: new TestRoleResolver(answers));
        using var client = factory.CreateClient();
        AddAuth(client, "valid-admin", csrf: "proof");
        var commands = factory.Services.GetRequiredService<SyntheticAlarmPort>().Commands;
        var intentId = (await (await client.PostAsync("/api/v1/alarm/intents", null)).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("intentId").GetGuid();

        answers[Supervisor.AdminId] = null; // the lookup failed: authenticated, never elevated
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/v1/alarm/intents", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId })).StatusCode);
        Assert.Empty(commands);
        var identity = (await client.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap")).GetProperty("identity");
        Assert.Equal("user", identity.GetProperty("role").GetString());
        Assert.False(identity.GetProperty("capabilities").GetProperty("operateAlarm").GetBoolean());

        answers[Supervisor.AdminId] = true;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/alarm/confirm", new { intentId })).StatusCode);

        answers[Supervisor.AdminId] = null; // the alarm is running and the lookup fails again: the stop is refused, not skipped
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/v1/alarm/stop", null)).StatusCode);
        Assert.Equal("on", (await client.GetFromJsonAsync<JsonElement>("/api/v1/alarm")).GetProperty("state").GetString());
        Assert.DoesNotContain(commands, command => !command.Enabled);

        answers[Supervisor.AdminId] = true;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/v1/alarm/stop", null)).StatusCode);
        Assert.Equal("stopped", (await client.GetFromJsonAsync<JsonElement>("/api/v1/alarm")).GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task ViewingTheAlarmNeedsNoAdministratorRole(bool? resolved)
    {
        var answers = new Dictionary<string, bool?> { [Supervisor.UserId] = resolved, [Supervisor.AdminId] = true };
        await using var factory = new DashboardFactory(enableSyntheticSirens: true, roles: new TestRoleResolver(answers));
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user");

        var bootstrap = await client.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap");
        var capabilities = bootstrap.GetProperty("identity").GetProperty("capabilities");
        Assert.True(capabilities.GetProperty("monitor").GetBoolean());
        Assert.False(capabilities.GetProperty("operateAlarm").GetBoolean());
        Assert.True(bootstrap.GetProperty("capabilities").GetProperty("globalAlarm").GetBoolean());
        Assert.True(bootstrap.TryGetProperty("alarm", out _));
        Assert.Equal("stopped", (await client.GetFromJsonAsync<JsonElement>("/api/v1/alarm")).GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/cameras")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/incidents")).StatusCode);
    }

    [Fact]
    public async Task SnapshotProjectionAndRouteAreIncidentBoundOpaqueAndContentSafe()
    {
        var root = Path.Combine(Path.GetTempPath(), $"csd-browser-snapshot-{Guid.NewGuid():N}");
        try
        {
            await using var factory = new DashboardFactory(dataDirectory: root);
            _ = factory.CreateClient();
            var incidentId = Guid.NewGuid();
            var otherIncidentId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await factory.Services.GetRequiredService<IIncidentReadStore>().SaveAsync(new IncidentProjection(
                incidentId, now, now, SecurityActivity.Person, ["sample-camera-01"],
                [new("sample-camera-01", SecurityActivity.Person, now)]));
            var store = factory.Services.GetRequiredService<OpaqueSnapshotStore>();
            var snapshot = await store.SaveAsync("sample-camera-01", new byte[] { 0xff, 0xd8, 0xff, 0xd9 });
            await using (var db = DashboardDbContext.Create(Path.Combine(root, "dashboard.db")))
            {
                db.Snapshots.Add(new SnapshotRecord
                {
                    Id = snapshot.MediaId,
                    CameraId = "sample-camera-01",
                    CapturedAt = now,
                    IsBaseline = false,
                    FileName = snapshot.FileName,
                    IncidentId = incidentId,
                });
                await db.SaveChangesAsync();
            }

            using var anonymous = factory.CreateClient();
            Assert.Equal(HttpStatusCode.Forbidden,
                (await anonymous.GetAsync($"/api/v1/incidents/{incidentId:D}/snapshots/{snapshot.MediaId}"))
                .StatusCode);
            using var withoutChain = factory.CreateClient();
            AddAuth(withoutChain, null);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await withoutChain.GetAsync($"/api/v1/incidents/{incidentId:D}/snapshots/{snapshot.MediaId}"))
                .StatusCode);

            using var client = factory.CreateClient();
            AddAuth(client, "valid-user");
            var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/incidents?page=0&pageSize=10");
            var item = Assert.Single(list.GetProperty("items").EnumerateArray());
            Assert.Equal([snapshot.MediaId], item.GetProperty("snapshotIds").EnumerateArray()
                .Select(value => value.GetString()!).ToArray());

            using var content = await client.GetAsync($"/api/v1/incidents/{incidentId:D}/snapshots/{snapshot.MediaId}");
            Assert.Equal(HttpStatusCode.OK, content.StatusCode);
            Assert.Equal("image/jpeg", content.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 0xff, 0xd8, 0xff, 0xd9 }, await content.Content.ReadAsByteArrayAsync());
            Assert.Equal(HttpStatusCode.NotFound,
                (await client.GetAsync($"/api/v1/incidents/{otherIncidentId:D}/snapshots/{snapshot.MediaId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await client.GetAsync($"/api/v1/incidents/{incidentId:D}/snapshots/not-an-opaque-id")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await client.GetAsync($"/api/v1/incidents/{incidentId:D}/snapshots/http:%2F%2Fprivate-target")).StatusCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PushProjectionIsOwnerBoundAdminProtectedAndTestDeliveryIsFakeAndRecorded()
    {
        var fakeDelivery = new SyntheticPushTestDeliveryPort();
        await using var factory = new DashboardFactory(pushTestDeliveryPort: fakeDelivery);
        using var ordinary = factory.CreateClient();
        AddAuth(ordinary, "valid-user", csrf: "proof");
        var own = await (await ordinary.PostAsJsonAsync("/api/v1/push/subscriptions", new
        {
            installationName = "Sample Display",
            endpoint = "https://push.example.test/opaque-own",
        })).Content.ReadFromJsonAsync<JsonElement>();
        var ownId = own.GetProperty("id").GetGuid();
        var store = factory.Services.GetRequiredService<SqlitePushSubscriptionStore>();
        var other = await store.EnrollAsync(
            "other-user", "other-installation", "Other Phone", "https://push.example.test/opaque-other");

        var ownList = await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/push/subscriptions");
        Assert.Equal(ownId, Assert.Single(ownList.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Forbidden,
            (await ordinary.GetAsync("/api/v1/admin/push/subscriptions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await ordinary.PostAsync($"/api/v1/push/subscriptions/{other.Id:D}/test", null)).StatusCode);

        using var tested = await ordinary.PostAsync($"/api/v1/push/subscriptions/{ownId:D}/test", null);
        Assert.Equal(HttpStatusCode.OK, tested.StatusCode);
        Assert.Equal("succeeded", (await tested.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("result").GetString());
        Assert.Equal(1, fakeDelivery.Calls);
        ownList = await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/push/subscriptions");
        var refreshed = Assert.Single(ownList.GetProperty("items").EnumerateArray());
        Assert.Equal("succeeded", refreshed.GetProperty("lastDeliveryResult").GetString());
        Assert.True(refreshed.GetProperty("lastDeliveryAt").ValueKind is JsonValueKind.String);
        Assert.DoesNotContain("opaque-own", ownList.ToString(), StringComparison.Ordinal);

        using var admin = factory.CreateClient();
        AddAuth(admin, "valid-admin");
        var all = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/push/subscriptions");
        Assert.Equal(2, all.GetProperty("items").GetArrayLength());

        Assert.Equal(HttpStatusCode.NoContent,
            (await ordinary.DeleteAsync($"/api/v1/push/subscriptions/{ownId:D}")).StatusCode);
        ownList = await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/push/subscriptions");
        Assert.Empty(ownList.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task DefaultPushTestBoundaryFailsClosedAndRecordsUnavailableWithoutDelivery()
    {
        await using var factory = new DashboardFactory();
        using var client = factory.CreateClient();
        AddAuth(client, "valid-user", csrf: "proof");
        var enrolled = await (await client.PostAsJsonAsync("/api/v1/push/subscriptions", new
        {
            installationName = "Sample Display",
            endpoint = "https://push.example.test/opaque-fail-closed",
        })).Content.ReadFromJsonAsync<JsonElement>();

        using var tested = await client.PostAsync(
            $"/api/v1/push/subscriptions/{enrolled.GetProperty("id").GetGuid():D}/test", null);

        Assert.Equal(HttpStatusCode.OK, tested.StatusCode);
        Assert.Equal("unavailable", (await tested.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("result").GetString());
        var ownList = await client.GetFromJsonAsync<JsonElement>("/api/v1/push/subscriptions");
        Assert.Equal("unavailable", Assert.Single(ownList.GetProperty("items").EnumerateArray())
            .GetProperty("lastDeliveryResult").GetString());
    }

    [Fact]
    public async Task BootstrapExposesCurrentAuthorityAndEffectiveCameraDisableRestoreState()
    {
        await using var factory = new DashboardFactory();
        using var admin = factory.CreateClient();
        AddAuth(admin, "valid-admin", csrf: "proof");
        using var disable = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new
            {
                enabledCameras = SampleCameras01And05,
                enabledSirens = Array.Empty<string>(),
            }),
        };
        disable.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(disable)).StatusCode);

        using var ordinary = factory.CreateClient();
        AddAuth(ordinary, "valid-user");
        var bootstrap = await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap");
        Assert.Equal("user-1", bootstrap.GetProperty("identity").GetProperty("userId").GetString());
        Assert.Equal("user", bootstrap.GetProperty("identity").GetProperty("role").GetString());
        Assert.False(bootstrap.GetProperty("identity").GetProperty("capabilities")
            .GetProperty("manageGlobalConfiguration").GetBoolean());
        var cameras = bootstrap.GetProperty("cameras").EnumerateArray().ToArray();
        Assert.Equal(CameraRegistry.CreateDefault().Select(camera => camera.Id),
            cameras.Select(camera => camera.GetProperty("id").GetString()));
        Assert.True(cameras.Single(camera => camera.GetProperty("id").GetString() == "sample-camera-01")
            .GetProperty("enabled").GetBoolean());
        Assert.False(cameras.Single(camera => camera.GetProperty("id").GetString() == "sample-camera-02")
            .GetProperty("enabled").GetBoolean());
        var cameraRoute = await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/cameras");
        Assert.False(cameraRoute.EnumerateArray()
            .Single(camera => camera.GetProperty("id").GetString() == "sample-camera-07")
            .GetProperty("enabled").GetBoolean());

        using var restore = new HttpRequestMessage(HttpMethod.Put, "/api/v1/configuration")
        {
            Content = JsonContent.Create(new
            {
                enabledCameras = CameraRegistry.CreateDefault().Select(camera => camera.Id).ToArray(),
                enabledSirens = Array.Empty<string>(),
            }),
        };
        restore.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(restore)).StatusCode);
        cameraRoute = await ordinary.GetFromJsonAsync<JsonElement>("/api/v1/cameras");
        Assert.All(cameraRoute.EnumerateArray(), camera => Assert.True(camera.GetProperty("enabled").GetBoolean()));

        var adminBootstrap = await admin.GetFromJsonAsync<JsonElement>("/api/v1/bootstrap");
        Assert.Equal("administrator", adminBootstrap.GetProperty("identity").GetProperty("role").GetString());
        Assert.True(adminBootstrap.GetProperty("identity").GetProperty("capabilities")
            .GetProperty("manageGlobalConfiguration").GetBoolean());
    }

    [Fact]
    public async Task InMemoryAuditProjectionHasAHardCapacity()
    {
        var writer = new InMemoryAuditWriter();
        for (var index = 0; index < 1100; index++)
        {
            await writer.WriteAsync(new CameraSecurityDashboard.Application.Audit.AuditEnvelope(
                "user-1", false, "lan", "test", index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "accepted", DateTimeOffset.UnixEpoch));
        }

        Assert.Equal(1024, writer.Entries.Count);
    }

    /// <summary>
    /// Makes <paramref name="client"/> look like the browser behind the Home Assistant Supervisor. "valid-user" and "valid-admin"
    /// carry the Supervisor's header chain for the harness users (<see cref="TestRoleResolver"/> decides their roles); null is the
    /// Supervisor proxying a request that has no identity chain at all. The browser pair (same-origin Origin plus the
    /// double-submit CSRF cookie and header) is added in every case; <paramref name="csrf"/> null means the browser has none.
    /// </summary>
    private static void AddAuth(HttpClient client, string? session, string? csrf = null)
    {
        if (session is null)
        {
            Supervisor.Set(client, Supervisor.TestPeerHeader, Supervisor.Peer);
            client.DefaultRequestHeaders.Host = Supervisor.ExternalHost;
            foreach (var header in new[]
                     {
                         "X-Ingress-Path", "X-Remote-User-Id", "X-Remote-User-Name", "X-Remote-User-Display-Name",
                         "X-Forwarded-Proto", "X-Forwarded-Host",
                     })
            {
                client.DefaultRequestHeaders.Remove(header);
            }
        }
        else
        {
            Supervisor.ApplyChain(client, session switch
            {
                "valid-user" => Supervisor.UserId,
                "valid-admin" => Supervisor.AdminId,
                _ => throw new ArgumentOutOfRangeException(nameof(session), session, "Unknown test identity."),
            });
        }

        Supervisor.ApplyBrowser(client, csrf);
    }

    private static int AskedCount(TestRoleResolver roles)
    {
        lock (roles.Asked)
        {
            return roles.Asked.Count;
        }
    }

    /// <summary>
    /// The create endpoint answers with the path the browser must use, ingress prefix included. TestServer has no Supervisor to
    /// strip that prefix again, so tests request the app-visible remainder.
    /// </summary>
    private static string AppVisibleMediaPath(JsonElement created)
    {
        var path = created.GetProperty("path").GetString()!;
        Assert.StartsWith(Supervisor.PathBase + "/api/v1/media/sessions/", path, StringComparison.Ordinal);
        return path[Supervisor.PathBase.Length..];
    }

    public enum MediaAdapterBehavior
    {
        Default,
        Null,
        Throw,
    }

    public enum IncidentSaveFailure
    {
        IOException,
        Cancellation,
    }

    public enum MediaOutcomeAuditBehavior
    {
        Throw,
        Block,
        OverBound,
    }

    private sealed class DashboardFactory(
        bool enableSyntheticSirens = false,
        string? dataDirectory = null,
        bool syntheticMedia = false,
        bool failingAudit = false,
        bool syntheticAlarmOnly = false,
        MediaAdapterBehavior mediaAdapterBehavior = MediaAdapterBehavior.Default,
        IIncidentReadStore? incidentStore = null,
        IAuditWriter? auditWriter = null,
        bool failMediaResponseBody = false,
        IPushTestDeliveryPort? pushTestDeliveryPort = null,
        IHomeAssistantMediaCommands? mediaCommands = null,
        TestRoleResolver? roles = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            // A configured install: the inert legacy camera option keeps the composed host in live mode.
            builder.UseSetting("Dashboard:HomeAssistant:RingStreamEntities:sample_camera_02", "camera.sample_camera_02_stream");
            if (dataDirectory is not null)
            {
                builder.UseSetting("Dashboard:DataDirectory", dataDirectory);
            }
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter, SimulatedPeerStartupFilter>();
                services.RemoveAll<IIngressRoleResolver>();
                services.AddSingleton<IIngressRoleResolver>(roles ?? new TestRoleResolver());
                if (enableSyntheticSirens)
                {
                    services.RemoveAll<RevisionedConfigurationStore>();
                    services.RemoveAll<IDashboardConfigurationStore>();
                    var configuration = new RevisionedConfigurationStore(new DashboardConfiguration(
                        ["sample-camera-01"], ["sample-camera-04", "sample-camera-08"]));
                    services.AddSingleton(configuration);
                    services.AddSingleton<IDashboardConfigurationStore>(configuration);
                    services.RemoveAll<IAlarmCommandPort>();
                    services.AddSingleton<SyntheticAlarmPort>();
                    services.AddSingleton<IAlarmCommandPort>(services => services.GetRequiredService<SyntheticAlarmPort>());
                }
                else if (syntheticAlarmOnly)
                {
                    services.RemoveAll<IAlarmCommandPort>();
                    services.AddSingleton<SyntheticAlarmPort>();
                    services.AddSingleton<IAlarmCommandPort>(services => services.GetRequiredService<SyntheticAlarmPort>());
                }
                if (mediaCommands is not null)
                {
                    services.RemoveAll<IHomeAssistantMediaCommands>();
                    services.AddSingleton(mediaCommands);
                    services.AddSingleton(new HomeAssistantMediaOptions
                    {
                        AllowRingCommands = true,
                        RingStreamEntities = { ["sample-camera-02"] = "camera.sample_camera_02_stream" }
                    });
                    services.RemoveAll<HomeAssistantMediaTransport>();
                    services.AddSingleton(provider => new HomeAssistantMediaTransport(
                        new HttpClient { BaseAddress = new Uri("http://127.0.0.1:9/") }, TimeProvider.System,
                        mediaCommands, provider.GetRequiredService<HomeAssistantMediaOptions>()));
                }
                if (syntheticMedia)
                {
                    services.RemoveAll<IAllowlistedMediaTransport>();
                    services.AddSingleton<IAllowlistedMediaTransport, SyntheticMediaSource>();
                }
                if (failingAudit)
                {
                    services.RemoveAll<IAuditWriter>();
                    services.AddSingleton<IAuditWriter, FailingAuditWriter>();
                }
                if (mediaAdapterBehavior is not MediaAdapterBehavior.Default)
                {
                    services.RemoveAll<IMediaSourceAdapter>();
                    services.AddSingleton<IMediaSourceAdapter>(mediaAdapterBehavior is MediaAdapterBehavior.Null
                        ? new NullMediaAdapter()
                        : new ThrowingMediaAdapter());
                }
                if (incidentStore is not null)
                {
                    services.RemoveAll<IIncidentReadStore>();
                    services.AddSingleton(incidentStore);
                }
                if (auditWriter is not null)
                {
                    services.RemoveAll<IAuditWriter>();
                    services.AddSingleton(auditWriter);
                }
                if (failMediaResponseBody)
                {
                    services.AddSingleton<IStartupFilter, FailingMediaResponseStartupFilter>();
                }
                if (pushTestDeliveryPort is not null)
                {
                    services.RemoveAll<IPushTestDeliveryPort>();
                    services.AddSingleton(pushTestDeliveryPort);
                }
            });
        }
    }

    private sealed class SyntheticPushTestDeliveryPort : IPushTestDeliveryPort
    {
        public int Calls { get; private set; }

        public ValueTask<PushTestDeliveryResult> SendTestAsync(
            string endpoint,
            CancellationToken cancellationToken)
        {
            Assert.StartsWith("https://push.example.test/", endpoint, StringComparison.Ordinal);
            Calls++;
            return ValueTask.FromResult(PushTestDeliveryResult.Succeeded);
        }
    }

    private static async Task WaitForAuditAsync(InMemoryAuditWriter writer, string result)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (writer.Entries.Any(entry => entry.Result == result))
            {
                return;
            }
            await Task.Delay(10);
        }

        Assert.Fail($"Audit result '{result}' was not observed within the bounded wait.");
    }

    private static async Task<SnapshotJournalState> CreateJournalStateAsync(
        DateTimeOffset capturedAt,
        bool moveCompleted,
        bool metadataUsesTarget,
        bool createMetadata = true)
    {
        var root = Path.Combine(Path.GetTempPath(), $"camera-journal-state-{Guid.NewGuid():N}");
        var snapshotDirectory = Path.Combine(root, "snapshots");
        var databasePath = Path.Combine(root, "dashboard.db");
        const string snapshotId = "0123456789abcdef0123456789abcdef";
        const string fileName = snapshotId + ".jpg";
        var targetRelative = SnapshotStorageLayout.ManagedRelativePath(fileName);
        var sourcePath = Path.Combine(snapshotDirectory, fileName);
        var targetPath = Path.Combine(snapshotDirectory, targetRelative);
        var journalPath = Path.Combine(snapshotDirectory, ".snapshot-move.json");
        Directory.CreateDirectory(snapshotDirectory);
        await using (var db = DashboardDbContext.Create(databasePath))
        {
            await db.Database.MigrateAsync();
            if (createMetadata)
            {
                db.Snapshots.Add(new SnapshotRecord
                {
                    Id = snapshotId,
                    CameraId = "sample-camera-01",
                    CapturedAt = capturedAt,
                    IsBaseline = false,
                    FileName = metadataUsesTarget ? targetRelative : fileName,
                });
                await db.SaveChangesAsync();
            }
        }
        if (moveCompleted)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            await File.WriteAllBytesAsync(targetPath, [1]);
        }
        else
        {
            await File.WriteAllBytesAsync(sourcePath, [1]);
        }
        await WriteMoveJournalAsync(journalPath, snapshotId, fileName, targetRelative);
        return new(
            root, snapshotDirectory, databasePath, sourcePath, targetPath,
            targetRelative, journalPath);
    }

    private static Task WriteMoveJournalAsync(
        string journalPath,
        string snapshotId,
        string sourceFileName,
        string targetFileName) =>
        File.WriteAllTextAsync(journalPath, JsonSerializer.Serialize(new
        {
            SnapshotId = snapshotId,
            SourceFileName = sourceFileName,
            TargetFileName = targetFileName,
        }));

    private sealed record SnapshotJournalState(
        string Root,
        string Directory,
        string DatabasePath,
        string SourcePath,
        string TargetPath,
        string TargetRelative,
        string JournalPath);

    public enum SnapshotMoveFileState
    {
        SourceOnly,
        TargetOnly,
        SourceAndTarget,
        Neither,
    }

    public enum SnapshotLinkLocation
    {
        Parent,
        Root,
        ManagedDirectory,
        ShardDirectory,
        SourceFile,
        TargetFile,
        JournalFile,
        BrokenJournalFile,
    }

    private sealed class OutcomeControlledAuditWriter(MediaOutcomeAuditBehavior behavior) : IAuditWriter
    {
        private readonly InMemoryAuditWriter _inner = new();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<AuditEnvelope> Entries => _inner.Entries;

        public async ValueTask WriteAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (envelope.Action == "media-fetch-outcome")
            {
                if (behavior is MediaOutcomeAuditBehavior.Throw)
                {
                    throw new IOException("synthetic outcome audit failure");
                }

                if (behavior is MediaOutcomeAuditBehavior.Block)
                {
                    await _release.Task;
                }
                else
                {
                    await Task.WhenAny(_release.Task, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
                }
            }

            await _inner.WriteAsync(envelope, cancellationToken);
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class FailingMediaResponseStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                if (context.Request.Path.StartsWithSegments("/api/v1/media/sessions") &&
                    HttpMethods.IsGet(context.Request.Method))
                {
                    context.Response.Body = new FailingWriteStream();
                }
                await continuation();
            });
            next(app);
        };
    }

    private sealed class FailingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("synthetic disconnect");
        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("synthetic disconnect"));
    }

    private sealed class InstrumentedSnapshotFileDiscovery : ISnapshotFileDiscovery
    {
        private readonly BoundedSnapshotFileDiscovery _inner = new();

        public List<int> InspectedPerPass { get; } = [];

        public SnapshotFileDiscoveryBatch Discover(string directory, int inspectionBudget)
        {
            var batch = _inner.Discover(directory, inspectionBudget);
            InspectedPerPass.Add(batch.InspectedCount);
            return batch;
        }
    }

    private sealed class BoundaryFailingIncidentStore(IncidentSaveFailure failure) : IIncidentReadStore
    {
        private readonly InMemoryIncidentReadStore _inner = new(32);
        private bool _failed;

        public ValueTask SaveAsync(IncidentProjection incident, CancellationToken cancellationToken = default)
        {
            if (!_failed)
            {
                _failed = true;
                return failure is IncidentSaveFailure.IOException
                    ? ValueTask.FromException(new IOException("synthetic incident persistence failure"))
                    : ValueTask.FromException(new OperationCanceledException("synthetic incident cancellation"));
            }

            return _inner.SaveAsync(incident, cancellationToken);
        }

        public ValueTask<IReadOnlyList<IncidentProjection>> QueryAsync(
            IncidentQuery query,
            CancellationToken cancellationToken = default) => _inner.QueryAsync(query, cancellationToken);

        public ValueTask<IncidentProjection?> GetAsync(
            Guid id,
            CancellationToken cancellationToken = default) => _inner.GetAsync(id, cancellationToken);
    }

    private sealed class CommitThenThrowIncidentStore : IIncidentReadStore
    {
        private readonly InMemoryIncidentReadStore _inner = new(32);
        private bool _thrown;

        public async ValueTask SaveAsync(
            IncidentProjection incident,
            CancellationToken cancellationToken = default)
        {
            await _inner.SaveAsync(incident, cancellationToken);
            if (!_thrown)
            {
                _thrown = true;
                throw new IOException("synthetic ambiguous incident commit");
            }
        }

        public ValueTask<IReadOnlyList<IncidentProjection>> QueryAsync(
            IncidentQuery query,
            CancellationToken cancellationToken = default) => _inner.QueryAsync(query, cancellationToken);

        public ValueTask<IncidentProjection?> GetAsync(
            Guid id,
            CancellationToken cancellationToken = default) => _inner.GetAsync(id, cancellationToken);
    }

    private sealed class FailNthIncidentStore(IIncidentReadStore inner, int failureNumber) : IIncidentReadStore
    {
        private int _saveCount;

        public ValueTask SaveAsync(IncidentProjection incident, CancellationToken cancellationToken = default)
        {
            _saveCount++;
            return _saveCount == failureNumber
                ? ValueTask.FromException(new IOException("synthetic durable-prefix failure"))
                : inner.SaveAsync(incident, cancellationToken);
        }

        public ValueTask<IReadOnlyList<IncidentProjection>> QueryAsync(
            IncidentQuery query,
            CancellationToken cancellationToken = default) => inner.QueryAsync(query, cancellationToken);

        public ValueTask<IncidentProjection?> GetAsync(
            Guid id,
            CancellationToken cancellationToken = default) => inner.GetAsync(id, cancellationToken);
    }

    private sealed class FailingSnapshotDirectorySync(string operationToFail) : ISnapshotDirectorySync
    {
        public void Sync(SafeFileHandle directory, string operation)
        {
            Assert.False(directory.IsInvalid);
            if (operation == operationToFail)
            {
                throw new IOException($"Injected directory sync failure for {operation}.");
            }
        }
    }

    private sealed class FailOnceSnapshotDirectorySync(
        string operationToFail,
        bool cancellation) : ISnapshotDirectorySync
    {
        private int _failed;

        public void Sync(SafeFileHandle directory, string operation)
        {
            Assert.False(directory.IsInvalid);
            if (operation == operationToFail && Interlocked.Exchange(ref _failed, 1) == 0)
            {
                if (cancellation)
                {
                    throw new OperationCanceledException($"Injected cancellation for {operation}.");
                }
                throw new IOException($"Injected directory sync failure for {operation}.");
            }
        }
    }

    private sealed class FailOnceReconciliationTransaction(
        ReconciliationFaultBoundary boundary,
        bool cancellation) : IReconciliationTransactionCommitter
    {
        private int _failed;

        public async ValueTask CommitAsync(
            IDbContextTransaction transaction,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _failed, 1) != 0)
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }

            if (boundary is ReconciliationFaultBoundary.AfterCommit)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            if (cancellation)
            {
                throw new OperationCanceledException("synthetic reconciliation commit cancellation");
            }

            throw new IOException("synthetic SQLite commit failure");
        }
    }

    private static async Task SeedManagedSnapshotsAsync(
        string databasePath,
        string snapshotDirectory,
        int count,
        int? missingIndex)
    {
        await using var db = DashboardDbContext.Create(databasePath);
        await db.Database.MigrateAsync();
        for (var index = 0; index < count; index++)
        {
            var id = FormattableString.Invariant($"{index:x32}");
            var fileName = id + ".jpg";
            var managedRelative = SnapshotStorageLayout.ManagedRelativePath(fileName);
            if (index != missingIndex)
            {
                var path = Path.Combine(snapshotDirectory, managedRelative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, [1]);
            }
            db.Snapshots.Add(new SnapshotRecord
            {
                Id = id,
                CameraId = "sample-camera-01",
                CapturedAt = DateTimeOffset.UtcNow,
                FileName = managedRelative,
            });
        }
        await db.SaveChangesAsync();
    }

    private sealed class NullMediaAdapter : IMediaSourceAdapter
    {
        public ValueTask<MediaPayload?> FetchAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaPayload?>(null);
    }

    private sealed class ThrowingMediaAdapter : IMediaSourceAdapter
    {
        public ValueTask<MediaPayload?> FetchAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromException<MediaPayload?>(new HttpRequestException("synthetic media failure"));
    }

    private sealed class FailingAuditWriter : IAuditWriter
    {
        public ValueTask WriteAsync(AuditEnvelope envelope, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("audit unavailable"));
    }

    private sealed class SyntheticMediaSource : IAllowlistedMediaTransport
    {
        public ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(new([1, 2, 3, 4], "image/jpeg", DateTimeOffset.UtcNow));

        public ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);
    }

    private sealed class FallbackMediaTransport : IAllowlistedMediaTransport
    {
        private bool _ringRestarted;

        public int RestartCount { get; private set; }

        public ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(cameraId == "sample-camera-02" && _ringRestarted
                ? new([1], "video/test", DateTimeOffset.UtcNow)
                : null);

        public ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(cameraId == "sample-camera-01"
                ? new([2], "application/test", DateTimeOffset.UtcNow)
                : null);

        public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(cameraId == "sample-camera-05"
                ? new([3], "image/test", DateTimeOffset.UtcNow)
                : null);

        public ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken)
        {
            RestartCount++;
            _ringRestarted = true;
            return ValueTask.FromResult(true);
        }
    }

    private sealed class CanonicalLifecycleTransport : IAllowlistedMediaTransport
    {
        private readonly HashSet<string> _deliveredAfterRestart = new(StringComparer.Ordinal);

        public Dictionary<string, int> Restarts { get; } = new(StringComparer.Ordinal);

        public ValueTask<MediaTransportPayload?> FetchLowLatencyAsync(string cameraId, CancellationToken cancellationToken)
        {
            if (Restarts.ContainsKey(cameraId) && _deliveredAfterRestart.Add(cameraId))
            {
                return ValueTask.FromResult<MediaTransportPayload?>(
                    new([1], "video/test", DateTimeOffset.UtcNow));
            }

            return ValueTask.FromResult<MediaTransportPayload?>(null);
        }

        public ValueTask<MediaTransportPayload?> FetchHlsAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<MediaTransportPayload?> FetchSnapshotAsync(string cameraId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaTransportPayload?>(null);

        public ValueTask<bool> RestartRingAsync(string cameraId, CancellationToken cancellationToken)
        {
            Restarts[cameraId] = Restarts.GetValueOrDefault(cameraId) + 1;
            return ValueTask.FromResult(true);
        }
    }

    private sealed class SyntheticAlarmPort : IAlarmCommandPort
    {
        public List<(string SirenId, bool Enabled, TimeSpan? MaximumOnDuration)> Commands { get; } = [];

        public ValueTask<bool> SetAsync(
            string sirenId,
            bool enabled,
            TimeSpan? maximumOnDuration,
            CancellationToken cancellationToken)
        {
            Commands.Add((sirenId, enabled, maximumOnDuration));
            return ValueTask.FromResult(true);
        }
    }

    private static void CreateHardLink(string existingPath, string newPath)
    {
        if (NativeMethods.Link(Utf8Path(existingPath), Utf8Path(newPath)) != 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static byte[] Utf8Path(string path) => Encoding.UTF8.GetBytes(path + '\0');

    private static class NativeMethods
    {
        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
        internal static extern int Link(byte[] existingPath, byte[] newPath);
    }
}
