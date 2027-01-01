using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Api.Contracts.Changes;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Changes;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests.Realtime;

public sealed class SignalRClientChangeNotifierTests : IDisposable
{
    private static readonly Guid Seeing = Guid.NewGuid();
    private static readonly Guid Restricted = Guid.NewGuid();

    private readonly FakeTimeProvider time = new();
    private readonly IHubClients clients = Substitute.For<IHubClients>();
    private readonly IDeviceViewerSnapshotProvider viewers = Substitute.For<IDeviceViewerSnapshotProvider>();
    private readonly Channel<Sent> sent = Channel.CreateUnbounded<Sent>();
    private readonly DeviceConnectionRegistry connections = new();
    private readonly HubPeers peers;
    private readonly SignalRClientChangeNotifier notifier;

    public SignalRClientChangeNotifierTests()
    {
        clients.Groups(Arg.Any<IReadOnlyList<string>>())
            .Returns(call => ProxyTo(call.Arg<IReadOnlyList<string>>()));
        clients.Clients(Arg.Any<IReadOnlyList<string>>())
            .Returns(call => ProxyTo(call.Arg<IReadOnlyList<string>>()));
        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Clients.Returns(clients);
        var replicas = new FakeBackendReplicas("a");
        replicas.Active = [replicas.Self];
        peers = new HubPeers(replicas);
        notifier = new SignalRClientChangeNotifier(
            hubContext, connections, peers, viewers, time, NullLogger<SignalRClientChangeNotifier>.Instance);
    }

    public void Dispose()
    {
        notifier.Dispose();
        peers.Dispose();
    }

    [Fact]
    public async Task The_id_of_a_hidden_device_goes_only_to_those_who_may_see_it()
    {
        await ConnectAsync("seeing");
        var open = Guid.NewGuid();
        var hidden = Guid.NewGuid();
        viewers.TryGetViewers(open).Returns(DeviceViewers.From([Seeing, Restricted]));
        viewers.TryGetViewers(hidden).Returns(DeviceViewers.From([Seeing]));

        notifier.Changed([new Change(ChangeKind.Device, open), new Change(ChangeKind.Device, hidden)]);
        var told = await NextAsync(3);

        told.Where(message => message.Targets.Contains(DeviceViewers.GroupName(Restricted)))
            .Should().ContainSingle().Which.Message!.Ids.Should().Equal(open);
        told.Where(message => message.Targets.Contains(DeviceViewers.GroupName(Seeing)))
            .Should().ContainSingle().Which.Message!.Ids.Should().BeEquivalentTo([open, hidden]);
        told.Where(message => message.Targets.Contains(ChangeGroups.Own(ChangeKind.Device)))
            .Should().ContainSingle().Which.Message!.Ids.Should().BeNull();
        told.Should().NotContain(message => message.Targets.Contains(ChangeGroups.Kind(ChangeKind.Device)));
    }

    [Fact]
    public async Task Viewers_who_see_the_same_devices_share_one_message()
    {
        await ConnectAsync("seeing");
        var device = Guid.NewGuid();
        viewers.TryGetViewers(device).Returns(DeviceViewers.From([Seeing, Restricted]));

        notifier.Changed([new Change(ChangeKind.Device, device)]);
        var told = await NextAsync(2);

        told.Should().ContainSingle(message => message.Targets.Count == 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_deletion_or_a_bulk_change_carries_no_id(bool deletion)
    {
        await ConnectAsync("seeing");

        notifier.Changed([deletion ? new Change(ChangeKind.Device, Guid.NewGuid(), Removed: true) : new Change(ChangeKind.Device)]);

        var told = (await NextAsync(1)).Single();
        told.Targets.Should().Equal(ChangeGroups.Kind(ChangeKind.Device));
        told.Message!.Ids.Should().BeNull();
    }

    [Fact]
    public async Task Objects_some_holders_may_not_see_are_never_named()
    {
        await ConnectAsync("seeing");

        notifier.Changed([new Change(ChangeKind.Scene, Guid.NewGuid())]);

        (await NextAsync(1)).Single().Message!.Ids.Should().BeNull();
    }

    [Theory]
    [InlineData(ChangeKind.Widget)]
    [InlineData(ChangeKind.Setting)]
    public async Task Objects_not_every_receiver_can_read_are_told_without_their_ids(ChangeKind kind)
    {
        await ConnectAsync("seeing");

        notifier.Changed([new Change(kind, Guid.NewGuid())]);

        var told = (await NextAsync(1)).Single();
        told.Targets.Should().Equal(ChangeGroups.Kind(kind));
        told.Message!.Ids.Should().BeNull();
    }

    [Fact]
    public async Task A_burst_gives_two_messages_and_more_than_fifty_objects_carry_no_id()
    {
        await ConnectAsync("seeing");
        var rooms = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid()).ToList();

        foreach (var room in rooms)
        {
            notifier.Changed([new Change(ChangeKind.Room, room)]);
        }

        var first = (await NextAsync(1)).Single();
        await notifier.SendingOf(ChangeKind.Room);
        time.Advance(TimeSpan.FromSeconds(1));
        var second = (await NextAsync(1)).Single();
        await notifier.SendingOf(ChangeKind.Room);
        time.Advance(TimeSpan.FromSeconds(1));

        first.Message!.Ids.Should().Equal(rooms[0]);
        second.Message!.Ids.Should().BeNull();
        sent.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task What_belongs_to_a_user_reaches_that_user_and_whoever_reads_others()
    {
        await ConnectAsync("seeing");

        notifier.Changed([new Change(ChangeKind.Token, Seeing)]);
        var told = await NextAsync(2);

        told.SelectMany(message => message.Targets).Should().BeEquivalentTo(
            [ChangeGroups.Kind(ChangeKind.Token), ChangeGroups.OwnedBy(ChangeKind.Token, Seeing)]);
    }

    [Fact]
    public async Task Missed_changes_are_said_to_the_connections_of_this_replica_that_are_not_muted()
    {
        await ConnectAsync("awake");
        await ConnectAsync("asleep");
        await connections.SetMutedAsync("asleep", true);

        await notifier.MissedAsync(CancellationToken.None);

        var told = (await NextAsync(1)).Single();
        told.Method.Should().Be(DeviceUpdatesHub.ChangesMissedMethod);
        told.Targets.Should().Equal("awake");
    }

    [Fact]
    public async Task A_replica_without_clients_anywhere_sends_nothing()
    {
        notifier.Changed([new Change(ChangeKind.Room, Guid.NewGuid())]);
        await notifier.SendingOf(ChangeKind.Room);

        clients.ReceivedCalls().Should().BeEmpty();
    }

    private Task ConnectAsync(string connectionId) =>
        connections.AddAsync(
            connectionId, Seeing, new HashSet<string>(), DeviceConnectionScope.Session,
            _ => Task.CompletedTask, _ => Task.CompletedTask);

    private IClientProxy ProxyTo(IReadOnlyList<string> targets)
    {
        var proxy = Substitute.For<IClientProxy>();
        proxy.SendCoreAsync(Arg.Any<string>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            sent.Writer.TryWrite(new Sent(
                [.. targets], call.ArgAt<string>(0), call.ArgAt<object?[]>(1).FirstOrDefault() as ChangedMessage));
            return Task.CompletedTask;
        });
        return proxy;
    }

    private async Task<List<Sent>> NextAsync(int count)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var messages = new List<Sent>();
        while (messages.Count < count)
        {
            messages.Add(await sent.Reader.ReadAsync(limit.Token));
        }

        return messages;
    }

    private sealed record Sent(IReadOnlyList<string> Targets, string Method, ChangedMessage? Message);
}
