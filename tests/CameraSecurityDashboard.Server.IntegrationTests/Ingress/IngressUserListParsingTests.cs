using System.Text.Json;
using CameraSecurityDashboard.Server.Security;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>The administrator decision is made from Home Assistant's user list, so every shape error must fail closed.</summary>
public sealed class IngressUserListParsingTests
{
    private static JsonElement Parse(string json) => JsonElement.Parse(json);

    private static string Result(string users) => $$"""{"id":1,"type":"result","success":true,"result":{{users}}}""";

    [Fact]
    public void AnAbsentFlagIsFalseSoAnIncompleteEntryNeverGrantsAdministrator()
    {
        var users = SupervisorHomeAssistantUserDirectory.ParseUsers(Parse(Result("""
            [{"id":"a","group_ids":["system-admin"]},
             {"id":"b","is_active":true,"group_ids":["system-admin"]},
             {"id":"c","is_owner":true},
             {"id":"d","is_active":false,"group_ids":["system-admin"]},
             {"id":"e","is_active":"true","group_ids":["system-admin"]},
             {"id":"f","is_active":true,"group_ids":"system-admin"}]
            """)));

        Assert.Equal(["a", "b", "c", "d", "e", "f"], users.Select(user => user.Id));
        Assert.Equal([false, true, true, false, false, false], users.Select(user => user.IsAdministrator));
    }

    [Theory]
    [InlineData("""[1]""")]
    [InlineData("""["a"]""")]
    [InlineData("""[{"id":7}]""")]
    [InlineData("""[{"id":""}]""")]
    [InlineData("""[{"name":"no id"}]""")]
    [InlineData("""[null]""")]
    public void AnEntryOfTheWrongShapeIsAnInvalidDataException(string users)
    {
        Assert.Throws<InvalidDataException>(() => SupervisorHomeAssistantUserDirectory.ParseUsers(Parse(Result(users))));
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""{"id":1,"type":"result","success":false,"result":[]}""")]
    [InlineData("""{"id":2,"type":"result","success":true,"result":[]}""")]
    [InlineData("""{"id":1,"type":"event","success":true,"result":[]}""")]
    [InlineData("""{"id":1,"type":7,"success":true,"result":[]}""")]
    [InlineData("""{"id":"1","type":"result","success":true,"result":[]}""")]
    [InlineData("""{"id":1,"type":"result","success":true,"result":{}}""")]
    [InlineData("""{"id":1,"type":"result","success":true}""")]
    [InlineData("\"a string\"")]
    public void AResultEnvelopeOfTheWrongShapeIsAnInvalidDataException(string message)
    {
        Assert.Throws<InvalidDataException>(() => SupervisorHomeAssistantUserDirectory.ParseUsers(Parse(message)));
    }
}
