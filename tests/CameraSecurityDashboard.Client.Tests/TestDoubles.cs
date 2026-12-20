using System.Net;
using System.Text;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// Document bases the client must work under. Home Assistant Ingress serves the page below
/// <c>/api/hassio_ingress/&lt;token&gt;/</c>; a direct deployment serves it at the origin root.
/// </summary>
internal static class DocumentBases
{
    public const string Ingress = "https://ha.example.test/api/hassio_ingress/tok/";
    public const string LanIngress = "http://homeassistant.local:8123/api/hassio_ingress/tok/";
    public const string Root = "https://dashboard.test/";

    public static TheoryData<string> All => new() { Ingress, LanIngress, Root };

    /// <summary>The server's path prefix for a base: empty at the root, otherwise without a trailing slash.</summary>
    public static string PathBase(string baseAddress) => new Uri(baseAddress).AbsolutePath.TrimEnd('/');
}

/// <summary>Records every JS interop call. The CSRF cookie reader answers with <see cref="Token"/>.</summary>
internal sealed class JsCallRecorder : IJSRuntime
{
    public const string CsrfToken = "proof";

    public List<(string Identifier, object?[] Arguments)> Calls { get; } = [];

    public IEnumerable<string> Identifiers => Calls.Select(call => call.Identifier);

    /// <summary>The <c>dashboard_csrf</c> cookie value; <see langword="null"/> when the cookie is not set.</summary>
    public string? Token { get; set; } = CsrfToken;

    /// <summary>Observes each call as it happens, for tests that assert ordering against other events.</summary>
    public Action<string>? OnCall { get; set; }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public ValueTask<TValue> InvokeAsync<TValue>(
        string identifier,
        CancellationToken cancellationToken,
        object?[]? args)
    {
        Calls.Add((identifier, args ?? []));
        OnCall?.Invoke(identifier);
        object? value = identifier == "watchfloorSecurity.csrfToken" ? Token : default(TValue);
        return ValueTask.FromResult((TValue?)value!);
    }
}

internal sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) => Task.FromResult(respond(request));

    public static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}

/// <summary>
/// A navigation manager whose document base is configurable and which records every navigation,
/// resolving each target against the base exactly as the browser-backed manager does.
/// </summary>
internal sealed class RecordingNavigationManager : NavigationManager
{
    public RecordingNavigationManager(string baseUri, string uri) => Initialize(baseUri, uri);

    public List<Uri> Navigations { get; } = [];

    protected override void NavigateToCore(string uri, NavigationOptions options)
    {
        var target = ToAbsoluteUri(uri);
        Navigations.Add(target);
        Uri = target.AbsoluteUri;
        NotifyLocationChanged(isInterceptedLink: false);
    }
}

internal sealed class InMemoryPreferenceStore : IInstallationPreferenceStore
{
    private InstallationPreferences? _preferences;

    public ValueTask<InstallationPreferences?> LoadAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_preferences);

    public ValueTask SaveAsync(InstallationPreferences preferences, CancellationToken cancellationToken = default)
    {
        _preferences = preferences;
        return ValueTask.CompletedTask;
    }
}

/// <summary>An <see cref="IDashboardApi"/> whose bootstrap (and optionally hub) outcome is scripted by the test.</summary>
internal sealed class ScriptedDashboardApi(
    Func<DashboardBootstrap> bootstrap,
    Func<IAsyncDisposable>? connectLive = null,
    Func<bool>? exitDemo = null) : IDashboardApi
{
    public int BootstrapCalls { get; private set; }

    public int ExitDemoCalls { get; private set; }

    public Task<bool> ExitDemoAsync(CancellationToken cancellationToken = default)
    {
        ExitDemoCalls++;
        return Task.FromResult(exitDemo?.Invoke() ?? false);
    }

    public int LiveConnections { get; private set; }

    public int MediaOpens { get; private set; }

    public Task<DashboardBootstrap> GetBootstrapAsync(CancellationToken cancellationToken = default)
    {
        BootstrapCalls++;
        return Task.FromResult(bootstrap());
    }

    public Task<IAsyncDisposable> ConnectLiveAsync(
        Func<DashboardLiveEvent, Task> onEvent,
        CancellationToken cancellationToken = default)
    {
        LiveConnections++;
        return Task.FromResult(connectLive?.Invoke() ?? new NullResource());
    }

    public Task<IDashboardMediaLease> OpenMediaAsync(string cameraId, CancellationToken cancellationToken = default)
    {
        MediaOpens++;
        return Task.FromResult<IDashboardMediaLease>(new NullResource());
    }

    private sealed class NullResource : IDashboardMediaLease
    {
        public string Path => "/api/v1/media/sessions/fixture";

        public DateTimeOffset ExpiresAt => DateTimeOffset.UtcNow.AddMinutes(5);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
