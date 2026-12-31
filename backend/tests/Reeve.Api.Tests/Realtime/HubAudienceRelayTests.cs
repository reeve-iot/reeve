using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Api.Realtime;
using Reeve.Application.Abstractions;

namespace Reeve.Api.Tests.Realtime;

public sealed class HubAudienceRelayTests : IAsyncLifetime
{
    private const string Kitchen = "kitchen";
    private static readonly TimeSpan ConnectionWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private readonly RelayingReplicas cluster = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => cluster.DisposeAsync();

    [Fact]
    public async Task A_replica_without_clients_is_sent_one_update_and_then_no_more()
    {
        var (a, _) = await cluster.StartTwoAsync();

        await UpdateAsync(a);
        await UpdateAsync(a);
        await UpdateAsync(a);

        cluster.Buses.RelaysTo("b").Should().Be(1);
        cluster.Requests.Asked.Should().ContainSingle().Which.Change.HasClients.Should().BeFalse();
    }

    [Fact]
    public async Task A_replica_with_clients_of_one_hub_stops_only_the_other_hub()
    {
        var (a, b) = await cluster.StartTwoAsync();
        var client = await cluster.ConnectAsync(b, "ben", Kitchen);

        await a.Other.Clients.All.SendAsync("changed", 1);
        await a.Other.Clients.All.SendAsync("changed", 2);
        await UpdateAsync(a);
        await UpdateAsync(a);

        cluster.Buses.RelaysTo("b", nameof(OtherHub)).Should().Be(1);
        cluster.Buses.RelaysTo("b").Should().Be(2);
        (await client.ReadAsync()).Should().Be("changed:1");
        (await client.ReadAsync()).Should().Be("changed:1");
    }

    [Fact]
    public async Task A_client_is_connected_only_after_the_peers_send_to_its_replica_again()
    {
        var (a, b) = await cluster.StartTwoAsync();
        await UpdateAsync(a);
        await cluster.Requests.SentAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cluster.Requests.Arrives = async _ =>
        {
            await release.Task;
            return true;
        };
        var client = cluster.Client(b, "ben");

        var connecting = client.Connection.StartAsync();
        (await cluster.Requests.SentAsync()).HasClients.Should().BeTrue();
        connecting.IsCompleted.Should().BeFalse();
        release.SetResult();
        await connecting;
        await client.Connection.InvokeAsync(nameof(RoomHub.Enter), Kitchen);
        await UpdateAsync(a);

        (await client.ReadAsync()).Should().Be("changed:1");
    }

    [Fact]
    public async Task A_lost_stop_is_asked_again_with_the_next_update()
    {
        var (a, _) = await cluster.StartTwoAsync();
        cluster.Requests.Arrives = _ => Task.FromResult(false);
        await UpdateAsync(a);
        cluster.Requests.Arrives = _ => Task.FromResult(true);

        await UpdateAsync(a);
        await UpdateAsync(a);

        cluster.Buses.RelaysTo("b").Should().Be(2);
        cluster.Requests.Asked.Should().HaveCount(2).And.OnlyContain(asked => !asked.Change.HasClients);
    }

    [Fact]
    public async Task A_connection_goes_on_after_two_seconds_and_the_peer_is_told_until_it_answers()
    {
        var (a, b) = await cluster.StartTwoAsync();
        await UpdateAsync(a);
        await cluster.Requests.HeardAsync();
        cluster.Requests.Arrives = change => Task.FromResult(!change.HasClients);
        var client = cluster.Client(b, "ben");

        var connecting = client.Connection.StartAsync();
        await b.Clock.TimerStartedAsync(ConnectionWait);
        await b.Clock.TimerStartedAsync(RetryDelay);
        connecting.IsCompleted.Should().BeFalse();
        b.Clock.Advance(ConnectionWait);
        await connecting;
        await b.Clock.TimerStartedAsync(RetryDelay);
        await client.Connection.InvokeAsync(nameof(RoomHub.Enter), Kitchen);

        b.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("replicas a "));

        cluster.Requests.Arrives = _ => Task.FromResult(true);
        b.Clock.Advance(RetryDelay);
        (await cluster.Requests.HeardAsync()).HasClients.Should().BeTrue();
        await UpdateAsync(a);

