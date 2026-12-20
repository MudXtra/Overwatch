using System.Net;
using CameraSecurityDashboard.Client.Services;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// <see cref="DashboardSecurityHandler"/> decides what is an API call from the document base, so it behaves the same
/// at the origin root and below the Home Assistant Ingress prefix.
/// </summary>
public sealed class IngressSecurityHandlerTests
{
    public static TheoryData<string> Bases => DocumentBases.All;

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task StateChangingApiCallUnderTheDocumentBaseCarriesTheCsrfHeader(string baseAddress)
    {
        var js = new JsCallRecorder();
        Uri? requested = null;
        string? csrf = null;
        using var http = Client(baseAddress, js, request =>
        {
            requested = request.RequestUri;
            csrf = request.Headers.TryGetValues("X-CSRF-Token", out var values) ? values.Single() : null;
            return new(HttpStatusCode.NoContent);
        });

        using var response = await http.PostAsync("api/v1/alarm/stop", new StringContent("{}"));

        Assert.Equal(baseAddress + "api/v1/alarm/stop", requested!.AbsoluteUri);
        Assert.Equal(JsCallRecorder.CsrfToken, csrf);
        Assert.Equal(["watchfloorSecurity.csrfToken"], js.Identifiers);
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task ServerIssuedMediaPathIsAnApiCallUnderTheBaseAndKeepsItsCsrfHeader(string baseAddress)
    {
        // The server returns the media path root-relative and already prefixed with the Ingress path.
        var mediaPath = DocumentBases.PathBase(baseAddress) + "/api/v1/media/sessions/abc123";
        var csrfByMethod = new Dictionary<string, string?>(StringComparer.Ordinal);
        using var http = Client(baseAddress, new JsCallRecorder(), request =>
        {
            csrfByMethod[request.Method.Method] =
                request.Headers.TryGetValues("X-CSRF-Token", out var values) ? values.Single() : null;
            return new(HttpStatusCode.NoContent);
        });

        using var renew = await http.PostAsync(mediaPath + "/renew", new StringContent("{}"));
        using var release = await http.DeleteAsync(mediaPath);

        Assert.Equal(JsCallRecorder.CsrfToken, csrfByMethod["POST"]);
        Assert.Equal(JsCallRecorder.CsrfToken, csrfByMethod["DELETE"]);
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task SafeMethodsNeverCarryTheCsrfHeaderOrReadTheCookie(string baseAddress)
    {
        var js = new JsCallRecorder();
        var csrfHeaders = new List<string?>();
        using var http = Client(baseAddress, js, request =>
        {
            csrfHeaders.Add(request.Headers.TryGetValues("X-CSRF-Token", out var values) ? values.Single() : null);
            return new(HttpStatusCode.OK);
        });

        using var get = await http.GetAsync("api/v1/bootstrap");
        using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "api/v1/bootstrap"));
        using var options = await http.SendAsync(new HttpRequestMessage(HttpMethod.Options, "api/v1/bootstrap"));

        Assert.Equal([null, null, null], csrfHeaders);
        Assert.Empty(js.Calls);
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task StateChangingCallsOutsideTheApiNamespaceNeverCarryTheCsrfHeader(string baseAddress)
    {
        var js = new JsCallRecorder();
        var csrfHeaders = new List<string?>();
        using var http = Client(baseAddress, js, request =>
        {
            csrfHeaders.Add(request.Headers.TryGetValues("X-CSRF-Token", out var values) ? values.Single() : null);
            return new(HttpStatusCode.NoContent);
        });

        // Under the document base but not below its api/ segment (hub negotiation, anything else).
        using var negotiate = await http.PostAsync("hubs/state/negotiate", new StringContent("{}"));
        using var other = await http.PostAsync("settings", new StringContent("{}"));
        // A different origin must never receive the token, whatever its path looks like.
        using var foreign = await http.PostAsync(
            new Uri("https://elsewhere.example.test" + DocumentBases.PathBase(baseAddress) + "/api/v1/alarm/stop"),
            new StringContent("{}"));

        Assert.Equal([null, null, null], csrfHeaders);
        Assert.Empty(js.Calls);
    }

    [Fact]
    public async Task ApiLookalikeOutsideTheIngressPrefixDoesNotCarryTheCsrfHeader()
    {
        // Same origin, but "/api/v1/..." is Home Assistant's own namespace, not this panel's.
        var js = new JsCallRecorder();
        string? csrf = "unset";
        using var http = Client(DocumentBases.Ingress, js, request =>
        {
            csrf = request.Headers.TryGetValues("X-CSRF-Token", out var values) ? values.Single() : null;
            return new(HttpStatusCode.NoContent);
        });

        using var response = await http.PostAsync(
            new Uri("https://ha.example.test/api/hassio/ingress/session"), new StringContent("{}"));

        Assert.Null(csrf);
        Assert.Empty(js.Calls);
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task UnauthorizedApiResponseIsReturnedWithoutAnyLoginRedirect(string baseAddress)
    {
        var js = new JsCallRecorder();
        using var http = Client(baseAddress, js, _ => new(HttpStatusCode.Unauthorized));

        using var post = await http.PostAsync("api/v1/alarm/stop", new StringContent("{}"));
        using var get = await http.GetAsync("api/v1/bootstrap");

        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);
        // Only the CSRF cookie read of the state-changing call; nothing navigates, nothing logs in.
        Assert.Equal(["watchfloorSecurity.csrfToken"], js.Identifiers);
        Assert.DoesNotContain(js.Identifiers, identifier => identifier.Contains("Login", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public async Task ForbiddenApiResponseKeepsItsExistingPassThroughBehaviour(string baseAddress)
    {
        var js = new JsCallRecorder();
        using var http = Client(baseAddress, js, _ => new(HttpStatusCode.Forbidden));

        using var response = await http.GetAsync("api/v1/configuration");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(js.Calls);
    }

    private static HttpClient Client(
        string baseAddress,
        JsCallRecorder js,
        Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new DashboardSecurityHandler(js, new StubHttpHandler(respond), new Uri(baseAddress)))
        {
            BaseAddress = new Uri(baseAddress),
        };
}
