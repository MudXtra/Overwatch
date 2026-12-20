using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using CameraSecurityDashboard.Application.Alarms;
using CameraSecurityDashboard.Application.Audit;
using CameraSecurityDashboard.Application.Configuration;
using CameraSecurityDashboard.Application.Maintenance;
using CameraSecurityDashboard.Application.Notifications;
using CameraSecurityDashboard.Application.Incidents;
using CameraSecurityDashboard.Domain.Incidents;
using CameraSecurityDashboard.Domain.Cameras;
using CameraSecurityDashboard.Infrastructure.Media;
using CameraSecurityDashboard.Infrastructure.HomeAssistant;
using CameraSecurityDashboard.Infrastructure.Persistence;
using CameraSecurityDashboard.Infrastructure.Security;
using CameraSecurityDashboard.Infrastructure.Files;
using CameraSecurityDashboard.Server.Alarms;
using CameraSecurityDashboard.Server.Cameras;
using CameraSecurityDashboard.Server.Demo;
using CameraSecurityDashboard.Server.Live;
using CameraSecurityDashboard.Server.Maintenance;
using CameraSecurityDashboard.Server.Media;
using CameraSecurityDashboard.Server.Security;
using CameraSecurityDashboard.Server.Setup;
using CameraSecurityDashboard.Server.Shell;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var configuredDataDirectory = builder.Configuration["Dashboard:DataDirectory"];
var dataDirectory = !string.IsNullOrWhiteSpace(configuredDataDirectory)
    ? Path.GetFullPath(configuredDataDirectory)
    : builder.Environment.IsEnvironment("Testing")
        ? Path.Combine(Path.GetTempPath(), "camera-security-dashboard", Guid.NewGuid().ToString("N"))
        : Path.Combine(AppContext.BaseDirectory, "App_Data");
Directory.CreateDirectory(dataDirectory);
var databasePath = Path.Combine(dataDirectory, "dashboard.db");
await using (var startupDatabase = DashboardDbContext.Create(databasePath))
{
    await startupDatabase.Database.MigrateAsync();
}

var durableConfiguration = new SqliteRevisionedConfigurationStore(databasePath);

// Mode is decided from durable evidence BEFORE the default configuration is seeded, so seeding can never make a
// fresh install look configured. Home Assistant reachability and token presence are deliberately not inputs.
var hasLegacyCameraOptions = builder.Configuration.GetSection("Dashboard:HomeAssistant:RingStreamEntities")
    .GetChildren().Any(mapping => !string.IsNullOrWhiteSpace(mapping.Value));
var demoExitMarkerPath = Path.Combine(dataDirectory, "demo-exit.marker");
var startupMode = DashboardModeDecision.Decide(
    await durableConfiguration.TryReadRevisionAsync(),
    hasLegacyCameraOptions,
    File.Exists(demoExitMarkerPath));
if (startupMode is DashboardMode.Live)
{
    await durableConfiguration.InitializeAsync(new DashboardConfiguration(
        CameraRegistry.CreateDefault().Select(camera => camera.Id).ToArray(), []));
}

var mediaOptions = new HomeAssistantMediaOptions
{
    AllowRingCommands = builder.Configuration.GetValue<bool>("Dashboard:HomeAssistant:AllowRingCommands"),
};
foreach (var mapping in builder.Configuration.GetSection("Dashboard:HomeAssistant:RingStreamEntities").GetChildren())
{
    if (mapping.Value is not null) mediaOptions.RingStreamEntities[mapping.Key.Replace('_', '-')] = mapping.Value;
}
builder.Services.AddSingleton(mediaOptions);

// Live mode owns one immutable effective camera world, resolved from the committed durable configuration: the
// compiled legacy world until the explicit inventory opt-in, the saved inventory afterwards. Startup converges the
// committed state; an unreadable row keeps a disabled world active and the failure visible instead of guessing.
DashboardModeState modeState;
IEffectiveCameraSnapshotSource cameraSnapshots;
EffectiveCameraRuntime? cameraRuntime = null;
if (startupMode is DashboardMode.Live)
{
    cameraRuntime = new EffectiveCameraRuntime(LegacyCameraWorld.Build(mediaOptions.RingStreamEntities));
    try
    {
        cameraRuntime.Publish(await durableConfiguration.ReadAsync());
    }
    catch (Exception exception) when (exception is InvalidDataException or UnknownConfigurationSchemaException)
    {
        cameraRuntime.RecordPublicationFailure(
            await durableConfiguration.TryReadRevisionAsync() ?? 0,
            exception is UnknownConfigurationSchemaException ? "configuration-schema-unsupported" : "configuration-unreadable");
    }

    cameraSnapshots = cameraRuntime;
    var frozenLegacyCatalog = CameraRegistry.CreateDefault();
    modeState = new DashboardModeState(
        startupMode, frozenLegacyCatalog, DemoCameraCatalog.Cameras, demoExitMarkerPath,
        world =>
        {
            // One snapshot decides the mode and derives the catalog; a caller-passed world keeps that caller's
            // already-captured read authoritative for its whole response.
            var snapshot = world ?? cameraRuntime.Current;
            return snapshot.Mode is CameraMonitoringMode.Inventory
                ? LegacyCameraWorld.ToCatalog(snapshot)
                : frozenLegacyCatalog;
        });
}
else
{
    modeState = new DashboardModeState(startupMode, CameraRegistry.CreateDefault(), DemoCameraCatalog.Cameras, demoExitMarkerPath);
    cameraSnapshots = new ModeAwareCameraSnapshotSource(modeState);
}

builder.Services.AddSingleton(modeState);
builder.Services.AddSingleton(cameraSnapshots);
IDashboardConfigurationStore configurationStore = startupMode switch
{
    // Demo advertises the sample cameras and the demo siren at revision 0: nothing was saved by a user.
    DashboardMode.Demo => new ModeAwareConfigurationStore(
        modeState,
        demo: new RevisionedConfigurationStore(new DashboardConfiguration(
            DemoCameraCatalog.Cameras.Select(camera => camera.Id).ToArray(), [DemoAlarmCommandPort.SirenId])),
        setup: new RevisionedConfigurationStore(new DashboardConfiguration([], []))),
    DashboardMode.Setup => new RevisionedConfigurationStore(new DashboardConfiguration([], [])),
    _ => durableConfiguration,
};