        (await client.ReadAsync()).Should().Be("changed:1");
    }

    [Fact]
    public async Task A_stop_that_arrives_after_the_resume_changes_nothing()
    {
        var (a, b) = await cluster.StartTwoAsync();
        cluster.Requests.Arrives = _ => Task.FromResult(false);
        await UpdateAsync(a);
        var late = cluster.Requests.Asked.Single();
        cluster.Requests.Arrives = _ => Task.FromResult(true);
        var client = await cluster.ConnectAsync(b, "ben", Kitchen);

        await cluster.Requests.DeliverAsync(late.To, late.Change);
        await UpdateAsync(a);

        (await client.ReadAsync()).Should().Be("changed:1");
    }

    [Fact]
    public async Task A_restarted_peer_is_listening()
    {
        var (a, b) = await cluster.StartTwoAsync();
        await UpdateAsync(a);

        a.Replicas.Active = [a.Replicas.Self, b.Replicas.Self with { StartedAt = b.Replicas.Self.StartedAt.AddMinutes(1) }];
        await UpdateAsync(a);

        cluster.Buses.RelaysTo("b").Should().Be(2);
    }

    [Fact]
    public async Task A_joining_replica_is_listening_beside_a_quiet_one()
    {
        var (a, b) = await cluster.StartTwoAsync();
        await UpdateAsync(a);
        var c = await cluster.StartAsync("c");
        RelayingReplicas.Link(a, b, c);

        await UpdateAsync(a);

        cluster.Buses.RelaysTo("b").Should().Be(1);
        cluster.Buses.RelaysTo("c").Should().Be(1);
    }

    [Fact]
    public async Task A_stop_meant_for_an_earlier_process_of_this_replica_is_ignored()
    {
        var (a, b) = await cluster.StartTwoAsync();

        await cluster.Requests.DeliverAsync("a", new HubAudienceChanged(
            "b", b.Replicas.Self.StartedAt, nameof(RoomHub), 0, false, a.Replicas.Self.StartedAt.AddMinutes(-1)));
        await UpdateAsync(a);

        cluster.Buses.RelaysTo("b").Should().Be(1);
    }

    [Fact]
    public async Task A_peer_that_left_is_forgotten_on_both_sides()
    {
        var (a, b) = await cluster.StartTwoAsync();
        await UpdateAsync(a);

        a.Replicas.Active = [a.Replicas.Self];
        b.Replicas.Active = [b.Replicas.Self];
        await cluster.ConnectAsync(b, "ben", Kitchen);
        RelayingReplicas.Link(a, b);
        await UpdateAsync(a);

        cluster.Requests.Asked.Should().ContainSingle();
        cluster.Buses.RelaysTo("b").Should().Be(2);
    }

    [Fact]
    public async Task The_last_client_leaving_stops_the_peer_only_with_its_next_update()
    {
        var (a, b) = await cluster.StartTwoAsync();
        var client = await cluster.ConnectAsync(b, "ben", Kitchen);

        await client.Connection.DisposeAsync();
        await b.SocketClosedAsync();
        cluster.Requests.Asked.Should().BeEmpty();
        await UpdateAsync(a);
        await UpdateAsync(a);

        cluster.Buses.RelaysTo("b").Should().Be(1);
    }

    [Fact]
    public async Task An_aborted_connection_counts_as_gone()
    {
        var (a, b) = await cluster.StartTwoAsync();
        var client = await cluster.ConnectAsync(b, "ben", Kitchen);

        await client.Connection.SendAsync(nameof(RoomHub.Drop));
        await b.SocketClosedAsync();
        await UpdateAsync(a);
        await UpdateAsync(a);

        cluster.Buses.RelaysTo("b").Should().Be(1);
    }

    [Fact]
    public async Task A_relay_of_an_older_build_is_delivered_and_nobody_is_asked_to_stop()
    {
        var (_, b) = await cluster.StartTwoAsync();
        var older = cluster.Buses.Join("older");
        var relay = new OlderRelayMessage(
            nameof(RoomHub), HubRelayScope.All, [], [], "changed", [JsonSerializer.SerializeToElement(1)]);

        await older.PublishAsync(ClusterChannels.HubRelay, relay);
        var client = await cluster.ConnectAsync(b, "ben", Kitchen);
        await older.PublishAsync(ClusterChannels.HubRelay, relay);

        (await client.ReadAsync()).Should().Be("changed:1");
        cluster.Requests.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task An_older_build_reads_every_relay_and_keeps_getting_them()
    {
        var a = await cluster.StartAsync("a");
        var older = cluster.Buses.Join("older");
        var read = new List<string>();
        using var subscription = older.Subscribe<OlderRelayMessage>(ClusterChannels.HubRelay, (relay, _) =>
        {
            read.Add($"{relay.Method}:{relay.Arguments[0].GetRawText()}");
            return Task.CompletedTask;
        });
        a.Replicas.Active = [a.Replicas.Self, a.Replicas.Self with { ReplicaId = "older" }];

        await UpdateAsync(a);
        await UpdateAsync(a);

        read.Should().Equal("changed:1", "changed:1");
    }

    private static Task UpdateAsync(RelayingReplica sender) => sender.Hub.Clients.All.SendAsync("changed", 1);

    private sealed record OlderRelayMessage(
        string Hub,
        HubRelayScope Scope,
        IReadOnlyList<string> Targets,
        IReadOnlyList<string> ExcludedConnectionIds,
        string Method,
        IReadOnlyList<JsonElement> Arguments);
}
