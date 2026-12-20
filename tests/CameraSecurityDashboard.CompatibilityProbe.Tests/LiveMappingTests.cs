using System.Text.Json;
using CameraSecurityDashboard.CompatibilityProbe;

namespace CameraSecurityDashboard.CompatibilityProbe.Tests;

public sealed class LiveMappingTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void LiveStateMetadataMapsOnlyTheEightApprovedCameras()
    {
        using var states = JsonDocument.Parse(File.ReadAllText(Fixture("synthetic-states.json")));
        using var services = JsonDocument.Parse(File.ReadAllText(Fixture("synthetic-services.json")));

        var cameras = LiveEvidenceMapper.MapCameras(states.RootElement, services.RootElement);

        Assert.Equal(ApprovedCameraCatalog.All, cameras.Select(camera => (camera.Id, camera.Name)));
        Assert.Equal("camera.sample_camera_01_fluent (available)", cameras[0].Availability);
        Assert.Equal("camera.sample_camera_07_fluent (unavailable)", cameras[6].Availability);
        Assert.Equal("switch.sample_camera_04_siren (disabled)", cameras[3].Siren);
        Assert.Contains("duration field present", cameras[3].BoundedDurationWatchdog, StringComparison.Ordinal);
        Assert.DoesNotContain(cameras, camera => camera.ToString().Contains("sensor.unrelated", StringComparison.Ordinal));
        Assert.DoesNotContain(cameras, camera => camera.ToString().Contains("fixture-access-token", StringComparison.Ordinal));
    }

    [Fact]
    public void LiveStateMetadataFailsWhenARequiredEntityDisappears()
    {
        using var states = JsonDocument.Parse(File.ReadAllText(Fixture("synthetic-states.json")));
        using var services = JsonDocument.Parse(File.ReadAllText(Fixture("synthetic-services.json")));
        var withoutRearSnapshot = states.RootElement.EnumerateArray()
            .Where(element => element.GetProperty("entity_id").GetString() != "camera.sample_camera_08_snapshot")
            .Select(element => element.Clone())
            .ToArray();
        using var incomplete = JsonDocument.Parse(JsonSerializer.Serialize(withoutRearSnapshot));

        var exception = Assert.Throws<InvalidOperationException>(() => LiveEvidenceMapper.MapCameras(incomplete.RootElement, services.RootElement));

        Assert.Contains("camera.sample_camera_08_snapshot", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LiveStateMetadataIgnoresMalformedEntriesOutsideTheApprovedMapping()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Fixture("synthetic-states.json")));
        using var services = JsonDocument.Parse(File.ReadAllText(Fixture("synthetic-services.json")));
        var states = fixture.RootElement.EnumerateArray().Select(element => element.Clone()).ToList();
        using var unrelated = JsonDocument.Parse("{\"entity_id\":\"sensor.unrelated_malformed\",\"state\":\"\"}");
        states.Add(unrelated.RootElement.Clone());
        using var liveShape = JsonDocument.Parse(JsonSerializer.Serialize(states));

        var cameras = LiveEvidenceMapper.MapCameras(liveShape.RootElement, services.RootElement);

        Assert.Equal(8, cameras.Length);
    }

    [Fact]
    public void AdministratorResultIsParsedWithoutRetainingIdentityOrTokenValues()
    {
        const string response = """
            {"id":7,"type":"result","success":true,"result":{"id":"private-user-id","name":"Private Admin","is_owner":true,"is_admin":true,"credentials":[{"auth_provider_type":"homeassistant"}],"access_token":"fixture-access-token"}}
            """;

        var result = HomeAssistantWebSocketProtocol.ParseCurrentUserResult(response, 7);

        Assert.True(result.IsAdministrator);
        Assert.True(result.IsOwner);
        Assert.DoesNotContain("private", result.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", result.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("auth/current_user")]
    [InlineData("config/entity_registry/list")]
    [InlineData("config/device_registry/list")]
    [InlineData("config_entries/get")]
    public void WebSocketPolicyAllowsOnlyNamedReadCommands(string command) =>
        Assert.True(ProbeRequestPolicy.IsAllowedWebSocketCommand(command));

    [Theory]
    [InlineData("call_service")]
    [InlineData("camera/stream")]
    [InlineData("subscribe_events")]
    [InlineData("config/entity_registry/update")]
    public void WebSocketPolicyRejectsCommandsSubscriptionsAndWrites(string command) =>
        Assert.False(ProbeRequestPolicy.IsAllowedWebSocketCommand(command));
}
