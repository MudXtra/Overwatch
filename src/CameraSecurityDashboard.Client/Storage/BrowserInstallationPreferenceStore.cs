using System.Text.Json;
using CameraSecurityDashboard.Client.State;
using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.Services;

public sealed class BrowserInstallationPreferenceStore(IJSRuntime js) : IInstallationPreferenceStore
{
    private const string StorageKey = "watchfloor.preferences.v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async ValueTask<InstallationPreferences?> LoadAsync(CancellationToken cancellationToken = default)
    {
        var json = await js.InvokeAsync<string?>("localStorage.getItem", cancellationToken, StorageKey);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<InstallationPreferences>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public ValueTask SaveAsync(InstallationPreferences preferences, CancellationToken cancellationToken = default) =>
        js.InvokeVoidAsync("localStorage.setItem", cancellationToken, StorageKey,
            JsonSerializer.Serialize(preferences, JsonOptions));
}
