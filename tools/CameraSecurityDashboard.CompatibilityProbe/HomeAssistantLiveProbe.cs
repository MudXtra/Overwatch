using System.Net.Http.Headers;
using System.Text.Json;

namespace CameraSecurityDashboard.CompatibilityProbe;

public interface IHomeAssistantRegistryProbe
{
    Task<string> GetDeviceRegistryJsonAsync(string accessToken, CancellationToken cancellationToken);
}

public sealed class ProbeStageException(string stage, Exception innerException) :
    Exception("The compatibility probe failed at a sanitized stage boundary.", innerException)
{
    public string Stage { get; } = stage;
}

public sealed class HomeAssistantLiveProbe(
    HttpClient httpClient,
    IHomeAssistantRegistryProbe registryProbe,
    IHomeAssistantAuthenticationProbe authenticationProbe)
{
    public async Task<ProbeEvidence> CollectAsync(
        string accessToken,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        var configJson = await AtStageAsync(
            "metadata-config",
            () => ReadMetadataAsync("/api/config", accessToken, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var statesJson = await AtStageAsync(
            "metadata-states",
            () => ReadMetadataAsync("/api/states", accessToken, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var servicesJson = await AtStageAsync(
            "metadata-services",
            () => ReadMetadataAsync("/api/services", accessToken, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var deviceRegistryJson = await AtStageAsync(
            "device-registry",
            () => registryProbe.GetDeviceRegistryJsonAsync(accessToken, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        using var config = JsonDocument.Parse(configJson);
        using var states = JsonDocument.Parse(statesJson);
        using var services = JsonDocument.Parse(servicesJson);
        if (!config.RootElement.TryGetProperty("version", out var versionElement)
            || versionElement.GetString() is not { Length: > 0 } homeAssistantVersion)
        {
            throw new InvalidOperationException("Home Assistant did not return a version in the sanitized metadata contract.");
        }

        var integrations = AtStage(
            "integration-evidence",
            () => LiveEvidenceMapper.MapIntegrations(configJson, deviceRegistryJson));
        if (integrations.Any(integration => !integration.Available || integration.Version == "version not exposed"))
        {
            throw new InvalidOperationException("One or more required installed integration versions or capabilities could not be proven.");
        }

        var authentication = await AtStageAsync(
            "authentication",
            () => authenticationProbe.ProbeAsync(username, password, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        RequireAuthenticationEvidence("administrator-claim", authentication.AdministratorClaimPropagated);
        RequireAuthenticationEvidence("authenticated-websocket-closure", authentication.AuthenticatedWebSocketClosed);
        RequireAuthenticationEvidence("post-revocation-rejection", authentication.RevocationRejectedToken);

        return new ProbeEvidence(
            DateTimeOffset.UtcNow,
            homeAssistantVersion,
            integrations,
            AtStage("camera-mapping", () => LiveEvidenceMapper.MapCameras(states.RootElement, services.RootElement)),
            authentication);
    }

    private static T AtStage<T>(string stage, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (ProbeStageException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new ProbeStageException(stage, exception);
        }
    }

    private static async Task<T> AtStageAsync<T>(
        string stage,
        Func<Task<T>> action,
        CancellationToken callerCancellationToken)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ProbeStageException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException
            || !callerCancellationToken.IsCancellationRequested)
        {
            throw new ProbeStageException(stage, exception);
        }
    }

    private static void RequireAuthenticationEvidence(string stage, bool satisfied) =>
        AtStage(
            stage,
            () => satisfied
                ? true
                : throw new InvalidOperationException("The live Home Assistant authentication boundary did not satisfy the Slice 2A contract."));

    private async Task<string> ReadMetadataAsync(
        string path,
        string accessToken,
        CancellationToken cancellationToken)
    {
        if (!ProbeRequestPolicy.IsAllowedMetadataRequest(HttpMethod.Get, path))
        {
            throw new InvalidOperationException("The metadata request was outside the probe allowlist.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException("Home Assistant rejected an allowlisted metadata request; response details were not retained.");
        }

        return await BoundedHttpContentReader.ReadStringAsync(
            response.Content,
            cancellationToken,
            BoundedHttpContentReader.MaximumMetadataBytes).ConfigureAwait(false);
    }
}
