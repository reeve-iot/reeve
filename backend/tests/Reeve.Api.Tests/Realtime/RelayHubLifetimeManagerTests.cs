using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Reeve.Api.Tests.Realtime;

public sealed class RelayHubLifetimeManagerTests : IAsyncLifetime
{
    private const string Kitchen = "kitchen";
    private readonly RelayingReplicas cluster = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => cluster.DisposeAsync();

    [Fact]
    public async Task A_group_send_reaches_each_member_once_with_the_same_payload_on_both_replicas()
    {
        var (a, b) = await cluster.StartTwoAsync();
        var onA = await cluster.ConnectAsync(a, "ann", Kitchen);
        var onB = await cluster.ConnectAsync(b, "ben", Kitchen);
        var elsewhere = await cluster.ConnectAsync(b, "eve", "garage");

        await a.Hub.Clients.Group(Kitchen).SendAsync("changed", new { DeviceId = 7, Name = "Lämpchen <1>", Level = (double?)null });
        await FinishAsync(a);

        var expected = """changed:{"deviceId":7,"name":"Lämpchen <1>","level":null}""";
        (await onA.ReadUntilEndAsync()).Should().Equal(expected);
        (await onB.ReadUntilEndAsync()).Should().Equal(expected);
        (await elsewhere.ReadUntilEndAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Sends_to_groups_users_and_everyone_reach_the_clients_of_the_other_replica()
    {
        var (a, b) = await cluster.StartTwoAsync();
        var ben = await cluster.ConnectAsync(b, "ben", Kitchen);
        var eve = await cluster.ConnectAsync(b, "eve", "garage");

        await a.Hub.Clients.Groups([Kitchen, "attic"]).SendAsync("groups", 1);
        await a.Hub.Clients.User("eve").SendAsync("user", 2);
        await a.Hub.Clients.Users(["ben", "eve"]).SendAsync("users", 3);
        await a.Hub.Clients.All.SendAsync("all", 4);
        await FinishAsync(a);

        (await ben.ReadUntilEndAsync()).Should().Equal("groups:1", "users:3", "all:4");
        (await eve.ReadUntilEndAsync()).Should().Equal("user:2", "users:3", "all:4");
    }

    [Fact]
    public async Task An_excluded_connection_stays_excluded_on_the_other_replica()
    {
        var (a, b) = await cluster.StartTwoAsync();
        var excluded = await cluster.ConnectAsync(b, "ben", Kitchen);
        var included = await cluster.ConnectAsync(b, "eve", Kitchen);

        await a.Hub.Clients.GroupExcept(Kitchen, [excluded.Connection.ConnectionId!]).SendAsync("changed", 1);
        await FinishAsync(a);

        (await included.ReadUntilEndAsync()).Should().Equal("changed:1");
        (await excluded.ReadUntilEndAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_message_of_one_hub_does_not_reach_the_clients_of_another()
    {
        var (a, b) = await cluster.StartTwoAsync();
        var client = await cluster.ConnectAsync(b, "ben", Kitchen);

        await a.Other.Clients.Group(Kitchen).SendAsync("changed", 1);
        await FinishAsync(a);

        (await client.ReadUntilEndAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_single_replica_publishes_nothing()
    {
        var only = await cluster.StartAsync("only");
        var client = await cluster.ConnectAsync(only, "ann", Kitchen);

        await only.Hub.Clients.Group(Kitchen).SendAsync("changed", 1);
        await FinishAsync(only);

        (await client.ReadUntilEndAsync()).Should().Equal("changed:1");
        cluster.Buses.Published.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_publish_still_reaches_the_clients_of_this_replica()
    {
        var (a, _) = await cluster.StartTwoAsync();
        var client = await cluster.ConnectAsync(a, "ann", Kitchen);
        cluster.Buses.Down = true;

        await a.Hub.Clients.Group(Kitchen).SendAsync("changed", 1);
        await FinishAsync(a);

        (await client.ReadUntilEndAsync()).Should().Equal("changed:1");
    }

    private static Task FinishAsync(RelayingReplica sender) => sender.Hub.Clients.All.SendAsync(RelayClient.End);
}
