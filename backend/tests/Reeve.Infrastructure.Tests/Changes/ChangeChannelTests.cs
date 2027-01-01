using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Changes;

public sealed class ChangeChannelTests
{
    private static readonly Guid Device = Guid.NewGuid();

    private readonly ObservedTime time = new();
    private readonly FakeClusterBus bus = new();
    private readonly ScriptedLoads devices = new();
    private readonly ScriptedLoads references = new();
    private readonly RecordedReplica replica = new(ChangeKind.Device);
    private readonly RecordedWriter writer = new(ChangeKind.LiveDevice);
    private readonly RecordedClients clients = new();
    private readonly ConfigSnapshot<int[], Numbers> snapshot;
    private readonly ChangeChannel channel;

    public ChangeChannelTests()
    {
        snapshot = devices.Snapshot(ConfigGroup.Devices, time);
        channel = new ChangeChannel(
            [snapshot, references.Snapshot(ConfigGroup.References, time)], [replica], [writer], [clients], bus, time,
            NullLogger<ChangeChannel>.Instance);
    }

    private static ChangeSet DevicesChange => ChangeSet.Of(ConfigGroup.Devices);

    [Fact]
    public async Task The_others_are_told_while_the_writer_still_waits_for_its_reload()
    {
        var publish = channel.PublishAsync(DevicesChange, CancellationToken.None);
        var load = await devices.NextAsync();

        ToldGroups().Should().Equal("Devices");
        publish.IsCompleted.Should().BeFalse();
        load.SetResult([1]);
        await publish.Guarded();

        snapshot.Current.Values.Should().Equal(1);
        references.Started.Should().Be(0);
    }

    [Fact]
    public async Task A_writer_follower_runs_after_the_reload()
    {
        var changes = DevicesChange.With(new Change(ChangeKind.LiveDevice, Device, Removed: true));

        var publish = channel.PublishAsync(changes, CancellationToken.None);
        var load = await devices.NextAsync();
        writer.Applied.Should().BeEmpty();
        load.SetResult([1]);
        await publish.Guarded();

        writer.Applied.Should().Equal(new Change(ChangeKind.LiveDevice, Device, Removed: true));
        replica.Applied.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reload_that_hangs_holds_the_writer_for_five_seconds_and_fails_nothing()
    {
        var publish = channel.PublishAsync(DevicesChange, CancellationToken.None);
        await time.TimerStartedAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromSeconds(5));
        await publish.Guarded();

        ToldGroups().Should().Equal("Devices");
    }

    [Fact]
    public async Task A_reload_that_fails_is_not_a_failure_of_the_writer()
    {
        var publish = channel.PublishAsync(DevicesChange, CancellationToken.None);
        (await devices.NextAsync()).SetException(new InvalidOperationException("no database"));

        await publish.Guarded();
    }

    [Fact]
    public async Task A_writer_that_hangs_up_after_its_commit_still_tells_the_others()
    {
        await channel.PublishAsync(DevicesChange, new CancellationToken(canceled: true)).Guarded();

        ToldGroups().Should().Equal("Devices");
    }

    [Fact]
    public async Task Nobody_waits_for_a_group_that_only_a_background_job_reads()
    {
        await channel.PublishAsync(ChangeSet.Of(ConfigGroup.References), CancellationToken.None).Guarded();

        (await references.NextAsync()).SetResult([1]);
    }