var display = DashboardDisplay.FromConfiguration(builder.Configuration["Dashboard:DisplayName"]);
builder.Services.AddSingleton(display);
builder.Services.AddSingleton<DashboardShell>();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    // Scheme and host as the browser used them, trusted only from the Supervisor; XForwardedFor stays off so the
    // connection peer that IngressPeerGate checked is never replaced by a forwarded address.
    options.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Add(IngressPeerGate.SupervisorAddress);
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(durableConfiguration);
builder.Services.AddSingleton(configurationStore);
builder.Services.AddSingleton<IIncidentReadStore>(new SqliteIncidentReadStore(databasePath));
builder.Services.AddSignalR();
builder.Services.AddSingleton(HomeAssistantEventNormalizer.CreateFromSnapshots(cameraSnapshots));
builder.Services.AddSingleton<LiveStateService>();
builder.Services.AddSingleton(new SqliteAuditWriter(databasePath));
builder.Services.AddSingleton<InMemoryAuditWriter>();
builder.Services.AddSingleton<IAuditWriter, CompositeAuditWriter>();
builder.Services.AddSingleton<MediaOutcomeAuditDispatcher>();
builder.Services.AddHostedService(services => services.GetRequiredService<MediaOutcomeAuditDispatcher>());
if (startupMode is DashboardMode.Live)
{
    builder.Services.AddSingleton<IAlarmCommandPort>(services => new HomeAssistantAlarmCommandPort(
        services.GetRequiredService<IHttpClientFactory>().CreateClient("home-assistant-media"),
        services.GetRequiredService<IDashboardConfigurationStore>()));
    builder.Services.AddSingleton<IAlarmStateStore>(new SqliteAlarmStateStore(databasePath));
    builder.Services.AddSingleton<IAlarmCommandJournal>(new SqliteAlarmCommandJournal(databasePath));
    builder.Services.AddSingleton<ISafetyAuditGapWriter>(new SqliteSafetyAuditGapWriter(databasePath));
    builder.Services.AddSingleton<IAlarmSafetyJournal>(new PreallocatedAlarmSafetyJournal(
        Path.Combine(dataDirectory, "alarm-safety.jsonl"), 32));
}
else
{
    // Demo and setup never register the Home Assistant command port, so no alarm path, worker included, can
    // command anything real, and demo alarm evidence stays in-process instead of entering the durable journals.
    builder.Services.AddSingleton<DemoAlarmCommandPort>();
    builder.Services.AddSingleton<IAlarmCommandPort>(services => services.GetRequiredService<DemoAlarmCommandPort>());
    builder.Services.AddSingleton<IAlarmStateStore>(new InMemoryAlarmStateStore());
    builder.Services.AddSingleton<IAlarmCommandJournal>(new InMemoryAlarmCommandJournal());
    builder.Services.AddSingleton<ISafetyAuditGapWriter>(new InMemorySafetyAuditGapWriter());
    builder.Services.AddSingleton<IAlarmSafetyJournal>(new InMemoryAlarmSafetyJournal());
}
var keyPath = Path.Combine(dataDirectory, "push-protection.key");
if (!File.Exists(keyPath))
{
    await File.WriteAllBytesAsync(keyPath, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
}
builder.Services.AddSingleton(new SqlitePushSubscriptionStore(
    databasePath, new AesGcmSecretProtector(await File.ReadAllBytesAsync(keyPath)), 128));
builder.Services.AddSingleton<IPushTestDeliveryPort, FailClosedPushTestDeliveryPort>();
builder.Services.AddSingleton<AlarmApiRuntime>();
// Count, allowed set and capacity derive from the effective snapshot; later publications re-apply them through the
// publication seam. Snapshot-only tiles take no media session (they read the shared snapshot cache), so sessions are
// held only for the main view and live tiles; each viewer can hold at most one per camera.
var configuredCameraIds = cameraSnapshots.Current.Cameras.Select(camera => camera.Id).ToArray();
// Setup mode has no cameras at all; the broker still needs a positive capacity (no session can be created anyway).
var mediaBroker = new BoundedMediaSessionBroker(
    configuredCameraIds,
    capacity: Math.Max(1, configuredCameraIds.Length * LegacyCameraWorld.MaximumConcurrentViewers),
    TimeProvider.System);
builder.Services.AddSingleton(mediaBroker);
var snapshotOwnership = new SnapshotStorageOwnership(Path.Combine(dataDirectory, "snapshots"));
builder.Services.AddSingleton(snapshotOwnership);
builder.Services.AddSingleton(new OpaqueSnapshotStore(snapshotOwnership));
builder.Services.AddSingleton<IBackendMaintenanceTask>(new SqliteBackendMaintenanceTask(
    databasePath, snapshotOwnership, mediaBroker));
builder.Services.AddSingleton(new BackendCapacityDiagnostics(databasePath, mediaBroker));
builder.Services.AddSingleton<BackendMaintenanceCoordinator>();
builder.Services.AddHostedService<BackendMaintenanceWorker>();
builder.Services.AddHostedService<AlarmRecoveryWorker>();
builder.Services.AddHostedService<AlarmCycleWorker>();
var homeAssistantApiBase = builder.Configuration["Dashboard:HomeAssistant:ApiBaseUri"] ?? "http://supervisor/core/api/";
var supervisorToken = builder.Configuration["SUPERVISOR_TOKEN"] ?? Environment.GetEnvironmentVariable("SUPERVISOR_TOKEN");
var homeAssistantSocketUri = new Uri(
    builder.Configuration["Dashboard:HomeAssistant:MediaWebSocketUri"] ?? "ws://supervisor/core/websocket");
if (!string.IsNullOrWhiteSpace(supervisorToken))
{
    builder.Services.AddSingleton<IHomeAssistantUserDirectory>(
        new SupervisorHomeAssistantUserDirectory(homeAssistantSocketUri, supervisorToken));
    builder.Services.AddSingleton<IIngressRoleResolver, CachedIngressRoleResolver>();
}
else
{
    builder.Services.AddSingleton<IIngressRoleResolver, RejectingIngressRoleResolver>();
}
builder.Services.AddHttpClient("home-assistant-media", client =>
    {
        client.BaseAddress = new Uri(homeAssistantApiBase);
        client.Timeout = TimeSpan.FromSeconds(70);
        if (!string.IsNullOrWhiteSpace(supervisorToken)) client.DefaultRequestHeaders.Authorization = new("Bearer", supervisorToken);
    })
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IHomeAssistantMediaCommands>(services => new HomeAssistantMediaCommands(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("home-assistant-media"),
    homeAssistantSocketUri,
    supervisorToken));
builder.Services.AddSingleton(services => new HomeAssistantMediaTransport(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("home-assistant-media"),
    services.GetRequiredService<TimeProvider>(), services.GetRequiredService<IHomeAssistantMediaCommands>(), mediaOptions,
    (cameraId, token) => services.GetRequiredService<LiveStateService>().HasRecentActivityAsync(cameraId, token),
    cameraSnapshots));
// Admin role pickers read bounded entity metadata through the same supervisor-authorized client; the demo
// refusal lives at the endpoint, so a demo process never reaches Home Assistant even for reads.
builder.Services.AddSingleton<IHomeAssistantEntityDiscovery>(services => new HomeAssistantEntityDiscovery(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("home-assistant-media")));
if (startupMode is DashboardMode.Live)
{
    builder.Services.AddSingleton<IAllowlistedMediaTransport>(services => services.GetRequiredService<HomeAssistantMediaTransport>());
}
else
{
    // Demo and setup media comes from locally generated frames; the Home Assistant transport above stays dormant
    // (it is still constructed for endpoints that inject the concrete type, but nothing routes media through it).
    builder.Services.AddSingleton<DemoMediaTransport>();
    builder.Services.AddSingleton<IAllowlistedMediaTransport>(services => services.GetRequiredService<DemoMediaTransport>());
}
builder.Services.AddSingleton<ISnapshotScaler, SkiaSnapshotScaler>();
builder.Services.AddSingleton(services => new SnapshotCache(
    services.GetRequiredService<IAllowlistedMediaTransport>(), services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<ISnapshotScaler>(), cameraSnapshots));
builder.Services.AddHostedService<SnapshotCacheRefresher>();
var hlsBroker = new HlsManifestBroker(Math.Max(1, configuredCameraIds.Length));
builder.Services.AddSingleton(hlsBroker);
builder.Services.AddHostedService<MediaCleanupWorker>();
if (startupMode is DashboardMode.Live)
{
    builder.Services.AddSingleton<IMediaSourceAdapter>(services => new AllowlistedMediaSourceAdapter(
        services.GetRequiredService<IAllowlistedMediaTransport>(), services.GetRequiredService<TimeProvider>(), cameraSnapshots));
    builder.Services.AddSingleton(cameraRuntime!);
    builder.Services.AddSingleton<ICameraConfigurationPublication>(services => new CameraRuntimePublisher(
        services.GetRequiredService<SqliteRevisionedConfigurationStore>(),
        services.GetRequiredService<EffectiveCameraRuntime>(),
        services.GetRequiredService<BoundedMediaSessionBroker>(),
        services.GetRequiredService<HlsManifestBroker>()));
}
else
{
    builder.Services.AddSingleton<IMediaSourceAdapter, DemoMediaSourceAdapter>();
    builder.Services.AddSingleton<ICameraConfigurationPublication, NullCameraConfigurationPublication>();
}
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("media-create", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 16,
                QueueLimit = 0,
                Window = TimeSpan.FromMinutes(1),
                AutoReplenishment = true,
            }));
    options.AddPolicy("commands", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            // Routing ignores case and a trailing slash, so the key must too or a variant path gets a fresh allowance.
            $"{context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous"}:{context.Request.Path.Value?.TrimEnd('/').ToLowerInvariant()}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 2,
                QueueLimit = 0,
                Window = TimeSpan.FromMinutes(1),
                AutoReplenishment = true,
            }));
});

var app = builder.Build();

// Contract order: the peer gate first (only the Supervisor is served), then scheme/host as the browser saw them, then the
// ingress path base, then the shell (before the static files, which would serve the raw index.html), static files, the
// identity/origin/CSRF gate for /api and /hubs, and the rate limiter, which partitions on the identity set by the gate.
app.UseMiddleware<IngressPeerGate>();
app.UseForwardedHeaders();
app.UseMiddleware<IngressPathBase>();
app.UseMiddleware<DashboardShellMiddleware>();
// Precompressed siblings are served when accepted, fingerprinted framework files are immutable, the rest revalidates.
app.UseMiddleware<StaticAssetNegotiation>();
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = StaticAssetNegotiation.CreateContentTypes(),
    OnPrepareResponse = StaticAssetNegotiation.PrepareResponse,
});
app.UseMiddleware<DashboardSecurityMiddleware>();
app.UseRateLimiter();

