using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.Services;

/// <summary>
/// Adds the double-submit CSRF header to state-changing calls to this panel's own API. "Its own API" is the
/// <c>api/</c> segment below the document base, so the decision is identical at the origin root and below the Home
/// Assistant Ingress prefix, and the token never travels to another origin or to a lookalike path.
/// </summary>
/// <remarks>
/// A 401 means the Supervisor header chain was missing, i.e. the page was not opened from the Home Assistant
/// sidebar. The response is returned untouched and callers show the not-signed-in state; there is no login redirect.
/// The SignalR connection owns its own HttpClient and never passes through this handler, so
/// <see cref="HttpDashboardApi"/> sends the token with the hub connection's options instead.
/// </remarks>
public sealed class DashboardSecurityHandler(IJSRuntime jsRuntime, HttpMessageHandler innerHandler, Uri baseAddress)
    : DelegatingHandler(innerHandler)
{
    /// <summary>The header of the double-submit pair; its value must equal the <c>dashboard_csrf</c> cookie.</summary>
    public const string CsrfHeaderName = "X-CSRF-Token";

    private readonly Uri _baseAddress = baseAddress;
    private readonly string _apiPathPrefix = ApiPathPrefix(baseAddress);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (IsStateChanging(request.Method) && IsApiCall(request.RequestUri))
        {
            var csrf = await jsRuntime.InvokeAsync<string?>(
                "watchfloorSecurity.csrfToken",
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(csrf))
            {
                request.Headers.TryAddWithoutValidation(CsrfHeaderName, csrf);
            }
        }

        return await base.SendAsync(request, cancellationToken);
    }

    private static bool IsStateChanging(HttpMethod method) =>
        method != HttpMethod.Get && method != HttpMethod.Head && method != HttpMethod.Options;

    private static string ApiPathPrefix(Uri baseAddress)
    {
        var basePath = baseAddress.AbsolutePath;
        return (basePath.EndsWith('/') ? basePath : basePath + "/") + "api/";
    }

    private bool IsApiCall(Uri? requestUri)
    {
        if (requestUri is null)
        {
            return false;
        }

        var target = requestUri.IsAbsoluteUri ? requestUri : new Uri(_baseAddress, requestUri);
        return Uri.Compare(
                   target,
                   _baseAddress,
                   UriComponents.SchemeAndServer,
                   UriFormat.UriEscaped,
                   StringComparison.OrdinalIgnoreCase) == 0 &&
               target.AbsolutePath.StartsWith(_apiPathPrefix, StringComparison.Ordinal);
    }
}
