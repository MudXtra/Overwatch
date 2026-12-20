using CameraSecurityDashboard.CompatibilityProbe;

namespace CameraSecurityDashboard.CompatibilityProbe.Tests;

public sealed class ProbeContractTests
{
    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-home-assistant.json");

    [Fact]
    public void SyntheticFixtureProducesExactlyEightApprovedCameraMappings()
    {
        var evidence = ProbeEvidenceJson.Read(File.ReadAllText(FixturePath));

        Assert.Equal(ApprovedCameraCatalog.All, evidence.Cameras.Select(camera => (camera.Id, camera.Name)));
        Assert.All(evidence.Cameras, camera =>
        {
            Assert.False(string.IsNullOrWhiteSpace(camera.Provider));
            Assert.False(string.IsNullOrWhiteSpace(camera.Availability));
            Assert.False(string.IsNullOrWhiteSpace(camera.Events));
            Assert.False(string.IsNullOrWhiteSpace(camera.Snapshot));
            Assert.False(string.IsNullOrWhiteSpace(camera.Stream));
            Assert.False(string.IsNullOrWhiteSpace(camera.Siren));
            Assert.False(string.IsNullOrWhiteSpace(camera.BoundedDurationWatchdog));
        });
    }

    [Fact]
    public void SanitizedReportExcludesTokensCookiesCodesIdentitiesAndPrivateUrls()
    {
        var evidence = ProbeEvidenceJson.Read(File.ReadAllText(FixturePath));

        var report = EvidenceReportRenderer.Render(evidence, EvidenceKind.SyntheticFixture);

        Assert.DoesNotContain("fixture-access-token-must-not-leak", report, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-refresh-token-must-not-leak", report, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-cookie-must-not-leak", report, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-auth-code-must-not-leak", report, StringComparison.Ordinal);
        Assert.DoesNotContain("private-ha.example.invalid", report, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh_token", report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("authorization_code", report, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Synthetic fixture evidence only", report, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportFailsClosedWhenAnApprovedCameraIsMissing()
    {
        var evidence = ProbeEvidenceJson.Read(File.ReadAllText(FixturePath));
        var incomplete = evidence with { Cameras = evidence.Cameras[..^1] };

        var exception = Assert.Throws<InvalidOperationException>(() => EvidenceReportRenderer.Render(incomplete, EvidenceKind.Live));

        Assert.Contains("all eight approved cameras", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("POST", "/api/services/siren/turn_on")]
    [InlineData("POST", "/api/services/camera/snapshot")]
    [InlineData("GET", "/api/history/period")]
    [InlineData("GET", "http://private-ha.example.invalid/api/states")]
    public void MetadataPolicyRejectsCommandsBroadQueriesAndAbsoluteUrls(string method, string path) =>
        Assert.False(ProbeRequestPolicy.IsAllowedMetadataRequest(new HttpMethod(method), path));

    [Theory]
    [InlineData("/api/")]
    [InlineData("/api/config")]
    [InlineData("/api/states")]
    [InlineData("/api/services")]
    public void MetadataPolicyAllowsOnlyNamedReadEndpoints(string path) =>
        Assert.True(ProbeRequestPolicy.IsAllowedMetadataRequest(HttpMethod.Get, path));

    [Theory]
    [InlineData("/auth/login_flow")]
    [InlineData("/auth/login_flow/disposable-flow-id")]
    [InlineData("/auth/token")]
    [InlineData("/auth/revoke")]
    public void AuthenticationPolicyAllowsOnlyTheDisposableHandshakeEndpoints(string path) =>
        Assert.True(ProbeRequestPolicy.IsAllowedAuthenticationRequest(HttpMethod.Post, path));

    [Fact]
    public void AuthenticationEvidenceContainsOnlyBooleansAndMechanismDescription()
    {
        var evidence = ProbeEvidenceJson.Read(File.ReadAllText(FixturePath));

        Assert.True(evidence.Authentication.AdministratorClaimPropagated);
        Assert.True(evidence.Authentication.AuthenticatedWebSocketClosed);
        Assert.True(evidence.Authentication.RevocationRejectedToken);
        Assert.DoesNotContain("fixture", evidence.Authentication.Mechanism, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReportDistinguishesObservedWebSocketClosureFromFutureApplicationCookieLogout()
    {
        var evidence = ProbeEvidenceJson.Read(File.ReadAllText(FixturePath));

        var report = EvidenceReportRenderer.Render(evidence, EvidenceKind.Live);

        Assert.Contains("Authenticated Home Assistant WebSocket closed before refresh-token revocation: **Yes**", report, StringComparison.Ordinal);
        Assert.Contains("Application-cookie issuance and logout/invalidation remain future Slice 6 implementation", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Logout closed the disposable application session", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Secure/HttpOnly/SameSite", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[click](http://private-ha.invalid)")]
    [InlineData("http://private-ha.invalid")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("1.2.3\u0001secret")]
    [InlineData("version with spaces")]
    public void UnexpectedVersionValuesRenderAsFixedPlaceholder(string hostileVersion)
    {
        var evidence = ProbeEvidenceJson.Read(File.ReadAllText(FixturePath)) with { HomeAssistantVersion = hostileVersion };

        var report = EvidenceReportRenderer.Render(evidence, EvidenceKind.Live);

        Assert.Contains("`version unavailable`", report, StringComparison.Ordinal);
        Assert.DoesNotContain(hostileVersion, report, StringComparison.Ordinal);
    }

    [Fact]
    public void OversizedIntegrationVersionRendersAsFixedPlaceholder()
    {
        var evidence = ProbeEvidenceJson.Read(File.ReadAllText(FixturePath));
        evidence.Integrations[1] = evidence.Integrations[1] with { Version = new string('9', 129) };

        var report = EvidenceReportRenderer.Render(evidence, EvidenceKind.Live);

        Assert.Contains("version unavailable", report, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('9', 129), report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[click](http://private-ha.invalid)")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("http://private-ha.invalid")]
    [InlineData("5.9.3\u0007private")]
    public void HostileIntegrationVersionsRenderAsFixedPlaceholder(string hostileVersion)
    {
        var evidence = ProbeEvidenceJson.Read(File.ReadAllText(FixturePath));
        evidence.Integrations[1] = evidence.Integrations[1] with { Version = hostileVersion };

        var report = EvidenceReportRenderer.Render(evidence, EvidenceKind.Live);

        Assert.Contains("version unavailable", report, StringComparison.Ordinal);
        Assert.DoesNotContain(hostileVersion, report, StringComparison.Ordinal);
    }

    [Fact]
    public void LegitimateHomeAssistantAndRingMqttVersionsRemainUnchanged()
    {
        var evidence = ProbeEvidenceJson.Read(File.ReadAllText(FixturePath)) with { HomeAssistantVersion = "2026.8.1" };
        evidence.Integrations[0] = evidence.Integrations[0] with { Version = "Home Assistant Core 2026.8.1" };
        evidence.Integrations[1] = evidence.Integrations[1] with { Version = "5.9.3" };

        var report = EvidenceReportRenderer.Render(evidence, EvidenceKind.Live);

        Assert.Contains("Home Assistant: `2026.8.1`", report, StringComparison.Ordinal);
        Assert.Contains("Home Assistant Core 2026.8.1", report, StringComparison.Ordinal);
        Assert.Contains("| Ring-MQTT | `mqtt` | 5.9.3 |", report, StringComparison.Ordinal);
    }
}