    [Fact]
    public async Task A_change_no_replica_follows_and_no_group_holds_is_not_sent()
    {
        await channel.PublishAsync(ChangeSet.Of(new Change(ChangeKind.Room, Guid.NewGuid())), CancellationToken.None).Guarded();

        bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_change_a_replica_follows_is_applied_here_and_sent()
    {
        await channel.PublishAsync(ChangeSet.Of(new Change(ChangeKind.Device, Device)), CancellationToken.None).Guarded();

        replica.Applied.Should().Equal(new Change(ChangeKind.Device, Device));
        bus.Published.Should().ContainSingle().Which.Item1.Should().Be(ClusterChannels.Changes);
    }

    [Fact]
    public async Task A_writer_of_kinds_alone_or_of_groups_nobody_waits_for_does_not_wait_for_the_message()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = Substitute.For<IClusterBus>();
        slow.PublishAsync(Arg.Any<string>(), Arg.Any<ChangeMessage>(), Arg.Any<CancellationToken>()).Returns(held.Task);
        var waiting = new ChangeChannel(
            [references.Snapshot(ConfigGroup.References, time)], [replica], [], [], slow, time, NullLogger<ChangeChannel>.Instance);

        await waiting.PublishAsync(ChangeSet.Of(new Change(ChangeKind.Device, Device)), CancellationToken.None).Guarded();
        await waiting.PublishAsync(ChangeSet.Of(ConfigGroup.References), CancellationToken.None).Guarded();

        slow.ReceivedCalls().Should().HaveCount(2);
        held.SetException(new InvalidOperationException("no bus"));
    }

