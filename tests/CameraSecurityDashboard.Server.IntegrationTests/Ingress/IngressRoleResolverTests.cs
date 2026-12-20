using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using CameraSecurityDashboard.Server.Security;
using Microsoft.Extensions.Logging;

namespace CameraSecurityDashboard.Server.IntegrationTests.Ingress;

/// <summary>
/// Where the administrator role comes from under Ingress: Home Assistant's own definition of an administrator, a briefly cached user
/// list that never serves a stale or failed answer as a grant, and the Supervisor WebSocket conversation that fetches the list
/// (against a fake Home Assistant on a real loopback socket).
/// </summary>
public sealed class IngressRoleResolverTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    // (a) HomeAssistantUser.IsAdministrator is Home Assistant's User.is_admin: owner, or an active member of system-admin.
    [Theory]
    [InlineData(true, true, "", true)]
    [InlineData(true, true, "system-users", true)]
    [InlineData(true, false, "", true)]
    [InlineData(false, true, "system-admin", true)]
    [InlineData(false, true, "system-users,system-admin", true)]
    [InlineData(false, false, "system-admin", false)]
    [InlineData(false, true, "system-users", false)]
    [InlineData(false, true, "system-read-only", false)]
    [InlineData(false, true, "", false)]
    [InlineData(false, true, "System-Admin", false)]
    public void IsAdministratorIsHomeAssistantsIsAdmin(bool owner, bool active, string groups, bool expected)
    {
        var user = new HomeAssistantUser("user", owner, active, groups.Length == 0 ? [] : groups.Split(','));

        Assert.Equal(expected, user.IsAdministrator);
    }

    // (b) CachedIngressRoleResolver.
    [Fact]
    public async Task OneDirectoryCallAnswersEveryUserForTheWholeLifetime()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var directory = new FakeDirectory();
        directory.Returns(Owner("owner-1"), Admin("admin-1"), Member("user-1"));
        using var resolver = CreateResolver(directory, clock);

        foreach (var elapsed in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(30), CachedIngressRoleResolver.CacheLifetime - Tick })
        {
            clock.Advance(elapsed - (clock.GetUtcNow() - MutableTimeProvider.Epoch));
            Assert.True(await resolver.IsAdministratorAsync("owner-1", CancellationToken.None));
            Assert.True(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
            Assert.False(await resolver.IsAdministratorAsync("user-1", CancellationToken.None));
        }

        Assert.Equal(1, directory.Calls);
    }

    [Fact]
    public async Task AUserHomeAssistantDoesNotListIsAKnownNonAdministrator()
    {
        var directory = new FakeDirectory();
        directory.Returns(Admin("admin-1"));
        using var resolver = CreateResolver(directory, new MutableTimeProvider(MutableTimeProvider.Epoch));

        Assert.False(await resolver.IsAdministratorAsync("ghost-1", CancellationToken.None));
    }

    [Fact]
    public async Task TheListIsFetchedAgainWhenTheLifetimeEnds()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var directory = new FakeDirectory();
        directory.Returns(Admin("admin-1"));
        using var resolver = CreateResolver(directory, clock);
        Assert.True(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));

        clock.Advance(CachedIngressRoleResolver.CacheLifetime);
        Assert.True(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));

        Assert.Equal(2, directory.Calls);
    }

    [Fact]
    public async Task ADemotionAndAPromotionTakeEffectWhenTheLifetimeEndsAndNotBefore()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var directory = new FakeDirectory();
        directory.Returns(Admin("admin-1"), Member("user-1"));
        using var resolver = CreateResolver(directory, clock);
        Assert.True(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.False(await resolver.IsAdministratorAsync("user-1", CancellationToken.None));

        directory.Returns(Member("admin-1"), Admin("user-1"));
        clock.Advance(CachedIngressRoleResolver.CacheLifetime - Tick);
        Assert.True(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.False(await resolver.IsAdministratorAsync("user-1", CancellationToken.None));

        clock.Advance(Tick);
        Assert.False(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.True(await resolver.IsAdministratorAsync("user-1", CancellationToken.None));
        Assert.Equal(2, directory.Calls);
    }

    [Fact]
    public async Task AFailedLookupAnswersNullAndBacksOffForTenSeconds()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var directory = new FakeDirectory();
        directory.Throws(new HttpRequestException("supervisor unreachable"));
        using var resolver = CreateResolver(directory, clock);

        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        clock.Advance(CachedIngressRoleResolver.FailureBackoff - Tick);
        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.Null(await resolver.IsAdministratorAsync("user-1", CancellationToken.None));
        Assert.Equal(1, directory.Calls);

        directory.Returns(Admin("admin-1"), Member("user-1"));
        clock.Advance(Tick);
        Assert.True(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.False(await resolver.IsAdministratorAsync("user-1", CancellationToken.None));
        Assert.Equal(2, directory.Calls);
    }

    [Theory]
    [InlineData(nameof(HttpRequestException))]
    [InlineData(nameof(WebSocketException))]
    [InlineData(nameof(JsonException))]
    [InlineData(nameof(InvalidOperationException))]
    [InlineData(nameof(InvalidDataException))]
    [InlineData(nameof(IOException))]
    [InlineData(nameof(OperationCanceledException))]
    [InlineData(nameof(TaskCanceledException))]
    public async Task EveryKindOfLookupFailureIsContainedAndLogsNoDetail(string kind)
    {
        // OperationCanceledException here is the directory's own timeout: the caller did not cancel.
        const string detail = "detail-that-may-hold-an-endpoint";
        Exception failure = kind switch
        {
            nameof(HttpRequestException) => new HttpRequestException(detail),
            nameof(WebSocketException) => new WebSocketException(WebSocketError.ConnectionClosedPrematurely, detail),
            nameof(JsonException) => new JsonException(detail),
            nameof(InvalidOperationException) => new InvalidOperationException(detail),
            nameof(InvalidDataException) => new InvalidDataException(detail),
            nameof(IOException) => new IOException(detail),
            nameof(OperationCanceledException) => new OperationCanceledException(detail),
            _ => new TaskCanceledException(detail),
        };
        var logs = new CapturingLoggerProvider();
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var directory = new FakeDirectory();
        directory.Throws(failure);
        using var resolver = CreateResolver(directory, clock, logs);

        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        clock.Advance(CachedIngressRoleResolver.FailureBackoff - Tick);
        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));

        Assert.Equal(1, directory.Calls);
        var warning = Assert.Single(logs.Of<CachedIngressRoleResolver>(LogLevel.Warning));
        Assert.Equal(6201, warning.EventId.Id);
        Assert.Equal(kind, warning.Properties["Reason"]);
        Assert.Null(warning.Exception);
        Assert.DoesNotContain(detail, warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailureAfterTheLifetimeNeverServesTheOldGrant()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var directory = new FakeDirectory();
        directory.Returns(Admin("admin-1"));
        using var resolver = CreateResolver(directory, clock);
        Assert.True(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));

        directory.Throws(new WebSocketException(WebSocketError.Faulted));
        clock.Advance(CachedIngressRoleResolver.CacheLifetime);
        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        clock.Advance(CachedIngressRoleResolver.FailureBackoff - Tick);
        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        clock.Advance(Tick);
        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));

        Assert.Equal(3, directory.Calls);
    }

    [Fact]
    public async Task ConcurrentCallersShareOneRefresh()
    {
        var list = new TaskCompletionSource<IReadOnlyList<HomeAssistantUser>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var directory = new FakeDirectory { Answer = _ => list.Task };
        using var resolver = CreateResolver(directory, new MutableTimeProvider(MutableTimeProvider.Epoch));
        var users = Enumerable.Range(0, 16).Select(index => index % 4 == 0 ? "admin-1" : $"user-{index}").ToArray();

        var pending = users.Select(user => resolver.IsAdministratorAsync(user, CancellationToken.None).AsTask()).ToArray();
        await WaitUntilAsync(() => Task.FromResult(directory.Calls == 1));
        Assert.All(pending, task => Assert.False(task.IsCompleted));
        list.SetResult([Admin("admin-1"), Member("user-1")]);
        var answers = await Task.WhenAll(pending);

        Assert.Equal(1, directory.Calls);
        Assert.Equal(users.Select(user => (bool?)(user == "admin-1")), answers);
    }

    [Fact]
    public async Task CallerCancellationPropagatesToTheCallerOnlyAndStartsNoBackoff()
    {
        var logs = new CapturingLoggerProvider();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = new TaskCompletionSource<IReadOnlyList<HomeAssistantUser>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new List<CancellationToken>();
        var directory = new FakeDirectory
        {
            Answer = cancellationToken =>
            {
                tokens.Add(cancellationToken);
                asked.TrySetResult();
                return list.Task;
            },
        };
        using var resolver = CreateResolver(directory, new MutableTimeProvider(MutableTimeProvider.Epoch), logs, TimeSpan.FromSeconds(30));
        using var cancellation = new CancellationTokenSource();

        var pending = resolver.IsAdministratorAsync("admin-1", cancellation.Token).AsTask();
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(Assert.Single(tokens).IsCancellationRequested); // the lookup is not owned by the request that started it
        list.SetResult([Admin("admin-1")]);
        Assert.True(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.Equal(1, directory.Calls); // the cancelled caller's lookup finished and filled the cache; nothing was repeated
        Assert.Empty(logs.Of<CachedIngressRoleResolver>(LogLevel.Warning));
    }

    [Fact]
    public async Task ACancelledWaiterNeitherCancelsNorDuplicatesTheSharedRefresh()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var first = new TaskCompletionSource<IReadOnlyList<HomeAssistantUser>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var directory = new FakeDirectory { Answer = _ => first.Task };
        using var resolver = CreateResolver(directory, clock, requestWait: TimeSpan.FromSeconds(30));
        using var cancellation = new CancellationTokenSource();

        var refreshing = resolver.IsAdministratorAsync("admin-1", CancellationToken.None).AsTask();
        var waiter = resolver.IsAdministratorAsync("user-1", cancellation.Token).AsTask();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        first.SetResult([Admin("admin-1")]);
        Assert.True(await refreshing);

        // The next refresh is still a single one: the cancelled waiter did not leave the lookup open for a second caller.
        var second = new TaskCompletionSource<IReadOnlyList<HomeAssistantUser>>(TaskCreationOptions.RunContinuationsAsynchronously);
        directory.Answer = _ => second.Task;
        clock.Advance(CachedIngressRoleResolver.CacheLifetime);
        var again = new[]
        {
            resolver.IsAdministratorAsync("admin-1", CancellationToken.None).AsTask(),
            resolver.IsAdministratorAsync("user-1", CancellationToken.None).AsTask(),
        };
        await WaitUntilAsync(() => Task.FromResult(directory.Calls == 2));
        second.SetResult([Admin("admin-1")]);
        Assert.Equal([true, false], await Task.WhenAll(again));
        Assert.Equal(2, directory.Calls);
    }

    [Fact]
    public async Task ASlowDirectoryNeverHoldsARequestLongerThanTheWaitAndTheLookupFinishesWithoutIt()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var list = new TaskCompletionSource<IReadOnlyList<HomeAssistantUser>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var directory = new FakeDirectory { Answer = _ => list.Task };
        using var resolver = CreateResolver(directory, clock, requestWait: TimeSpan.FromMilliseconds(100));

        var stopwatch = Stopwatch.StartNew();
        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None)); // gave up: not elevated, not stalled
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5));
        Assert.Equal(1, directory.Calls);

        // Once the lookup in flight is older than the wait, a request does not queue behind it at all.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        stopwatch.Restart();
        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(50), $"waited {stopwatch.Elapsed}");
        Assert.Equal(1, directory.Calls);

        // The lookup was never tied to a request, so it still lands, and the cache then answers instantly.
        list.SetResult([Admin("admin-1")]);
        await WaitUntilAsync(async () => await resolver.IsAdministratorAsync("admin-1", CancellationToken.None) is true);
        Assert.Equal(1, directory.Calls);
    }

    [Fact]
    public async Task AHungDirectoryIsCutOffAndFollowedByTheBackoffNotByMoreWaiting()
    {
        var clock = new MutableTimeProvider(MutableTimeProvider.Epoch);
        var logs = new CapturingLoggerProvider();
        var directory = new FakeDirectory
        {
            Answer = async cancellationToken =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken); // never answers, but honours the lookup's own timeout
                return [];
            },
        };
        using var resolver = CreateResolver(
            directory, clock, logs, requestWait: TimeSpan.FromMilliseconds(20), refreshTimeout: TimeSpan.FromMilliseconds(100));

        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        await WaitUntilAsync(() => Task.FromResult(logs.Of<CachedIngressRoleResolver>(LogLevel.Warning).Count > 0));

        var stopwatch = Stopwatch.StartNew();
        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(50), $"waited {stopwatch.Elapsed}");
        Assert.Equal(1, directory.Calls); // inside the back-off nothing is asked again

        directory.Returns(Admin("admin-1"));
        clock.Advance(CachedIngressRoleResolver.FailureBackoff);
        Assert.True(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.Equal(2, directory.Calls);
    }

    // (c) SupervisorHomeAssistantUserDirectory against a fake Home Assistant on a real loopback socket.
    [Fact]
    public async Task TheDirectoryReadsOwnersAdministratorsMembersAndInactiveUsers()
    {
        await using var homeAssistant = await FakeHomeAssistantServer.StartAsync(HomeAssistantScript.UserList(HomeAssistantScript.Result(
            HomeAssistantScript.Entry("owner-1", owner: true, active: true),
            HomeAssistantScript.Entry("admin-1", owner: false, active: true, "system-admin"),
            HomeAssistantScript.Entry("user-1", owner: false, active: true, "system-users"),
            HomeAssistantScript.Entry("inactive-1", owner: false, active: false, "system-admin"),
            HomeAssistantScript.Entry("owner-2", owner: true, active: false, "system-users"))));
        var directory = new SupervisorHomeAssistantUserDirectory(homeAssistant.WebSocketUri, HomeAssistantScript.Token);

        var users = await directory.ListAsync(CancellationToken.None);

        Assert.Collection(
            users,
            user => AssertUser(user, "owner-1", owner: true, active: true, [], administrator: true),
            user => AssertUser(user, "admin-1", owner: false, active: true, ["system-admin"], administrator: true),
            user => AssertUser(user, "user-1", owner: false, active: true, ["system-users"], administrator: false),
            user => AssertUser(user, "inactive-1", owner: false, active: false, ["system-admin"], administrator: false),
            user => AssertUser(user, "owner-2", owner: true, active: false, ["system-users"], administrator: true));
    }

    [Fact]
    public async Task TheDirectorySendsExactlyAuthThenTheListCommandAndTheTokenOnlyInAuth()
    {
        await using var homeAssistant = await FakeHomeAssistantServer.StartAsync(
            HomeAssistantScript.UserList(HomeAssistantScript.Result(HomeAssistantScript.Entry("admin-1", false, true, "system-admin"))));
        var directory = new SupervisorHomeAssistantUserDirectory(homeAssistant.WebSocketUri, HomeAssistantScript.Token);

        Assert.Single(await directory.ListAsync(CancellationToken.None));
        await homeAssistant.ConversationEnded.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Collection(
            homeAssistant.Received,
            auth => AssertMessage(auth, ("type", "auth"), ("access_token", HomeAssistantScript.Token)),
            list => AssertMessage(list, ("id", 1), ("type", "config/auth/list")));
        var upgrade = Assert.Single(homeAssistant.Upgrades);
        Assert.Equal(FakeHomeAssistantServer.SocketPath, upgrade.Path);
        Assert.Equal(string.Empty, upgrade.QueryString);
        Assert.False(upgrade.Headers.ContainsKey("Authorization"));
        Assert.False(upgrade.Headers.ContainsKey("Cookie"));
        Assert.DoesNotContain(upgrade.Headers, header => header.Value.Contains(HomeAssistantScript.Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AuthInvalidFailsTheLookupBeforeAnyUserListIsRequested()
    {
        await using var homeAssistant = await FakeHomeAssistantServer.StartAsync(HomeAssistantScript.UserList(
            HomeAssistantScript.Result(HomeAssistantScript.Entry("admin-1", false, true, "system-admin")),
            acceptedToken: "a-different-token"));
        var directory = new SupervisorHomeAssistantUserDirectory(homeAssistant.WebSocketUri, HomeAssistantScript.Token);

        await Assert.ThrowsAsync<InvalidDataException>(() => directory.ListAsync(CancellationToken.None));
        await homeAssistant.ConversationEnded.WaitAsync(TimeSpan.FromSeconds(10));

        var sent = Assert.Single(homeAssistant.Received);
        AssertMessage(sent, ("type", "auth"), ("access_token", HomeAssistantScript.Token));
    }

    [Theory]
    [InlineData("""{"id":1,"type":"result","success":false,"error":{"code":"unauthorized","message":"Unauthorized"}}""")]
    [InlineData("""{"id":1,"type":"result","success":"true","result":[]}""")]
    [InlineData("""{"id":1,"type":"result","result":[]}""")]
    [InlineData("""{"id":2,"type":"result","success":true,"result":[]}""")]
    [InlineData("""{"id":1,"type":"event","success":true,"result":[]}""")]
    [InlineData("""{"id":1,"type":"result","success":true,"result":{}}""")]
    [InlineData("""{"id":1,"type":"result","success":true}""")]
    [InlineData("""{"id":1,"type":"result","success":true,"result":[{"is_owner":true,"is_active":true,"group_ids":["system-admin"]}]}""")]
    [InlineData("""{"id":1,"type":"result","success":true,"result":[{"id":"","is_owner":true,"is_active":true,"group_ids":[]}]}""")]
    [InlineData("""{"id":1,"type":"result","success":true,"result":[{"id":7,"is_owner":true,"is_active":true,"group_ids":[]}]}""")]
    [InlineData("""{"id":1,"type":"result","success":true,"result":["admin-1"]}""")]
    public async Task AMalformedUserListIsRejectedAsInvalidData(string result)
    {
        await using var homeAssistant = await FakeHomeAssistantServer.StartAsync(HomeAssistantScript.UserList(result));
        var directory = new SupervisorHomeAssistantUserDirectory(homeAssistant.WebSocketUri, HomeAssistantScript.Token);

        await Assert.ThrowsAsync<InvalidDataException>(() => directory.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ABinaryFrameIsRejectedAsInvalidData()
    {
        // The frame holds exactly the expected auth_required JSON and the conversation goes on normally: only the frame type is wrong.
        await using var homeAssistant = await FakeHomeAssistantServer.StartAsync(HomeAssistantScript.UserList(
            HomeAssistantScript.Result(HomeAssistantScript.Entry("admin-1", false, true, "system-admin")),
            binaryGreeting: true));
        var directory = new SupervisorHomeAssistantUserDirectory(homeAssistant.WebSocketUri, HomeAssistantScript.Token);

        await Assert.ThrowsAsync<InvalidDataException>(() => directory.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AnOversizedMessageIsRejectedAsInvalidData()
    {
        // A well-formed result just over 1 MiB: only its size is wrong.
        var padded = $$"""{"id":"admin-1","name":"{{new string('x', 1024 * 1024)}}","is_owner":true,"is_active":true,"group_ids":[]}""";
        await using var homeAssistant = await FakeHomeAssistantServer.StartAsync(
            HomeAssistantScript.UserList(HomeAssistantScript.Result(padded)));
        var directory = new SupervisorHomeAssistantUserDirectory(homeAssistant.WebSocketUri, HomeAssistantScript.Token);

        await Assert.ThrowsAsync<InvalidDataException>(() => directory.ListAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"id":1,"type":"result","success":true,"result":[""")]
    public async Task AGarbledMessageIsRejectedAsJson(string garbage)
    {
        await using var homeAssistant = await FakeHomeAssistantServer.StartAsync(HomeAssistantScript.UserList(garbage));
        var directory = new SupervisorHomeAssistantUserDirectory(homeAssistant.WebSocketUri, HomeAssistantScript.Token);

        await Assert.ThrowsAnyAsync<JsonException>(() => directory.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AnUnreachableHomeAssistantFailsPromptlyAndTheResolverAnswersNull()
    {
        var unreachable = new Uri($"ws://127.0.0.1:{UnusedLoopbackPort()}{FakeHomeAssistantServer.SocketPath}");
        var directory = new SupervisorHomeAssistantUserDirectory(unreachable, HomeAssistantScript.Token);

        var watch = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => directory.ListAsync(CancellationToken.None));
        watch.Stop();

        Assert.True(failure is WebSocketException or HttpRequestException, failure.ToString());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Refusal took {watch.Elapsed}, not the moment the port refused.");

        var logs = new CapturingLoggerProvider();
        using var resolver = CreateResolver(directory, new MutableTimeProvider(MutableTimeProvider.Epoch), logs);
        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        var reason = (string?)Assert.Single(logs.Of<CachedIngressRoleResolver>(LogLevel.Warning)).Properties["Reason"];
        Assert.True(reason is nameof(WebSocketException) or nameof(HttpRequestException), reason);
    }

    [Theory]
    [InlineData("""{"id":"1","type":"result","success":true,"result":[]}""")]
    [InlineData("""[{"id":"admin-1","is_owner":true}]""")]
    [InlineData("\"result\"")]
    [InlineData("""{"id":1,"type":7,"success":true,"result":[]}""")]
    public async Task AResultOfTheWrongJsonShapeFailsTheLookupAndElevatesNobody(string result)
    {
        // These fail inside System.Text.Json accessors (InvalidOperationException rather than InvalidDataException); what matters is
        // that the lookup fails and the resolver contains it.
        await using var homeAssistant = await FakeHomeAssistantServer.StartAsync(HomeAssistantScript.UserList(result));
        var directory = new SupervisorHomeAssistantUserDirectory(homeAssistant.WebSocketUri, HomeAssistantScript.Token);
        var logs = new CapturingLoggerProvider();
        using var resolver = CreateResolver(directory, new MutableTimeProvider(MutableTimeProvider.Epoch), logs);

        Assert.Null(await resolver.IsAdministratorAsync("admin-1", CancellationToken.None));
        Assert.Single(logs.Of<CachedIngressRoleResolver>(LogLevel.Warning));
    }

    private static HomeAssistantUser Owner(string id) => new(id, IsOwner: true, IsActive: true, []);

    private static HomeAssistantUser Admin(string id) => new(id, IsOwner: false, IsActive: true, [HomeAssistantUser.AdministratorGroupId]);

    private static HomeAssistantUser Member(string id) => new(id, IsOwner: false, IsActive: true, ["system-users"]);

    private static CachedIngressRoleResolver CreateResolver(
        IHomeAssistantUserDirectory directory,
        TimeProvider clock,
        CapturingLoggerProvider? logs = null,
        TimeSpan? requestWait = null,
        TimeSpan? refreshTimeout = null) =>
        new(directory, clock, (logs ?? new CapturingLoggerProvider()).CreateLogger<CachedIngressRoleResolver>(), requestWait, refreshTimeout);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(10), "The condition did not become true within 10 seconds.");
            await Task.Delay(10);
        }
    }

    private static void AssertUser(
        HomeAssistantUser user, string id, bool owner, bool active, string[] groups, bool administrator)
    {
        Assert.Equal(id, user.Id);
        Assert.Equal(owner, user.IsOwner);
        Assert.Equal(active, user.IsActive);
        Assert.Equal(groups, user.GroupIds);
        Assert.Equal(administrator, user.IsAdministrator);
    }

    /// <summary>The message is a JSON object with exactly these properties, in this order, with these values.</summary>
    private static void AssertMessage(string message, params (string Name, object Value)[] expected)
    {
        using var document = JsonDocument.Parse(message);
        var properties = document.RootElement.EnumerateObject().ToArray();
        Assert.Equal(expected.Select(property => property.Name), properties.Select(property => property.Name));
        foreach (var (name, value) in expected)
        {
            var actual = document.RootElement.GetProperty(name);
            if (value is int number)
            {
                Assert.Equal(number, actual.GetInt32());
            }
            else
            {
                Assert.Equal(value, actual.GetString());
            }
        }
    }

    private static int UnusedLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private sealed class FakeDirectory : IHomeAssistantUserDirectory
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Func<CancellationToken, Task<IReadOnlyList<HomeAssistantUser>>> Answer { get; set; } =
            _ => Task.FromResult<IReadOnlyList<HomeAssistantUser>>([]);

        public Task<IReadOnlyList<HomeAssistantUser>> ListAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Answer(cancellationToken);
        }

        public void Returns(params HomeAssistantUser[] users) =>
            Answer = _ => Task.FromResult<IReadOnlyList<HomeAssistantUser>>(users);

        public void Throws(Exception exception) =>
            Answer = _ => Task.FromException<IReadOnlyList<HomeAssistantUser>>(exception);
    }
}
