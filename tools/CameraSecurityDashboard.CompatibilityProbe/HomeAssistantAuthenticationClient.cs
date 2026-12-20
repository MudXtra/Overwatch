using System.Net.Http.Json;
using System.Text.Json;

namespace CameraSecurityDashboard.CompatibilityProbe;

public sealed record CurrentUserSessionEvidence(
    bool IsAdministrator,
    bool IsOwner,
    bool SessionClosed);

public interface IHomeAssistantSessionProbe
{
    Task<CurrentUserSessionEvidence> ProbeAndCloseAsync(string accessToken, CancellationToken cancellationToken);

    Task<bool> IsRejectedAsync(string accessToken, CancellationToken cancellationToken);
}

public interface IHomeAssistantAuthenticationProbe
{
    Task<AuthenticationEvidence> ProbeAsync(string username, string password, CancellationToken cancellationToken);
}

public sealed class HomeAssistantAuthenticationClient(
    HttpClient httpClient,
    IHomeAssistantSessionProbe sessionProbe) : IHomeAssistantAuthenticationProbe
{
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(10);
    private const string ClientId = "https://camera-security-dashboard.invalid/";
    private const string RedirectUri = "https://camera-security-dashboard.invalid/auth/callback";

    public async Task<AuthenticationEvidence> ProbeAsync(
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        var flowId = await AtStageAsync(
            "login-flow-start",
            () => StartLoginFlowAsync(cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var authorizationCode = await AtStageAsync(
            "login-flow-submit",
            () => SubmitCredentialsAsync(flowId, username, password, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var tokens = await AtStageAsync(
            "token-exchange",
            () => ExchangeCodeAsync(authorizationCode, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        CurrentUserSessionEvidence currentUser;
        try
        {
            currentUser = await AtStageAsync(
                "administrator-role-session",
                () => sessionProbe.ProbeAndCloseAsync(tokens.AccessToken, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await TryRevokeAfterFailureAsync(tokens.RefreshToken).ConfigureAwait(false);
            throw;
        }

        await AtStageAsync(
            "session-revoke",
            async () =>
            {
                await RevokeWithBoundedCleanupTokenAsync(tokens.RefreshToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
        var rejectedAfterRevocation = await AtStageAsync(
            "revocation-verification",
            () => sessionProbe.IsRejectedAsync(tokens.AccessToken, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        return new AuthenticationEvidence(
            "Home Assistant OAuth authorization-code flow with probe-created refresh token and authenticated Home Assistant WebSocket",
            currentUser.IsAdministrator,
            currentUser.SessionClosed,
            rejectedAfterRevocation);
    }

    private async Task<string> StartLoginFlowAsync(CancellationToken cancellationToken)
    {
        const string path = "/auth/login_flow";
        EnsureAuthenticationRequest(path);
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new
            {
                client_id = ClientId,
                handler = new object?[] { "homeassistant", null },
                redirect_uri = RedirectUri,
            }),
        };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        return await ReadRequiredStringAsync(response, "flow_id", "start login flow", cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> SubmitCredentialsAsync(
        string flowId,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        var path = $"/auth/login_flow/{Uri.EscapeDataString(flowId)}";
        EnsureAuthenticationRequest(path);
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new
            {
                client_id = ClientId,
                username,
                password,
            }),
        };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        return await ReadRequiredStringAsync(response, "result", "submit login flow", cancellationToken).ConfigureAwait(false);
    }

    private async Task<TokenPair> ExchangeCodeAsync(string authorizationCode, CancellationToken cancellationToken)
    {
        const string path = "/auth/token";
        EnsureAuthenticationRequest(path);
        using var content = new FormUrlEncodedContent(
        [
            new("grant_type", "authorization_code"),
            new("code", authorizationCode),
            new("client_id", ClientId),
        ]);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "disposable token exchange");

        using var document = JsonDocument.Parse(
            await BoundedHttpContentReader.ReadBytesAsync(response.Content, cancellationToken).ConfigureAwait(false));
        return new TokenPair(
            ReadRequiredString(document.RootElement, "access_token", "token exchange"),
            ReadRequiredString(document.RootElement, "refresh_token", "token exchange"));
    }

    private async Task RevokeAsync(string refreshToken, CancellationToken cancellationToken)
    {
        const string path = "/auth/revoke";
        EnsureAuthenticationRequest(path);
        using var content = new FormUrlEncodedContent([new("token", refreshToken)]);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, "disposal of the probe session");
        _ = await BoundedHttpContentReader.ReadBytesAsync(response.Content, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryRevokeAfterFailureAsync(string refreshToken)
    {
        try
        {
            await RevokeWithBoundedCleanupTokenAsync(refreshToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Preserve the primary sanitized stage failure. Cleanup is bounded and best effort.
        }
    }

    private async Task RevokeWithBoundedCleanupTokenAsync(string refreshToken)
    {
        using var cleanup = new CancellationTokenSource(CleanupTimeout);
        await RevokeAsync(refreshToken, cleanup.Token).ConfigureAwait(false);
    }

    private static async Task<string> ReadRequiredStringAsync(
        HttpResponseMessage response,
        string propertyName,
        string stage,
        CancellationToken cancellationToken)
    {
        EnsureSuccess(response, stage);

        using var document = JsonDocument.Parse(
            await BoundedHttpContentReader.ReadBytesAsync(response.Content, cancellationToken).ConfigureAwait(false));
        return ReadRequiredString(document.RootElement, propertyName, stage);
    }

    private static void EnsureSuccess(HttpResponseMessage response, string stage)
    {
        if ((int)response.StatusCode is >= 300 and <= 399 || !response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Home Assistant rejected the {stage}; response details were not retained.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

    private static string ReadRequiredString(JsonElement element, string propertyName, string stage) =>
        element.TryGetProperty(propertyName, out var property)
        && property.GetString() is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Home Assistant returned an incomplete {stage} response; response details were not retained.");

    private static void EnsureAuthenticationRequest(string path)
    {
        if (!ProbeRequestPolicy.IsAllowedAuthenticationRequest(HttpMethod.Post, path))
        {
            throw new InvalidOperationException("The authentication request was outside the probe allowlist.");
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
        catch (Exception exception) when (
            exception is not OperationCanceledException
            || !callerCancellationToken.IsCancellationRequested)
        {
            throw new ProbeStageException(stage, exception);
        }
    }

    private sealed record TokenPair(string AccessToken, string RefreshToken);
}