app.MapGet("/healthz", async (CancellationToken cancellationToken) =>
{
    try
    {
        await using var healthDatabase = DashboardDbContext.Create(databasePath);
        return await healthDatabase.Database.CanConnectAsync(cancellationToken)
            ? Results.Ok(new { status = "healthy" })
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
    catch
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});

app.MapGet("/api/v1/bootstrap", async (
    HttpContext context,
    DashboardDisplay dashboardDisplay,
    IDashboardConfigurationStore store,
    DashboardModeState dashboardMode,
    IEffectiveCameraSnapshotSource cameraWorld,
    AlarmApiRuntime alarm,
    LiveStateService liveState,
    CancellationToken cancellationToken) =>
{
    RevisionedConfiguration configuration;
    try
    {
        configuration = await store.ReadAsync(cancellationToken);
    }
    catch (UnknownConfigurationSchemaException)
    {
        return Results.Json(new { error = "configuration-schema-unsupported" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (InvalidDataException)
    {
        return Results.Json(new { error = "configuration-unreadable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var live = await liveState.BootstrapAsync(cancellationToken);
    // One snapshot read serves the whole response: catalog identity and enablement cannot mix revisions.
    var world = cameraWorld.Current;
    var isAdministrator = context.User.IsInRole("Administrator");
    return Results.Ok(new
    {
        apiVersion = "v1",
        mode = dashboardMode.Mode.ToString().ToLowerInvariant(),
        stateSequence = live.Sequence,
        configurationRevision = configuration.Revision,
        activeConfigurationRevision = world.DurableRevision,
        cameras = dashboardMode.CatalogFor(world).Select(camera => new
        {
            camera.Id,
            camera.Name,
            camera.Provider,
            camera.PrimaryEligible,
            camera.IsDefaultPrimary,
            camera.PersistentLive,
            enabled = world.FindCamera(camera.Id)?.Enabled ?? false,
        }),
        display = new { name = dashboardDisplay.Name, icon = dashboardDisplay.Icon },
        identity = new
        {
            userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier),
            role = isAdministrator ? "administrator" : "user",
            capabilities = new
            {
                monitor = true,
                manageThisInstallation = true,
                manageOwnPushSubscription = true,
                operateAlarm = isAdministrator,
                manageGlobalConfiguration = isAdministrator,
                manageOtherInstallations = isAdministrator,
                viewSensitiveDiagnostics = isAdministrator,
                viewFullAudit = isAdministrator,
            },
        },
        capabilities = new
        {
            globalAlarm = configuration.Configuration.EnabledSirens.Count > 0,
            pushEnrollment = true,
        },
        health = new
        {
            process = "healthy",
            homeAssistant = "unknown",
            cameraSources = "unknown",
            mediaDelivery = "unknown",
            storage = "unknown",
        },
        activeIncident = (object?)null,
        alarm = new { state = alarm.Phase.ToString().ToLowerInvariant() },
    });
});
app.MapGet("/api/v1/cameras", async (
    IDashboardConfigurationStore store,
    DashboardModeState dashboardMode,
    IEffectiveCameraSnapshotSource cameraWorld,
    CancellationToken cancellationToken) =>
{
    try
    {
        // The read keeps this surface failing closed on an unreadable row, exactly like the bootstrap.
        await store.ReadAsync(cancellationToken);
    }
    catch (UnknownConfigurationSchemaException)
    {
        return Results.Json(new { error = "configuration-schema-unsupported" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (InvalidDataException)
    {
        return Results.Json(new { error = "configuration-unreadable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var world = cameraWorld.Current;
    return Results.Ok(dashboardMode.CatalogFor(world).Select(camera => new
    {
        camera.Id,
        camera.Name,
        camera.Provider,
        camera.PrimaryEligible,
        camera.IsDefaultPrimary,
        camera.PersistentLive,
        enabled = world.FindCamera(camera.Id)?.Enabled ?? false,
    }));
});
app.MapGet("/api/v1/state/resync", async (long? afterSequence, LiveStateService liveState,
    CancellationToken cancellationToken) =>
    Results.Ok(await liveState.ResyncAsync(afterSequence ?? 0, cancellationToken)));
app.MapGet("/api/v1/incidents", async (
    int? page,
    int? pageSize,
    string? cameraId,
    SecurityActivity? activity,
    IIncidentReadStore incidents,
    TimeProvider timeProvider,
    CancellationToken cancellationToken) =>
{
    try
    {
        var items = await incidents.QueryAsync(
            new IncidentQuery(timeProvider.GetUtcNow(), page ?? 0, pageSize ?? 50, cameraId, activity),
            cancellationToken);
        return Results.Ok(new { items, retentionDays = 7, page = page ?? 0, pageSize = pageSize ?? 50 });
    }
    catch (ArgumentOutOfRangeException)
    {
        return Results.BadRequest();
    }
});
app.MapGet("/api/v1/incidents/{incidentId:guid}", async (
    Guid incidentId,
    IIncidentReadStore incidents,
    CancellationToken cancellationToken) =>
    await incidents.GetAsync(incidentId, cancellationToken) is { } incident
        ? Results.Ok(incident)
        : Results.NotFound());
app.MapGet("/api/v1/incidents/{incidentId:guid}/snapshots/{snapshotId}", async (
    Guid incidentId,
    string snapshotId,
    OpaqueSnapshotStore snapshots,
    CancellationToken cancellationToken) =>
{
    if (!Guid.TryParseExact(snapshotId, "N", out _))
    {
        return Results.NotFound();
    }

    await using var db = DashboardDbContext.Create(databasePath);
    var incidentExists = await db.Incidents.AsNoTracking().AnyAsync(
        incident => incident.Id == incidentId,
        cancellationToken);
    var isBound = incidentExists && await db.Snapshots.AsNoTracking().AnyAsync(
        snapshot => snapshot.Id == snapshotId && snapshot.IncidentId == incidentId,
        cancellationToken);
    if (!isBound)
    {
        return Results.NotFound();
    }

    try
    {
        var content = await snapshots.ReadAsync(snapshotId, cancellationToken);
        if (content.Length < 3 || content[0] != 0xff || content[1] != 0xd8 || content[2] != 0xff)
        {
            return Results.NotFound();
        }
        return Results.File(content, "image/jpeg");
    }
    catch (Exception exception) when (exception is ArgumentException or InvalidDataException or IOException)
    {
        return Results.NotFound();
    }
});
app.MapGet("/api/v1/admin/diagnostics", (HttpContext context) => context.User.IsInRole("Administrator")
    ? Results.Ok(new { status = "available" })
    : Results.StatusCode(StatusCodes.Status403Forbidden));
app.MapGet("/api/v1/diagnostics", async (HttpContext context, BackendCapacityDiagnostics capacity) =>
    context.User.IsInRole("Administrator")
        ? Results.Ok(new
        {
            process = "healthy",
            homeAssistant = "unknown",
            cameraSources = "unknown",
            mediaDelivery = "unknown",
            storage = await capacity.ReadAsync(context.RequestAborted),
            remoteIngress = "unknown",
        })
        : Results.StatusCode(StatusCodes.Status403Forbidden));
app.MapGet("/api/v1/audit", async (HttpContext context, SqliteAuditWriter auditWriter) =>
    context.User.IsInRole("Administrator")
        ? Results.Ok(new { items = await auditWriter.ReadLatestAsync(100, context.RequestAborted), limit = 100 })
        : Results.StatusCode(StatusCodes.Status403Forbidden));
app.MapPost("/api/v1/alarm/intents", async (
    HttpContext context,
    AlarmApiRuntime alarm,
    IAuditWriter auditWriter,
    TimeProvider timeProvider) =>
    {
        if (!context.User.IsInRole("Administrator"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        ProtectedActionResult<AlarmActivationIntent?> protectedIntent;
        try
        {
            protectedIntent = await new ProtectedActionExecutor(auditWriter, null).ExecuteAsync(
                AuditEnvelopeFactory.Create(
                    context, "alarm-intent", "global-alarm", "attempted", timeProvider.GetUtcNow()),
                () => alarm.CreateIntentAsync(context.RequestAborted), false, context.RequestAborted);
        }
        catch (UnknownConfigurationSchemaException)
        {
            // New activation is unsafe while the durable configuration cannot be read; Stop never reads it.
            return Results.Conflict(new { error = "configuration-schema-unsupported" });
        }
        catch (InvalidDataException)
        {
            return Results.Conflict(new { error = "configuration-unreadable" });
        }

        if (protectedIntent.Outcome is ProtectedActionOutcome.AuditUnavailable)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var intent = protectedIntent.Value;
        if (intent is null)
        {
            return Results.Conflict(new { error = "no-verified-sirens-enabled" });
        }
        return Results.Ok(new
        {
            intentId = intent.Id,
            expiresAt = intent.ExpiresAt,
            enabledSirens = intent.EnabledSirens,
        });
    })
    .RequireRateLimiting("commands");
app.MapPost("/api/v1/alarm/confirm", async (
    HttpContext context,
    AlarmConfirmRequest request,
    AlarmApiRuntime alarm,
    IAuditWriter auditWriter,
    TimeProvider timeProvider) =>
{
    if (!context.User.IsInRole("Administrator"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    await auditWriter.WriteAsync(AuditEnvelopeFactory.Create(
        context, "alarm-confirm", "global-alarm", "attempted", timeProvider.GetUtcNow()));
    return await alarm.ConfirmAsync(request.IntentId, CancellationToken.None)
        ? Results.Ok(new { state = alarm.Phase.ToString().ToLowerInvariant() })
        : Results.Conflict(new { error = "invalid-or-expired-intent" });
}).RequireRateLimiting("commands");
app.MapGet("/api/v1/alarm", (AlarmApiRuntime alarm) =>
    Results.Ok(new { state = alarm.Phase.ToString().ToLowerInvariant() }));
app.MapPost("/api/v1/alarm/stop", async (
    HttpContext context,
    AlarmApiRuntime alarm,
    IAuditWriter auditWriter,
    IAlarmSafetyJournal safetyJournal,
    TimeProvider timeProvider) =>
{
    if (!context.User.IsInRole("Administrator"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var envelope = AuditEnvelopeFactory.Create(
        context, "alarm-stop", "global-alarm", "attempted", timeProvider.GetUtcNow());
    var result = await new ProtectedActionExecutor(auditWriter, safetyJournal).ExecuteAsync(
        envelope,
        async () =>
        {
            await alarm.StopAsync(CancellationToken.None);
            return alarm.Phase;
        },
        isStop: true,
        CancellationToken.None);
    return Results.Ok(new
    {
        state = result.Value.ToString().ToLowerInvariant(),
        audit = result.Outcome.ToString().ToLowerInvariant(),
    });
});
app.MapPost("/api/v1/media/sessions", async (HttpContext context, MediaSessionRequest request,
    BoundedMediaSessionBroker broker, IAuditWriter auditWriter, TimeProvider timeProvider) =>
    {
        try
        {
            var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
            var result = await new ProtectedActionExecutor(auditWriter, null).ExecuteAsync(
                AuditEnvelopeFactory.Create(
                    context, "media-create", request.CameraId, "attempted", timeProvider.GetUtcNow()),
                () => ValueTask.FromResult(broker.Create(request.CameraId, actor)),
                false, context.RequestAborted);
            return result.Value is null
                ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(new { Path = context.Request.PathBase + result.Value.Path, result.Value.ExpiresAt });
        }
        catch (ArgumentException)
        {
            return Results.BadRequest();
        }
        catch (InvalidOperationException)
        {
            // Every media session is in use. This is a capacity condition, not a server fault.
            return Results.Json(
                new { error = "All media sessions are in use by other viewers. Try again shortly." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    })
    .RequireRateLimiting("media-create");
app.MapGet("/api/v1/media/sessions/{sessionId}", async (HttpContext context, string sessionId, bool? snapshot,
    BoundedMediaSessionBroker broker, IMediaSourceAdapter source, IAuditWriter auditWriter,
    MediaOutcomeAuditDispatcher outcomeAudit, TimeProvider timeProvider, HlsManifestBroker hls, IAllowlistedMediaTransport transport,
    SnapshotCache snapshots) =>
{
    var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (!broker.TryResolve(sessionId, actor, out var session))
    {
        return Results.NotFound();
    }

    try
    {
        await auditWriter.WriteAsync(
            AuditEnvelopeFactory.Create(
                context, "media-fetch-attempt", session!.CameraId, "attempted", timeProvider.GetUtcNow()),
            context.RequestAborted);
    }
    catch
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    MediaPayload? payload;
    try
    {
        if (snapshot is true)
        {
            var image = await snapshots.GetAsync(session!.CameraId, null, context.RequestAborted);
            payload = image is null ? null : new(image.Content, image.ContentType,
                CameraSecurityDashboard.Domain.Media.MediaDeliveryKind.Snapshot, null, image.ObservedAt, true);
        }
        else
        {
            payload = await source.FetchAsync(session!.CameraId, context.RequestAborted);
            if (payload?.ResourceBasePath is not null && context.Request.Query.Count > 0 && transport is HomeAssistantMediaTransport core)
            {
                var query = HomeAssistantMediaTransport.ValidateBlockingQuery(context.Request.Query);
                var reloaded = await core.FetchResourceAsync(payload.ResourceBasePath, context.RequestAborted, query);
                payload = reloaded is null ? null : payload with { Content = reloaded.Content };
            }
        }
    }
    catch
    {
        _ = outcomeAudit.TryRecord(AuditEnvelopeFactory.Create(
            context, "media-fetch-outcome", session!.CameraId, "failed", timeProvider.GetUtcNow()));
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    if (payload is null)
    {
        _ = outcomeAudit.TryRecord(AuditEnvelopeFactory.Create(
            context, "media-fetch-outcome", session!.CameraId, "unavailable", timeProvider.GetUtcNow()));
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    _ = outcomeAudit.TryRecord(AuditEnvelopeFactory.Create(
        context, "media-fetch-outcome", session!.CameraId, "available", timeProvider.GetUtcNow()));
    var truth = CameraSecurityDashboard.Domain.Media.MediaTruth.Evaluate(
        timeProvider.GetUtcNow(), payload.HeartbeatAt, payload.SnapshotAt, payload.SourceKnown);
    context.Response.Headers["X-Media-State"] = truth.ToString().ToLowerInvariant();
    context.Response.Headers["X-Media-Delivery"] = payload.Delivery.ToString().ToLowerInvariant();
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
    context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
    if (payload.ResourceBasePath is not null)
    {
        try
        {
            var manifest = hls.Rewrite(sessionId, payload.ResourceBasePath, System.Text.Encoding.UTF8.GetString(payload.Content), context.Request.PathBase);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Media-State"] = "reconnecting";
            return Results.File(System.Text.Encoding.UTF8.GetBytes(manifest), payload.ContentType);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Media-Observed-At"] = payload.SnapshotAt?.ToString("O");
    if (payload.SnapshotAt is { } observedAt)
    {
        context.Response.Headers["X-Snapshot-Age"] = Program.SnapshotAgeSeconds(timeProvider, observedAt);
    }
    return Results.File(payload.Content, payload.ContentType);
});
// Snapshot-only tiles: the shared last-good snapshot, no media session. A stale image keeps its true age; only the most
// recent image of each camera at the full size or the tile width is kept. The ETag lets a browser revalidate cheaply.
app.MapGet("/api/v1/cameras/{cameraId}/snapshot", async (HttpContext context, string cameraId, int? width,
    DashboardModeState dashboardMode, IAuditWriter auditWriter, TimeProvider timeProvider, SnapshotCache snapshots) =>
{
    if (dashboardMode.FindCamera(cameraId) is null || width is not (null or Program.TileSnapshotWidth))
    {
        return Results.NotFound();
    }

    try
    {
        await auditWriter.WriteAsync(
            AuditEnvelopeFactory.Create(context, "media-fetch-attempt", cameraId, "attempted", timeProvider.GetUtcNow()),
            context.RequestAborted);
    }
    catch
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    var image = await snapshots.GetAsync(cameraId, width, context.RequestAborted);
    if (image is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    context.Response.Headers.CacheControl = "private, no-cache";
    context.Response.Headers.ETag = image.ETag;
    context.Response.Headers["X-Media-Observed-At"] = image.ObservedAt.ToString("O");
    context.Response.Headers["X-Snapshot-Age"] = Program.SnapshotAgeSeconds(timeProvider, image.ObservedAt);
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
    context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
    if (context.Request.Headers.IfNoneMatch.Any(value => value == image.ETag)) return Results.StatusCode(StatusCodes.Status304NotModified);
    return Results.File(image.Content, image.ContentType);
});
app.MapGet("/api/v1/media/sessions/{sessionId}/assets/{resourceId}", async (HttpContext context,
    string sessionId, string resourceId, BoundedMediaSessionBroker broker, HlsManifestBroker hls,
    HomeAssistantMediaTransport transport, IAuditWriter auditWriter, TimeProvider clock) =>
{
    var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (!broker.TryResolve(sessionId, actor, out _) || !hls.TryResolve(sessionId, resourceId, out var path)) return Results.NotFound();
    try
    {
        await auditWriter.WriteAsync(AuditEnvelopeFactory.Create(context, "media-resource-fetch", "opaque-session", "attempted", clock.GetUtcNow()), context.RequestAborted);
        var query = HomeAssistantMediaTransport.ValidateBlockingQuery(context.Request.Query);
        var payload = await transport.FetchResourceAsync(path!, context.RequestAborted, query);
        if (payload is null || !broker.TryResolve(sessionId, actor, out _)) return Results.NotFound();
        var bytes = payload.Content;
        if (payload.ContentType == "application/vnd.apple.mpegurl")
            bytes = System.Text.Encoding.UTF8.GetBytes(hls.Rewrite(sessionId, path!, System.Text.Encoding.UTF8.GetString(bytes), context.Request.PathBase));
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        return Results.File(bytes, payload.ContentType);
    }
    catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or HttpRequestException or OperationCanceledException)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});
app.MapPost("/api/v1/media/sessions/{sessionId}/renew", async (HttpContext context, string sessionId,
    BoundedMediaSessionBroker broker, DashboardModeState dashboardMode, IAuditWriter auditWriter, TimeProvider clock) =>
{
    var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (!broker.TryResolve(sessionId, actor, out var session) ||
        dashboardMode.FindCamera(session!.CameraId) is not { Provider: not CameraSecurityDashboard.Domain.Cameras.CameraProvider.Ring })
        return Results.NotFound();
    await auditWriter.WriteAsync(AuditEnvelopeFactory.Create(context, "media-renew", session!.CameraId, "attempted", clock.GetUtcNow()), context.RequestAborted);
    return Results.Ok(new { expiresAt = broker.Renew(sessionId, actor) });
}).RequireRateLimiting("commands");
app.MapPost("/api/v1/media/sessions/{sessionId}/activate", async (HttpContext context, string sessionId,
    RingActivationRequest request, BoundedMediaSessionBroker broker, HomeAssistantMediaTransport transport,
    IAuditWriter auditWriter, TimeProvider clock) =>
{
    var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (!broker.TryResolve(sessionId, actor, out var session)) return Results.NotFound();
    if (!request.Confirmed) return Results.BadRequest();
    await auditWriter.WriteAsync(AuditEnvelopeFactory.Create(context, "ring-activate", session!.CameraId, "attempted", clock.GetUtcNow()), context.RequestAborted);
    return await transport.ActivateRingAsync(session.CameraId, context.RequestAborted)
        ? Results.NoContent() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
}).RequireRateLimiting("commands");
app.MapPost("/api/v1/media/sessions/{sessionId}/restart", async (HttpContext context, string sessionId,
    BoundedMediaSessionBroker broker, HomeAssistantMediaTransport transport, LiveStateService live,
    IAuditWriter auditWriter, TimeProvider clock) =>
{
    var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    if (!broker.TryResolve(sessionId, actor, out var session) ||
        !await live.HasRecentActivityAsync(session!.CameraId, context.RequestAborted)) return Results.NotFound();
    await auditWriter.WriteAsync(AuditEnvelopeFactory.Create(context, "ring-restart", session.CameraId, "attempted", clock.GetUtcNow()), context.RequestAborted);
    if (!await transport.RestartRingAsync(session.CameraId, context.RequestAborted)) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    return Results.Ok(new { expiresAt = broker.Renew(sessionId, actor) });
}).RequireRateLimiting("commands");
app.MapDelete("/api/v1/media/sessions/{sessionId}", async (HttpContext context, string sessionId,
    BoundedMediaSessionBroker broker, IAuditWriter auditWriter, TimeProvider timeProvider,
    HlsManifestBroker hls, HomeAssistantMediaTransport transport) =>
{
    var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    var result = await new ProtectedActionExecutor(auditWriter, null).ExecuteAsync(
        AuditEnvelopeFactory.Create(
            context, "media-release", "opaque-session", "attempted", timeProvider.GetUtcNow()),
        () => ValueTask.FromResult(broker.Release(sessionId, actor)), false, context.RequestAborted);
    if (result.Outcome is ProtectedActionOutcome.AuditUnavailable) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    if (result.Value) hls.Release(sessionId);
    await transport.CleanupAsync(broker.HasCamera, context.RequestAborted);
    return result.Value ? Results.NoContent() : Results.NotFound();
});
app.MapGet("/api/v1/configuration", async (HttpContext context, IDashboardConfigurationStore store) =>
{
    if (!context.User.IsInRole("Administrator"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    try
    {
        return Results.Ok(ToConfigurationView(await store.ReadAsync(context.RequestAborted)));
    }
    catch (UnknownConfigurationSchemaException)
    {
        return Results.Json(new { error = "configuration-schema-unsupported" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (InvalidDataException)
    {
        return Results.Json(new { error = "configuration-unreadable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});
app.MapPut("/api/v1/configuration", async (
    HttpContext context,
    IDashboardConfigurationStore store,
    DashboardModeState dashboardMode,
    ICameraConfigurationPublication publisher,
    IAuditWriter auditWriter,
    TimeProvider timeProvider) =>
{
    if (!context.User.IsInRole("Administrator"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    // Configuration persistence belongs to live mode. Demo and setup return an explicit refusal rather than
    // quietly writing somewhere a restart would forget.
    if (dashboardMode.Mode is not DashboardMode.Live)
    {
        return Results.Conflict(new { error = dashboardMode.Mode is DashboardMode.Demo ? "demo-mode" : "setup-mode" });
    }

    if (!context.Request.HasJsonContentType())
    {
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    }

    // The body is read by hand so a structurally incoherent document (the aggregate's constructor validation)
    // stays a client error instead of surfacing as a server fault.
    DashboardConfiguration? configuration;
    try
    {
        configuration = await context.Request.ReadFromJsonAsync<DashboardConfiguration>(context.RequestAborted);
    }
    catch (Exception exception) when (exception is JsonException or ArgumentException)
    {
        return Results.BadRequest();
    }

    if (configuration is null)
    {
        return Results.BadRequest();
    }

    // R1 pass 1: the admin HTTP surface stays enable-lists only. The camera inventory document is owned at the
    // in-process store seam until a later slice activates its editor and API, so carrying one is an explicit
    // refusal rather than a silent widening of this endpoint.
    if (configuration.CarriesInventoryExtensions)
    {
        return Results.BadRequest(new { error = "camera-inventory-not-accepted" });
    }

    var tag = context.Request.Headers.IfMatch.ToString();
    if (tag.Length < 3 || tag[0] != '"' || tag[^1] != '"' || !long.TryParse(tag[1..^1], out var revision))
    {
        return Results.BadRequest();
    }

    try
    {
        // Once an installation opted into inventory monitoring, the inventory owns camera enablement: a legacy
        // candidate that would change it is a named conflict, and a siren-only candidate updates sirens alone.
        var stored = await store.ReadAsync(context.RequestAborted);
        var contract = LegacyConfigurationWriteContract.Resolve(stored.Configuration, configuration);
        if (contract.Disposition is LegacyWriteDisposition.CameraEnablementManagedByInventory)
        {
            return Results.Conflict(new
            {
                error = "camera-enablement-managed-by-inventory",
                currentRevision = stored.Revision,
            });
        }

        var executor = new ProtectedActionExecutor(auditWriter, null);
        var envelope = AuditEnvelopeFactory.Create(
            context, "configuration-update", "global", "attempted", timeProvider.GetUtcNow());
        var update = await executor.ExecuteAsync(
            envelope,
            () => store.TryUpdateAsync(revision, contract.Resolved!, context.RequestAborted),
            isStop: false,
            context.RequestAborted);
        if (update.Outcome is ProtectedActionOutcome.AuditUnavailable)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        if (update.Value is ConfigurationUpdateResult.Conflict)
        {
            return Results.Conflict(new
            {
                expectedRevision = revision,
                currentRevision = (await store.ReadAsync(context.RequestAborted)).Revision,
            });
        }

        // Save first, then activate: the response says what is active, never pretending a committed revision is
        // live when publication kept the last-good world.
        var publication = await Program.ActivateCommittedAsync(context, publisher);

        // The work is already durable and active; the response read must not be lost to a client abort.
        var final = await store.ReadAsync(CancellationToken.None);
        return Results.Ok(new
        {
            revision = final.Revision,
            activeRevision = publication.ActiveRevision,
            applied = publication.Applied && publication.DurableRevision == final.Revision,
            configuration = ToConfigurationView(final).Configuration,
        });
    }
    catch (UnknownConfigurationSchemaException)
    {
        return Results.Conflict(new { error = "configuration-schema-unsupported" });
    }
    catch (InvalidDataException)
    {
        return Results.Conflict(new { error = "configuration-unreadable" });
    }
});

// An opted-in configuration presents its effective enabled camera ids on the legacy fields, so an old client sees
// and echoes truth; the stored document itself is never rewritten by a read.
static RevisionedConfiguration ToConfigurationView(RevisionedConfiguration current) =>
    current.Configuration is { EffectiveMonitoringMode: CameraMonitoringMode.Inventory, CameraInventory: { } inventory }
        ? new(current.Revision, new DashboardConfiguration(
            [.. inventory.Cameras.Where(camera => camera.Enabled).Select(camera => camera.Id)],
            current.Configuration.EnabledSirens,
            current.Configuration.SchemaVersion,
            inventory,
            current.Configuration.MonitoringMode))
        : current;

// The admin role pickers: explicit, bounded, read-only Home Assistant metadata. Nothing here fetches media,
// starts a stream, wakes a camera or calls a service, and a demo process never contacts Home Assistant at all.
app.MapGet("/api/v1/setup/entities", async (
    HttpContext context,
    string? role,
    string? search,
    DashboardModeState dashboardMode,
    IHomeAssistantEntityDiscovery discovery,
    CancellationToken cancellationToken) =>
{
    if (!context.User.IsInRole("Administrator"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    if (dashboardMode.Mode is DashboardMode.Demo)
    {
        return Results.Conflict(new { error = "demo-mode" });
    }

    if (!Program.TryMapSetupRole(role, out var domain))
    {
        return Results.BadRequest(new { error = "unsupported-role" });
    }

    var listing = await discovery.ListAsync(cancellationToken);
    if (listing is null)
    {
        // Saved and draft state stand; the pickers say the refresh did not happen instead of inventing data.
        return Results.Json(new { error = "discovery-unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    IEnumerable<DiscoveredEntity> entities = listing.Entities;
    if (domain is not null)
    {
        entities = entities.Where(entity => entity.Domain == domain);
    }

    if (!string.IsNullOrWhiteSpace(search))
    {
        entities = entities.Where(entity =>
            entity.EntityId.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            entity.Name.Contains(search, StringComparison.OrdinalIgnoreCase));
    }

    return Results.Ok(new
    {
        entities = entities.Select(entity => new
        {
            entityId = entity.EntityId,
            name = entity.Name,
            domain = entity.Domain,
            available = entity.Available,
            deviceClass = entity.DeviceClass,
        }),
        truncated = listing.Truncated,
    });
});
// The camera inventory surface reads and writes the durable store directly: a draft or activation saved from a
// setup process must survive the restart that composes the live host, and demo processes are refused outright.
app.MapGet("/api/v1/configuration/inventory", async (
    HttpContext context,
    DashboardModeState dashboardMode,
    IEffectiveCameraSnapshotSource cameraWorld,
    CancellationToken cancellationToken) =>
{
    if (!context.User.IsInRole("Administrator"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    if (dashboardMode.Mode is DashboardMode.Demo)
    {
        return Results.Conflict(new { error = "demo-mode" });
    }

    if (await durableConfiguration.TryReadRevisionAsync(cancellationToken) is null)
    {
        return Results.Ok(new
        {
            revision = 0L,
            activeRevision = 0L,
            monitoringMode = nameof(CameraMonitoringMode.Legacy),
            hasInventory = false,
            cameras = Array.Empty<object>(),
            sessionLimitedLiveCameraIds = Program.SessionLimitedLiveCameraIds(mediaOptions.RingStreamEntities),
        });
    }

    try
    {
        var stored = await durableConfiguration.ReadAsync(cancellationToken);
        return Results.Ok(new
        {
            revision = stored.Revision,
            activeRevision = cameraWorld.Current.DurableRevision,
            monitoringMode = stored.Configuration.EffectiveMonitoringMode.ToString(),
            hasInventory = stored.Configuration.CameraInventory is not null,
            cameras = Program.ToInventoryCameraPayload(stored.Configuration.CameraInventory),
            sessionLimitedLiveCameraIds = Program.SessionLimitedLiveCameraIds(mediaOptions.RingStreamEntities),
        });
    }
    catch (UnknownConfigurationSchemaException)
    {
        return Results.Json(new { error = "configuration-schema-unsupported" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (InvalidDataException)
    {
        return Results.Json(new { error = "configuration-unreadable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});
app.MapPut("/api/v1/configuration/inventory", async (
    HttpContext context,
    DashboardModeState dashboardMode,
    ICameraConfigurationPublication publisher,
    IAuditWriter auditWriter,
    TimeProvider timeProvider) =>
{
    if (!context.User.IsInRole("Administrator"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    if (dashboardMode.Mode is DashboardMode.Demo)
    {
        return Results.Conflict(new { error = "demo-mode" });
    }

    if (!context.Request.HasJsonContentType())
    {
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    }

    InventorySaveRequest? request;
    try
    {
        request = await context.Request.ReadFromJsonAsync<InventorySaveRequest>(context.RequestAborted);
    }
    catch (JsonException)
    {
        return Results.BadRequest();
    }

    // Only the literal mode names are monitoring modes: numeric strings ("0", "1", "7"), undefined values and
    // null are refused by name before anything is read or written.
    if (request?.Cameras is null || !Program.TryParseMonitoringModeName(request.MonitoringMode, out var requestedMode))
    {
        return Results.BadRequest(new { error = "unsupported-monitoring-mode" });
    }

    var tag = context.Request.Headers.IfMatch.ToString();
    if (tag.Length < 3 || tag[0] != '"' || tag[^1] != '"' || !long.TryParse(tag[1..^1], out var revision))
    {
        return Results.BadRequest();
    }

    // A host with no durable row is genuinely in setup. Only the admin's explicit Inventory activation may
    // create the first row — a draft save would flip the install live into the compiled legacy world on
    // restart, which nobody chose — and nothing durable is written before the whole candidate has validated
    // and the audit has authorized the write.
    var creating = await durableConfiguration.TryReadRevisionAsync(context.RequestAborted) is null;
    if (creating)
    {
        if (revision != 0)
        {
            return Results.Conflict(new { expectedRevision = revision, currentRevision = 0L });
        }

        if (requestedMode is not CameraMonitoringMode.Inventory)
        {
            return Results.Conflict(new { error = "setup-requires-activation" });
        }
    }

    try
    {
        RevisionedConfiguration? stored = creating ? null : await durableConfiguration.ReadAsync(context.RequestAborted);
        var knownIds = (stored?.Configuration.CameraInventory?.Cameras ?? [])
            .Select(camera => camera.Id)
            .ToHashSet(StringComparer.Ordinal);
        var cameras = new List<InventoryCamera>(request.Cameras.Count);
        foreach (var candidate in request.Cameras)
        {
            if (candidate is null)
            {
                return Results.BadRequest();
            }

            // Identity stays server-owned: a new camera gets a generated opaque id, and a submitted id must
            // name a camera the stored inventory already holds.
            string id;
            if (string.IsNullOrEmpty(candidate.Id))
            {
                id = Program.GenerateCameraId(knownIds);
            }
            else if (!knownIds.Contains(candidate.Id))
            {
                return Results.BadRequest(new { error = "camera-unknown-id", id = candidate.Id });
            }
            else
            {
                id = candidate.Id;
            }

            InventoryCamera camera;
            try
            {
                camera = new(
                    id,
                    candidate.DisplayName ?? "",
                    candidate.DisplayOrder,
                    candidate.Enabled,
                    Program.NormalizeReference(candidate.SnapshotEntityId),
                    Program.NormalizeReference(candidate.LiveEntityId),
                    Program.NormalizeReference(candidate.MotionEntityId),
                    Program.NormalizeReference(candidate.PersonEntityId),
                    Program.NormalizeReference(candidate.VehicleEntityId),
                    Program.NormalizeReference(candidate.DoorbellEntityId));
            }
            catch (Exception exception) when (exception is ArgumentException or ArgumentOutOfRangeException)
            {
                return Results.BadRequest(new { error = "camera-inventory-invalid", detail = exception.Message });
            }

            // Monitoring needs something to show: an enabled camera must hold a snapshot or a live reference.
            if (camera.Enabled && camera.SnapshotEntityId is null && camera.LiveEntityId is null)
            {
                return Results.BadRequest(new { error = "enabled-camera-needs-display-source", displayName = camera.DisplayName });
            }

            cameras.Add(camera);
        }

        CameraInventory inventory;
        try
        {
            inventory = new(cameras);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = "camera-inventory-invalid", detail = exception.Message });
        }

        // The legacy enable lists and sirens are carried exactly as stored: this surface never edits them.
        // The stored monitoring-mode marker is preserved for draft saves — a never-opted-in document keeps its
        // absent marker — while Inventory is the explicit opt-in and Legacy on an opted-in document is the
        // explicit revert back to the compiled world.
        // A first-row creation is always the Inventory opt-in (guarded above), so the stored-mode derivation
        // only dereferences the stored document on an installed host.
        var storedMode = requestedMode is CameraMonitoringMode.Inventory
            ? CameraMonitoringMode.Inventory
            : stored!.Configuration.EffectiveMonitoringMode is CameraMonitoringMode.Inventory
                ? CameraMonitoringMode.Legacy
                : stored.Configuration.MonitoringMode;
        var candidateConfiguration = new DashboardConfiguration(
            stored?.Configuration.EnabledCameras ?? [],
            stored?.Configuration.EnabledSirens ?? [],
            DashboardConfigurationSchema.CurrentVersion,
            inventory,
            storedMode);
        var executor = new ProtectedActionExecutor(auditWriter, null);
        var envelope = AuditEnvelopeFactory.Create(
            context, "configuration-inventory-update", "global", "attempted", timeProvider.GetUtcNow());
        // The first row is created atomically inside the audited action: create-if-absent of the complete
        // validated candidate, so audit failure or cancellation before the commit leaves no row at all, two
        // racing first activations commit exactly one, and no initialize/update window ever exists.
        var update = await executor.ExecuteAsync(
            envelope,
            () => creating
                ? durableConfiguration.TryCreateAsync(candidateConfiguration, context.RequestAborted)
                : durableConfiguration.TryUpdateAsync(revision, candidateConfiguration, context.RequestAborted),
            isStop: false,
            context.RequestAborted);
        if (update.Outcome is ProtectedActionOutcome.AuditUnavailable)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (update.Value is ConfigurationUpdateResult.Conflict)
        {
            return Results.Conflict(new
            {
                expectedRevision = revision,
                currentRevision = (await durableConfiguration.ReadAsync(context.RequestAborted)).Revision,
            });
        }

        var publication = await Program.ActivateCommittedAsync(context, publisher);
        var final = await durableConfiguration.ReadAsync(CancellationToken.None);
        return Results.Ok(new
        {
            revision = final.Revision,
            activeRevision = publication.ActiveRevision,
            applied = publication.Applied && publication.DurableRevision == final.Revision,
            monitoringMode = final.Configuration.EffectiveMonitoringMode.ToString(),
            hasInventory = final.Configuration.CameraInventory is not null,
            cameras = Program.ToInventoryCameraPayload(final.Configuration.CameraInventory),
            sessionLimitedLiveCameraIds = Program.SessionLimitedLiveCameraIds(mediaOptions.RingStreamEntities),
        });
    }
    catch (UnknownConfigurationSchemaException)
    {
        return Results.Conflict(new { error = "configuration-schema-unsupported" });
    }
    catch (InvalidDataException)
    {
        return Results.Conflict(new { error = "configuration-unreadable" });
    }
});
app.MapPost("/api/v1/configuration/inventory/import", async (
    HttpContext context,
    DashboardModeState dashboardMode,
    ICameraConfigurationPublication publisher,
    IEffectiveCameraSnapshotSource cameraWorld,
    IAuditWriter auditWriter,
    TimeProvider timeProvider) =>
{
    if (!context.User.IsInRole("Administrator"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    if (dashboardMode.Mode is DashboardMode.Demo)
    {
        return Results.Conflict(new { error = "demo-mode" });
    }

    // Import projects the installed legacy world; a setup process has no legacy configuration to project.
    if (dashboardMode.Mode is not DashboardMode.Live)
    {
        return Results.Conflict(new { error = "no-legacy-configuration" });
    }

    var tag = context.Request.Headers.IfMatch.ToString();
    if (tag.Length < 3 || tag[0] != '"' || tag[^1] != '"' || !long.TryParse(tag[1..^1], out var revision))
    {
        return Results.BadRequest();
    }

    try
    {
        var stored = await durableConfiguration.ReadAsync(context.RequestAborted);
        var draft = LegacyCameraWorld.ToDraftInventory(stored.Configuration.EnabledCameras, mediaOptions.RingStreamEntities);
        if (stored.Configuration.CameraInventory is { } existing)
        {
            // Importing twice is a no-op; an edited draft is never overwritten by a repeated import.
            if (existing.Cameras.SequenceEqual(draft.Cameras))
            {
                return Results.Ok(new
                {
                    revision = stored.Revision,
                    activeRevision = cameraWorld.Current.DurableRevision,
                    imported = false,
                    cameras = Program.ToInventoryCameraPayload(existing),
                    sessionLimitedLiveCameraIds = Program.SessionLimitedLiveCameraIds(mediaOptions.RingStreamEntities),
                });
            }

            return Results.Conflict(new { error = "inventory-already-present", currentRevision = stored.Revision });
        }

        // The draft keeps the stored monitoring mode: importing never activates anything.
        var candidateConfiguration = new DashboardConfiguration(
            stored.Configuration.EnabledCameras,
            stored.Configuration.EnabledSirens,
            DashboardConfigurationSchema.CurrentVersion,
            draft,
            stored.Configuration.MonitoringMode);
        var executor = new ProtectedActionExecutor(auditWriter, null);
        var envelope = AuditEnvelopeFactory.Create(
            context, "configuration-inventory-import", "global", "attempted", timeProvider.GetUtcNow());
        var update = await executor.ExecuteAsync(
            envelope,
            () => durableConfiguration.TryUpdateAsync(revision, candidateConfiguration, context.RequestAborted),
            isStop: false,
            context.RequestAborted);
        if (update.Outcome is ProtectedActionOutcome.AuditUnavailable)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (update.Value is ConfigurationUpdateResult.Conflict)
        {
            return Results.Conflict(new
            {
                expectedRevision = revision,
                currentRevision = (await durableConfiguration.ReadAsync(context.RequestAborted)).Revision,
            });
        }

        var publication = await Program.ActivateCommittedAsync(context, publisher);
        var final = await durableConfiguration.ReadAsync(CancellationToken.None);
        return Results.Ok(new
        {
            revision = final.Revision,
            activeRevision = publication.ActiveRevision,
            imported = true,
            cameras = Program.ToInventoryCameraPayload(final.Configuration.CameraInventory),
            sessionLimitedLiveCameraIds = Program.SessionLimitedLiveCameraIds(mediaOptions.RingStreamEntities),
        });
    }
    catch (UnknownConfigurationSchemaException)
    {
        return Results.Conflict(new { error = "configuration-schema-unsupported" });
    }
    catch (InvalidDataException)
    {
        return Results.Conflict(new { error = "configuration-unreadable" });
    }
});
app.MapPost("/api/v1/demo/exit", async (
    HttpContext context,
    DashboardModeState dashboardMode,
    AlarmApiRuntime alarm,
    IAuditWriter auditWriter,
    TimeProvider timeProvider) =>
{
    if (!context.User.IsInRole("Administrator"))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var executor = new ProtectedActionExecutor(auditWriter, null);
    var envelope = AuditEnvelopeFactory.Create(
        context, "demo-exit", "global", "attempted", timeProvider.GetUtcNow());
    var result = await executor.ExecuteAsync(
        envelope,
        async () =>
        {
            if (dashboardMode.Mode is not DashboardMode.Demo)
            {
                return false;
            }

            // The demo alarm is stopped through the demo port before the flip, so nothing is left sounding.
            await alarm.StopAsync(CancellationToken.None);
            return dashboardMode.TryExitDemo(timeProvider.GetUtcNow());
        },
        isStop: false,
        context.RequestAborted);
    if (result.Outcome is ProtectedActionOutcome.AuditUnavailable)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    return result.Value
        ? Results.Ok(new { mode = dashboardMode.Mode.ToString().ToLowerInvariant() })
        : Results.Conflict(new { error = "not-in-demo-mode" });
}).RequireRateLimiting("commands");
app.MapPost("/api/v1/push/subscriptions", async (HttpContext context, PushEnrollmentRequest request,
    SqlitePushSubscriptionStore store, IAuditWriter auditWriter, TimeProvider timeProvider) =>
{
    try
    {
        var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var installationId = Guid.NewGuid().ToString("N");
        var result = await new ProtectedActionExecutor(auditWriter, null).ExecuteAsync(
            AuditEnvelopeFactory.Create(
                context, "push-enroll", "installation", "attempted", timeProvider.GetUtcNow(), installationId),
            () => store.EnrollAsync(actor, installationId, request.InstallationName,
                request.Endpoint, context.RequestAborted), false, context.RequestAborted);
        return result.Value is null ? Results.StatusCode(503) : Results.Ok(result.Value);
    }
    catch (ArgumentException)
    {
        return Results.BadRequest();
    }
}).RequireRateLimiting("commands");
app.MapGet("/api/v1/push/subscriptions", async (
    HttpContext context,
    SqlitePushSubscriptionStore store) =>
{
    var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    return Results.Ok(new { items = await store.ListAsync(actor, false, context.RequestAborted) });
});
app.MapGet("/api/v1/admin/push/subscriptions", async (
    HttpContext context,
    SqlitePushSubscriptionStore store) =>
    context.User.IsInRole("Administrator")
        ? Results.Ok(new
        {
            items = await store.ListAsync(
                context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, true, context.RequestAborted),
        })
        : Results.StatusCode(StatusCodes.Status403Forbidden));
app.MapPost("/api/v1/push/subscriptions/{id:guid}/test", async (
    Guid id,
    HttpContext context,
    SqlitePushSubscriptionStore store,
    IPushTestDeliveryPort delivery,
    IAuditWriter auditWriter,
    TimeProvider timeProvider) =>
{
    var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    var endpoint = await store.GetEndpointForTestAsync(
        id, actor, context.User.IsInRole("Administrator"), context.RequestAborted);
    if (endpoint is null)
    {
        return Results.NotFound();
    }

    var execution = await new ProtectedActionExecutor(auditWriter, null).ExecuteAsync(
        AuditEnvelopeFactory.Create(
            context, "push-test", id.ToString("D"), "attempted", timeProvider.GetUtcNow()),
        () => delivery.SendTestAsync(endpoint, context.RequestAborted),
        false,
        context.RequestAborted);
    if (execution.Outcome is ProtectedActionOutcome.AuditUnavailable)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    var occurredAt = timeProvider.GetUtcNow();
    await store.RecordDeliveryAsync(id, occurredAt, execution.Value, context.RequestAborted);
    return Results.Ok(new
    {
        result = execution.Value.ToString().ToLowerInvariant(),
        lastDeliveryAt = occurredAt,
    });
}).RequireRateLimiting("commands");
app.MapDelete("/api/v1/push/subscriptions/{id:guid}", async (HttpContext context, Guid id,
    SqlitePushSubscriptionStore store, IAuditWriter auditWriter, TimeProvider timeProvider) =>
{
    var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    var result = await new ProtectedActionExecutor(auditWriter, null).ExecuteAsync(
        AuditEnvelopeFactory.Create(
            context, "push-revoke", id.ToString("D"), "attempted", timeProvider.GetUtcNow()),
        () => store.RevokeAsync(id, actor, context.User.IsInRole("Administrator"), context.RequestAborted),
        false, context.RequestAborted);
    if (result.Outcome is ProtectedActionOutcome.AuditUnavailable)
    {
        return Results.StatusCode(503);
    }

    return result.Value ? Results.NoContent() : Results.NotFound();
});
app.MapHub<StateHub>("/hubs/state");
app.MapFallback("/api/{**path}", () => Results.NotFound());
app.MapFallback("/hubs/{**path}", () => Results.NotFound());
app.MapFallback("{*path:nonfile}", (HttpContext context, DashboardShell shell) => shell.WriteAsync(context));

app.Run();

public partial class Program
{
    /// <summary>The width, in pixels, Home Assistant scales a rail tile's snapshot to.</summary>
    internal const int TileSnapshotWidth = 320;

    /// <summary>How long a committed save may wait on the publication gate before reporting applied=false.</summary>
    internal static readonly TimeSpan PostCommitActivationBound = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Activates the committed configuration under a host-owned token: once a CAS has committed, a client
    /// disconnect must not strand the revision inactive until the next save or restart. Publication performs
    /// no Home Assistant I/O, so the bound only caps the wait for the serialized publication gate; an expired
    /// bound stays visible as applied=false with the diverged active revision, exactly like any other
    /// publication failure, and is never a false applied success.
    /// </summary>
    internal static async Task<CameraRuntimePublication> ActivateCommittedAsync(
        HttpContext context,
        ICameraConfigurationPublication publisher)
    {
        using var activation = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        activation.CancelAfter(PostCommitActivationBound);
        try
        {
            return await publisher.PublishCommittedAsync(activation.Token);
        }
        catch (OperationCanceledException)
        {
            return new(false, 0,
                context.RequestServices.GetService<EffectiveCameraRuntime>()?.ActiveRevision ?? 0,
                [], "publication-cancelled");
        }
    }

    /// <summary>Maps a picker role to the Home Assistant domain it draws from; false refuses unknown roles.</summary>
    internal static bool TryMapSetupRole(string? role, out string? domain)
    {
        switch (role)
        {
            case null or "":
                domain = null;
                return true;
            case "snapshot" or "live":
                domain = InventoryCamera.MediaEntityDomain;
                return true;
            case "motion" or "person" or "vehicle" or "doorbell":
                domain = InventoryCamera.EventEntityDomain;
                return true;
            default:
                domain = null;
                return false;
        }
    }

    /// <summary>
    /// Accepts only the literal monitoring-mode names, case-insensitively. <see cref="Enum.TryParse"/> would
    /// also accept any numeric string ("0", "1", "7") and treat undefined numbers as values; a monitoring mode
    /// is a name the admin chose, never a number.
    /// </summary>
    internal static bool TryParseMonitoringModeName(string? value, out CameraMonitoringMode mode)
    {
        if (string.Equals(value, nameof(CameraMonitoringMode.Legacy), StringComparison.OrdinalIgnoreCase))
        {
            mode = CameraMonitoringMode.Legacy;
            return true;
        }

        if (string.Equals(value, nameof(CameraMonitoringMode.Inventory), StringComparison.OrdinalIgnoreCase))
        {
            mode = CameraMonitoringMode.Inventory;
            return true;
        }

        mode = default;
        return false;
    }

    /// <summary>
    /// Legacy camera ids whose live view exists only as a session-limited Ring stream. This is the
    /// deterministic, server-derived set the activation warning compares the draft against, so losing Ring
    /// live after activation is named without client vendor guessing; a legacy camera with no live path at all
    /// is excluded because activation loses it nothing.
    /// </summary>
    internal static string[] SessionLimitedLiveCameraIds(IReadOnlyDictionary<string, string> ringStreamEntities) =>
        [.. LegacyCameraWorld.Build(ringStreamEntities)
            .Where(camera => camera.LiveAccess is CameraLiveAccess.SessionLimited && camera.LiveEntityId is not null)
            .Select(camera => camera.Id)];

    /// <summary>A fresh opaque camera id outside <paramref name="taken"/>; the chosen id joins the set.</summary>
    internal static string GenerateCameraId(ISet<string> taken)
    {
        while (true)
        {
            var id = "camera-" + Guid.NewGuid().ToString("N")[..8];
            if (taken.Add(id))
            {
                return id;
            }
        }
    }

    /// <summary>Blank submitted references mean unbound; whitespace never reaches validation.</summary>
    internal static string? NormalizeReference(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>The camera rows every inventory response serves, one shape for GET, save and import.</summary>
    internal static object[] ToInventoryCameraPayload(CameraInventory? inventory) =>
        [.. (inventory?.Cameras ?? []).Select(camera => (object)new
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
        })];

    internal static string SnapshotAgeSeconds(TimeProvider clock, DateTimeOffset observedAt) =>
        Math.Max(0, (int)(clock.GetUtcNow() - observedAt).TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
