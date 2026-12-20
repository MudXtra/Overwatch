using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CameraSecurityDashboard.Client.State;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.Services;

public sealed class HttpDashboardApi(HttpClient http, IJSRuntime js) : IDashboardApi, IAsyncDisposable
{
    private readonly SemaphoreSlim _mediaGate = new(1, 1);
    private readonly Dictionary<string, (IDashboardMediaLease Lease, int References)> _media = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<IDashboardMediaLease>> _creating = new(StringComparer.Ordinal);

    public async ValueTask DisposeAsync()
    {
        await _mediaGate.WaitAsync();
        try
        {
            foreach (var shared in _media.Values) await shared.Lease.DisposeAsync();
            _media.Clear();
        }
        finally { _mediaGate.Release(); }
        _mediaGate.Dispose();
    }

    public async Task<DashboardBootstrap> GetBootstrapAsync(CancellationToken cancellationToken = default)
    {
        // The recent incidents are requested alongside the bootstrap rather than after it.
        var incidents = GetIncidentsAsync(0, 5, cancellationToken: cancellationToken);
        try
        {
            return await ReadBootstrapAsync(incidents, cancellationToken);
        }
        catch
        {
            _ = incidents.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<DashboardBootstrap> ReadBootstrapAsync(
        Task<IReadOnlyList<IncidentSummary>> incidents, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync("api/v1/bootstrap", cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        var root = document.RootElement;
        var cameras = root.GetProperty("cameras").EnumerateArray().Select(ParseCamera).ToArray();
        var health = root.GetProperty("health");
        var alarm = root.GetProperty("alarm");
        var identity = root.GetProperty("identity");
        var capabilities = identity.GetProperty("capabilities");
        return new(
            root.GetProperty("stateSequence").GetInt64(),
            root.GetProperty("configurationRevision").GetInt64(),
            cameras,
            new(
                Text(health, "process"),
                Text(health, "homeAssistant"),
                Text(health, "cameraSources"),
                Text(health, "mediaDelivery"),
                Text(health, "storage")),
            new(ParseAlarm(Text(alarm, "state")), []),
            new(Text(identity, "userId"), Text(identity, "role")),
            new(
                Flag(capabilities, "monitor"),
                Flag(capabilities, "manageThisInstallation"),
                Flag(capabilities, "manageOwnPushSubscription"),
                Flag(capabilities, "operateAlarm"),
                Flag(capabilities, "manageGlobalConfiguration"),
                Flag(capabilities, "manageOtherInstallations"),
                Flag(capabilities, "viewSensitiveDiagnostics"),
                Flag(capabilities, "viewFullAudit")),
            await incidents,
            ParseDisplay(root))
        {
            HasEnabledSirens = root.TryGetProperty("capabilities", out var available) &&
                available.TryGetProperty("globalAlarm", out var globalAlarm) && globalAlarm.ValueKind is JsonValueKind.True,
            Mode = root.TryGetProperty("mode", out var mode) && mode.ValueKind is JsonValueKind.String
                ? mode.GetString()!
                : "live",
        };
    }

    public async Task<IAsyncDisposable> ConnectLiveAsync(
        Func<DashboardLiveEvent, Task> onEvent,
        CancellationToken cancellationToken = default)
    {
        // The hub connection owns its HttpClient, so its negotiate and long-polling POST/DELETE bypass
        // DashboardSecurityHandler, yet the server requires the double-submit pair on every non-GET request under hubs/.
        // The bootstrap GET that precedes this call has set the cookie: read it now and send it as a connection header.
        // Browsers cannot set headers on a WebSocket; the SignalR client logs a warning and ignores them for that transport.
        // SignalR reuses these options for its automatic reconnects, so a cookie replaced after this point is only
        // picked up on the next page load.
        var csrfToken = await js.InvokeAsync<string?>("watchfloorSecurity.csrfToken", cancellationToken);
        var connection = CreateHubConnectionBuilder(http.BaseAddress!, csrfToken).Build();
        connection.On<JsonElement>("state-event", payload => onEvent(ParseLiveEvent(payload)));
        await connection.StartAsync(cancellationToken);
        return connection;
    }

    internal static IHubConnectionBuilder CreateHubConnectionBuilder(Uri baseAddress, string? csrfToken) =>
        new HubConnectionBuilder()
            .WithUrl(HubUri(baseAddress), options => ApplyCsrfToken(options, csrfToken))
            .WithAutomaticReconnect([TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)]);

    // Only a usable token is sent. A blank one is no token, and a value with control characters would fail the HTTP
    // client's header validation instead of simply being rejected by the server.
    internal static void ApplyCsrfToken(HttpConnectionOptions options, string? csrfToken)
    {
        if (!string.IsNullOrWhiteSpace(csrfToken) && !csrfToken.Any(char.IsControl))
        {
            options.Headers[DashboardSecurityHandler.CsrfHeaderName] = csrfToken;
        }
    }

    // Relative to the document base, never the origin root: below Home Assistant Ingress the hub lives under the prefix.
    internal static Uri HubUri(Uri baseAddress) => new(baseAddress, "hubs/state");

    internal static DashboardLiveEvent ParseLiveEvent(JsonElement payload)
    {
        var activity = payload.GetProperty("activity");
        var parsedActivity = activity.ValueKind is JsonValueKind.Number
            ? activity.GetInt32() switch
            {
                0 => SecurityActivityKind.Doorbell,
                1 => SecurityActivityKind.Person,
                2 => SecurityActivityKind.Vehicle,
                3 => SecurityActivityKind.Motion,
                _ => throw new JsonException("Unsupported normalized activity."),
            }
            : Enum.TryParse<SecurityActivityKind>(activity.GetString(), true, out var value)
                ? value
                : throw new JsonException("Unsupported normalized activity.");
        return new(
            payload.GetProperty("sequence").GetInt64(),
            payload.GetProperty("cameraId").GetString() ?? throw new JsonException("Camera ID missing."),
            parsedActivity,
            payload.GetProperty("occurredAt").GetDateTimeOffset());
    }

    public async Task<IDashboardMediaLease> OpenMediaAsync(string cameraId, CancellationToken cancellationToken = default)
    {
        // The gate guards only the bookkeeping. Each camera's session is created outside it, so one slow or failing camera
        // no longer holds every other tile behind it; concurrent requests for the same camera share one creation.
        Task<IDashboardMediaLease> creation;
        await _mediaGate.WaitAsync(cancellationToken);
        try
        {
            if (_media.TryGetValue(cameraId, out var existing))
            {
                _media[cameraId] = (existing.Lease, existing.References + 1);
                return Share(cameraId, existing.Lease);
            }
            if (!_creating.TryGetValue(cameraId, out creation!))
            {
                cancellationToken.ThrowIfCancellationRequested();
                creation = CreateMediaLeaseAsync(cameraId);
                _creating[cameraId] = creation;
            }
        }
        finally { _mediaGate.Release(); }

        // Once dispatched, creation must complete ownership bookkeeping even if its surface is replaced.
        // Cancellation cannot orphan an issued server lease.
        IDashboardMediaLease created;
        try
        {
            created = await creation;
        }
        catch
        {
            await _mediaGate.WaitAsync(CancellationToken.None);
            try { if (_creating.TryGetValue(cameraId, out var pending) && pending == creation) _creating.Remove(cameraId); }
            finally { _mediaGate.Release(); }
            throw;
        }

        await _mediaGate.WaitAsync(CancellationToken.None);
        try
        {
            if (_creating.TryGetValue(cameraId, out var pending) && pending == creation) _creating.Remove(cameraId);
            if (_media.TryGetValue(cameraId, out var shared))
            {
                _media[cameraId] = (shared.Lease, shared.References + 1);
                return Share(cameraId, shared.Lease);
            }
            _media[cameraId] = (created, 1);
            return Share(cameraId, created);
        }
        finally { _mediaGate.Release(); }
    }

    private async Task<IDashboardMediaLease> CreateMediaLeaseAsync(string cameraId)
    {
        using var response = await http.PostAsJsonAsync("api/v1/media/sessions", new { cameraId }, CancellationToken.None);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(CancellationToken.None));
        var path = document.RootElement.GetProperty("path").GetString() ?? throw new InvalidOperationException("Media session path missing.");
        var expiresAt = document.RootElement.GetProperty("expiresAt").GetDateTimeOffset();
        await js.InvokeVoidAsync("watchfloorMedia.track", path);
        return new HttpMediaLease(http, js, path, expiresAt);
    }

    private SharedMediaLease Share(string cameraId, IDashboardMediaLease lease) => new(lease, async () =>
    {
        await _mediaGate.WaitAsync();
        try
        {
            var current = _media[cameraId];
            if (current.References > 1) _media[cameraId] = (current.Lease, current.References - 1);
            else { _media.Remove(cameraId); await current.Lease.DisposeAsync(); }
        }
        finally { _mediaGate.Release(); }
    });

    private sealed class SharedMediaLease(IDashboardMediaLease lease, Func<Task> release) : IDashboardMediaLease
    {
        private int _disposed;
        public string Path => lease.Path;
        public DateTimeOffset ExpiresAt => lease.ExpiresAt;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) await release();
        }
    }

    public async Task<bool> ActivateMediaAsync(string path, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync(path + "/activate", new { confirmed = true }, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    public async Task<DateTimeOffset?> RenewMediaAsync(string path, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync(path + "/renew", new { }, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        return document.RootElement.GetProperty("expiresAt").GetDateTimeOffset();
    }

    public async Task<DateTimeOffset?> RestartMediaAsync(string path, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync(path + "/restart", new { }, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        return document.RootElement.GetProperty("expiresAt").GetDateTimeOffset();
    }

    public async Task<IReadOnlyList<IncidentSummary>> GetIncidentsAsync(
        int page,
        int pageSize,
        string? cameraId = null,
        string? activity = null,
        CancellationToken cancellationToken = default)
    {
        var query = $"api/v1/incidents?page={page}&pageSize={pageSize}";
        if (!string.IsNullOrWhiteSpace(cameraId)) query += $"&cameraId={Uri.EscapeDataString(cameraId)}";
        if (!string.IsNullOrWhiteSpace(activity)) query += $"&activity={Uri.EscapeDataString(activity)}";
        using var response = await http.GetAsync(query, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        return document.RootElement.GetProperty("items").EnumerateArray().Select(item =>
        {
            var events = item.GetProperty("events");
            var started = item.GetProperty("startedAt").GetDateTimeOffset();
            var last = item.GetProperty("lastEventAt").GetDateTimeOffset();
            var snapshotIds = item.TryGetProperty("snapshotIds", out var snapshots)
                ? snapshots.EnumerateArray().Select(value => value.GetString()!).ToArray()
                : [];
            var parsedEvents = events.EnumerateArray().Select(@event => new IncidentEventSummary(
                Text(@event, "cameraId"),
                @event.GetProperty("activity").ToString(),
                @event.GetProperty("occurredAt").GetDateTimeOffset())).ToArray();
            return new IncidentSummary(
                item.GetProperty("id").GetGuid(),
                started,
                last == started ? null : last,
                item.GetProperty("highestPriority").ToString(),
                item.GetProperty("cameraIds").EnumerateArray().Select(value => value.GetString()!).ToArray(),
                events.GetArrayLength(),
                snapshotIds.FirstOrDefault(),
                parsedEvents);
        }).ToArray();
    }

    public async Task<AlarmIntent> CreateAlarmIntentAsync(CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("api/v1/alarm/intents", new { }, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        return new(
            document.RootElement.GetProperty("intentId").GetGuid(),
            document.RootElement.GetProperty("expiresAt").GetDateTimeOffset(),
            document.RootElement.GetProperty("enabledSirens").EnumerateArray()
                .Select(value => value.GetString()!).ToArray());
    }

    public async Task<AlarmState> ConfirmAlarmAsync(Guid intentId, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("api/v1/alarm/confirm", new { intentId }, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadAlarmStateAsync(response, cancellationToken);
    }

    public async Task<AlarmState> StopAlarmAsync(CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("api/v1/alarm/stop", new { }, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadAlarmStateAsync(response, cancellationToken);
    }

    public async Task<GlobalConfiguration> GetConfigurationAsync(CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync("api/v1/configuration", cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadConfigurationAsync(response, cancellationToken);
    }

    public async Task<GlobalConfiguration> UpdateConfigurationAsync(
        GlobalConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "api/v1/configuration")
        {
            Content = JsonContent.Create(new
            {
                enabledCameras = configuration.EnabledCameras,
                enabledSirens = configuration.EnabledSirens,
            }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{configuration.Revision}\"");
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode is System.Net.HttpStatusCode.Conflict)
        {
            if (await IsInventoryOwnedEnablementRefusalAsync(response, cancellationToken))
            {
                throw new CameraEnablementManagedByInventoryException();
            }

            throw new ConfigurationRevisionConflictException();
        }
        response.EnsureSuccessStatusCode();
        return await ReadConfigurationAsync(response, cancellationToken);
    }

    private static async Task<bool> IsInventoryOwnedEnablementRefusalAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind is JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind is JsonValueKind.String &&
                string.Equals(error.GetString(), "camera-enablement-managed-by-inventory", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<PushInstallation>> GetPushInstallationsAsync(
        bool allInstallations,
        CancellationToken cancellationToken = default)
    {
        var path = allInstallations ? "api/v1/admin/push/subscriptions" : "api/v1/push/subscriptions";
        using var response = await http.GetAsync(path, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        return document.RootElement.GetProperty("items").EnumerateArray().Select(ParsePushInstallation).ToArray();
    }

    public async Task<PushInstallation> EnrollPushAsync(
        string installationName,
        string endpoint,
        CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("api/v1/push/subscriptions", new
        {
            installationName,
            endpoint,
        }, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        return ParsePushInstallation(document.RootElement);
    }

    public async Task<PushTestResult> TestPushAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync($"api/v1/push/subscriptions/{id:D}/test", new { }, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PushTestResult>(cancellationToken)
            ?? throw new InvalidDataException("Push test response is missing.");
    }

    public async Task RevokePushAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await http.DeleteAsync($"api/v1/push/subscriptions/{id:D}", cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task<CameraInventoryState> GetCameraInventoryAsync(CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync("api/v1/configuration/inventory", cancellationToken);
        await ThrowOnRefusalAsync(response, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        var root = document.RootElement;
        return new(
            root.GetProperty("revision").GetInt64(),
            root.GetProperty("activeRevision").GetInt64(),
            Text(root, "monitoringMode"),
            root.GetProperty("hasInventory").GetBoolean(),
            ParseInventoryCameras(root))
        {
            SessionLimitedLiveCameraIds = ParseSessionLimitedLiveCameraIds(root),
        };
    }

    public async Task<InventorySaveResult> SaveCameraInventoryAsync(
        long revision,
        string monitoringMode,
        IReadOnlyList<InventoryCameraView> cameras,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "api/v1/configuration/inventory")
        {
            Content = JsonContent.Create(new
            {
                monitoringMode,
                cameras = cameras.Select(camera => new
                {
                    id = camera.Id,
                    displayName = camera.DisplayName,
                    displayOrder = camera.DisplayOrder,
                    enabled = camera.Enabled,
                    snapshotEntityId = camera.SnapshotEntityId,
                    liveEntityId = camera.LiveEntityId,
                    motionEntityId = camera.MotionEntityId,
                    personEntityId = camera.PersonEntityId,
                    vehicleEntityId = camera.VehicleEntityId,
                    doorbellEntityId = camera.DoorbellEntityId,
                }),
            }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
        using var response = await http.SendAsync(request, cancellationToken);
        await ThrowOnRefusalAsync(response, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        var root = document.RootElement;
        return new(
            root.GetProperty("revision").GetInt64(),
            root.GetProperty("activeRevision").GetInt64(),
            root.GetProperty("applied").GetBoolean(),
            Text(root, "monitoringMode"),
            root.GetProperty("hasInventory").GetBoolean(),
            ParseInventoryCameras(root))
        {
            SessionLimitedLiveCameraIds = ParseSessionLimitedLiveCameraIds(root),
        };
    }

    public async Task<InventoryImportResult> ImportLegacyCamerasAsync(long revision, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/configuration/inventory/import");
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
        using var response = await http.SendAsync(request, cancellationToken);
        await ThrowOnRefusalAsync(response, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        var root = document.RootElement;
        return new(
            root.GetProperty("revision").GetInt64(),
            root.GetProperty("imported").GetBoolean(),
            ParseInventoryCameras(root))
        {
            ActiveRevision = root.GetProperty("activeRevision").GetInt64(),
        };
    }

    public async Task<EntityDiscoveryResult> DiscoverEntitiesAsync(
        string? role = null,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        var query = "api/v1/setup/entities";
        var parameters = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(role)) parameters.Add("role=" + Uri.EscapeDataString(role));
        if (!string.IsNullOrWhiteSpace(search)) parameters.Add("search=" + Uri.EscapeDataString(search));
        if (parameters.Count > 0) query += "?" + string.Join('&', parameters);
        using var response = await http.GetAsync(query, cancellationToken);
        await ThrowOnRefusalAsync(response, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        var root = document.RootElement;
        return new(
            root.GetProperty("entities").EnumerateArray().Select(entity => new DiscoveredEntity(
                Text(entity, "entityId"),
                Text(entity, "name"),
                Text(entity, "domain"),
                entity.GetProperty("available").GetBoolean(),
                OptionalText(entity, "deviceClass"))).ToArray(),
            root.GetProperty("truncated").GetBoolean());
    }

    private static string[] ParseSessionLimitedLiveCameraIds(JsonElement root) =>
        root.TryGetProperty("sessionLimitedLiveCameraIds", out var ids) && ids.ValueKind is JsonValueKind.Array
            ? [.. ids.EnumerateArray().Where(id => id.ValueKind is JsonValueKind.String).Select(id => id.GetString()!)]
            : [];

    private static InventoryCameraView[] ParseInventoryCameras(JsonElement root) =>
        root.GetProperty("cameras").EnumerateArray().Select(camera => new InventoryCameraView(
            OptionalText(camera, "id"),
            Text(camera, "displayName"),
            camera.GetProperty("displayOrder").GetInt32(),
            camera.GetProperty("enabled").GetBoolean(),
            OptionalText(camera, "snapshotEntityId"),
            OptionalText(camera, "liveEntityId"),
            OptionalText(camera, "motionEntityId"),
            OptionalText(camera, "personEntityId"),
            OptionalText(camera, "vehicleEntityId"),
            OptionalText(camera, "doorbellEntityId"))).ToArray();

    /// <summary>Maps refusal responses to typed exceptions so the editor can answer each one truthfully.</summary>
    private static async Task ThrowOnRefusalAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode is not (HttpStatusCode.Conflict or HttpStatusCode.BadRequest or HttpStatusCode.ServiceUnavailable))
        {
            return;
        }

        string? error = null;
        string? detail = null;
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
            error = OptionalText(document.RootElement, "error");
            detail = OptionalText(document.RootElement, "detail");
        }
        catch (JsonException)
        {
        }

        if (response.StatusCode is HttpStatusCode.Conflict && error is null or "configuration-revision-conflict")
        {
            throw new ConfigurationRevisionConflictException();
        }

        if (response.StatusCode is HttpStatusCode.ServiceUnavailable && error == "discovery-unavailable")
        {
            throw new DiscoveryUnavailableException();
        }

        if (error is not null)
        {
            throw new DashboardRequestRefusedException(error, detail);
        }
    }

    public async Task<bool> ExitDemoAsync(CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsync("api/v1/demo/exit", null, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    private static CameraDescriptor ParseCamera(JsonElement camera)
    {
        var id = Text(camera, "id");
        var known = CameraCatalog.Default.FirstOrDefault(item => item.Id == id)
            ?? new CameraDescriptor(id, id, CameraProvider.Reolink, false, false);
        var providerElement = camera.GetProperty("provider");
        var provider = providerElement.ValueKind == JsonValueKind.Number
            ? (CameraProvider)providerElement.GetInt32()
            : Enum.Parse<CameraProvider>(providerElement.GetString()!, true);
        return known with
        {
            Name = camera.TryGetProperty("name", out var name) && name.ValueKind is JsonValueKind.String
                ? name.GetString()!
                : known.Name,
            Provider = provider,
            PersistentLive = camera.GetProperty("persistentLive").GetBoolean(),
            PrimaryEligible = camera.GetProperty("primaryEligible").GetBoolean(),
            Enabled = camera.GetProperty("enabled").GetBoolean(),
        };
    }

    // "display" is always sent, but a missing or malformed value must never take the dashboard down: the default
    // display applies, and an icon that is absent or not a string stays blank, which renders the neutral fallback glyph.
    private static DashboardDisplay ParseDisplay(JsonElement root)
    {
        if (!root.TryGetProperty("display", out var display) || display.ValueKind is not JsonValueKind.Object)
        {
            return DashboardDisplay.Default;
        }

        var name = OptionalText(display, "name")?.Trim();
        return new(
            string.IsNullOrEmpty(name) ? DashboardDisplay.Default.Name : name,
            OptionalText(display, "icon") ?? string.Empty);
    }

    private static string? OptionalText(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.String ? value.GetString() : null;

    private static string Text(JsonElement owner, string property) => owner.GetProperty(property).GetString() ?? "unknown";

    private static bool Flag(JsonElement owner, string property) => owner.GetProperty(property).GetBoolean();

    private static PushInstallation ParsePushInstallation(JsonElement item) => new(
        item.GetProperty("id").GetGuid(),
        Text(item, "installationId"),
        Text(item, "installationName"),
        item.TryGetProperty("lastDeliveryAt", out var lastDeliveryAt) && lastDeliveryAt.ValueKind is not JsonValueKind.Null
            ? lastDeliveryAt.GetDateTimeOffset()
            : null,
        item.TryGetProperty("lastDeliveryResult", out var result) && result.ValueKind is not JsonValueKind.Null
            ? result.GetString()
            : null,
        item.GetProperty("expired").GetBoolean(),
        item.TryGetProperty("ownerId", out var ownerId) ? ownerId.GetString() : null);

    private static async Task<GlobalConfiguration> ReadConfigurationAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        var root = document.RootElement;
        var configuration = root.GetProperty("configuration");
        return new(
            root.GetProperty("revision").GetInt64(),
            configuration.GetProperty("enabledCameras").EnumerateArray().Select(value => value.GetString()!).ToArray(),
            configuration.GetProperty("enabledSirens").EnumerateArray().Select(value => value.GetString()!).ToArray());
    }

    private static AlarmState ParseAlarm(string state) => state.ToLowerInvariant() switch
    {
        "stopped" or "off" => AlarmState.Off,
        "active" or "on" => AlarmState.Active,
        "stopping" => AlarmState.Stopping,
        _ => AlarmState.Unknown,
    };

    private static async Task<AlarmState> ReadAlarmStateAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        return ParseAlarm(Text(document.RootElement, "state"));
    }

    private sealed class HttpMediaLease(
        HttpClient client,
        IJSRuntime jsRuntime,
        string path,
        DateTimeOffset expiresAt) : IDashboardMediaLease
    {
        private int _disposed;

        public string Path => path;

        public DateTimeOffset ExpiresAt => expiresAt;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            using var response = await client.DeleteAsync(path);
            if (response.IsSuccessStatusCode || response.StatusCode is System.Net.HttpStatusCode.NotFound)
                await jsRuntime.InvokeVoidAsync("watchfloorMedia.untrack", path);
        }
    }
}

public sealed class ConfigurationRevisionConflictException : Exception;

/// <summary>A legacy Global save was refused because the camera inventory owns camera enablement (not a revision race).</summary>
public sealed class CameraEnablementManagedByInventoryException : Exception;

/// <summary>Home Assistant could not be reached for the explicit metadata refresh; saved and draft state stand.</summary>
public sealed class DiscoveryUnavailableException : Exception;

/// <summary>The server refused the request by name (validation, mode or import refusals).</summary>
public sealed class DashboardRequestRefusedException(string error, string? detail = null)
    : Exception(detail is null ? error : $"{error}: {detail}")
{
    public string Error { get; } = error;

    public string? Detail { get; } = detail;
}