    [Fact]
    public async Task A_follower_that_fails_fails_nothing_of_the_writer()
    {
        replica.Fails = true;

        await channel.PublishAsync(ChangeSet.Of(new Change(ChangeKind.Device, Device)), CancellationToken.None).Guarded();

        bus.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task Another_replica_gets_the_entities_and_changes_the_writer_had()
    {
        var changes = new ChangeSet().With(
            new Change(ChangeKind.Device, Device, Removed: true), new Change(ChangeKind.LiveDevice, Device));
        changes.Add(ConfigGroup.Devices, typeof(Room));

        var delivery = channel.ReceiveAsync(ChangeMessage.Of(changes), CancellationToken.None);
        (await devices.NextAsync()).SetResult([1]);
        await delivery.Guarded();

        devices.Asked.Should().ContainSingle();
        replica.Applied.Should().Equal(new Change(ChangeKind.Device, Device, Removed: true));
        writer.Applied.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_message_is_followed_while_the_reload_of_the_first_is_held()
    {
        var first = new ChangeSet().With(new Change(ChangeKind.Device, Device));
        first.Add(ConfigGroup.Devices, typeof(Room));
        var other = Guid.NewGuid();
        var second = new ChangeSet().With(new Change(ChangeKind.Device, other));
        second.Add(ConfigGroup.Devices, typeof(Room));

        await channel.ReceiveAsync(ChangeMessage.Of(first), CancellationToken.None).Guarded();
        var held = await devices.NextAsync();
        await channel.ReceiveAsync(ChangeMessage.Of(second), CancellationToken.None).Guarded();

        replica.Applied.Should().Equal(new Change(ChangeKind.Device, Device), new Change(ChangeKind.Device, other));
        devices.Started.Should().Be(1);
        held.SetResult([1]);
        (await devices.NextAsync()).SetResult([2]);
    }

    [Fact]
    public void A_message_keeps_what_it_can_name_and_skips_what_another_release_added()
    {
        var read = new ChangeMessage(
            [new ChangedGroup("Devices", ["Room"]), new ChangedGroup("Matter", ["AnEntityOfLater"]), new ChangedGroup("Later", null)],
            [new ChangedKind("Room", null, false), new ChangedKind("Later", [Device], true)]).Read();

        read.Groups.Should().BeEquivalentTo([ConfigGroup.Devices, ConfigGroup.Matter]);
        read.EntitiesOf(ConfigGroup.Devices).Should().Equal(typeof(Room));
        read.EntitiesOf(ConfigGroup.Matter).Should().BeNull();
        read.Changes.Should().Equal(new Change(ChangeKind.Room));
    }

    [Fact]
    public async Task Messages_that_may_have_been_lost_reconcile_followers_and_reload_every_group()
    {
        var reconcile = channel.ReconcileAsync(CancellationToken.None);
        (await devices.NextAsync()).SetResult([1]);
        (await references.NextAsync()).SetResult([2]);
        await reconcile.Guarded();

        replica.Reconciled.Should().Be(1);
        devices.Asked.Should().Equal([null]);
    }

    [Fact]
    public async Task Clients_are_told_only_after_the_reload_even_when_the_writer_stopped_waiting_for_it()
    {
        var publish = channel.PublishAsync(
            DevicesChange.With(new Change(ChangeKind.Device, Device)), CancellationToken.None);
        var load = await devices.NextAsync();
        await time.TimerStartedAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromSeconds(5));
        await publish.Guarded();

        clients.Told.Should().BeEmpty();
        load.SetResult([1]);

        (await clients.NextAsync()).Should().Equal(new Change(ChangeKind.Device, Device));
    }

    [Fact]
    public async Task A_received_change_reaches_clients_after_this_replicas_reload()
    {
        var change = DevicesChange.With(new Change(ChangeKind.Room, Device));

        await channel.ReceiveAsync(ChangeMessage.Of(change), CancellationToken.None);
        var load = await devices.NextAsync();
        clients.Told.Should().BeEmpty();
        load.SetResult([1]);

        (await clients.NextAsync()).Should().Equal(new Change(ChangeKind.Room, Device));
    }

    [Fact]
    public async Task Clients_learn_that_changes_were_missed_after_the_reload_and_only_after_a_loss()
    {
        var reconcile = channel.ReconcileAsync(CancellationToken.None);
        (await devices.NextAsync()).SetResult([1]);
        (await references.NextAsync()).SetResult([2]);
        await reconcile.Guarded();
        clients.Missed.Should().Be(0);

        var afterLoss = channel.ReconcileAfterLossAsync(CancellationToken.None);
        var load = await devices.NextAsync();
        clients.Missed.Should().Be(0);
        load.SetResult([1]);
        (await references.NextAsync()).SetResult([2]);
        await afterLoss.Guarded();

        clients.Missed.Should().Be(1);
    }

    private IEnumerable<string> ToldGroups() =>
        bus.Published.SelectMany(sent => ((ChangeMessage)sent.Item2!).Groups).Select(group => group.Group);

    private sealed class RecordedClients : IClientChangeListener
    {
        private readonly System.Threading.Channels.Channel<Change[]> told = System.Threading.Channels.Channel.CreateUnbounded<Change[]>();

        public List<Change> Told { get; } = [];

        public int Missed { get; private set; }

        public void Changed(IReadOnlyCollection<Change> changes)
        {
            Told.AddRange(changes);
            told.Writer.TryWrite([.. changes]);
        }

        public Task MissedAsync(CancellationToken ct)
        {
            Missed++;
            return Task.CompletedTask;
        }

        public Task<Change[]> NextAsync() => told.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class RecordedReplica(ChangeKind kind) : IReplicaChangeFollower
    {
        public List<Change> Applied { get; } = [];

        public int Reconciled { get; private set; }

        public bool Fails { get; set; }

        public IReadOnlySet<ChangeKind> Kinds { get; } = new HashSet<ChangeKind> { kind };

        public Task ApplyAsync(IReadOnlyList<Change> changes, CancellationToken ct)
        {
            Applied.AddRange(changes);
            return Fails ? Task.FromException(new InvalidOperationException("no cache")) : Task.CompletedTask;
        }

        public Task ReconcileAsync(CancellationToken ct)
        {
            Reconciled++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordedWriter(ChangeKind kind) : IWriterChangeFollower
    {
        public List<Change> Applied { get; } = [];

        public IReadOnlySet<ChangeKind> Kinds { get; } = new HashSet<ChangeKind> { kind };

        public Task ApplyAsync(IReadOnlyList<Change> changes, CancellationToken ct)
        {
            Applied.AddRange(changes);
            return Task.CompletedTask;
        }
    }
}
