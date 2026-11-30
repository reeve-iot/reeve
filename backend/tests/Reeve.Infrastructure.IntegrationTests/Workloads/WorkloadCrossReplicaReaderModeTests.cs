using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using static Reeve.Infrastructure.IntegrationTests.Workloads.CrossReplicaObservationHarness;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("RedisIntegration")]
public sealed class WorkloadCrossReplicaReaderModeTests(RedisContainerFixture redis) : IAsyncLifetime
{
    private const string Requested = ObservationReaderSchedule.RequestedCause;
    private const string Timer = ObservationReaderSchedule.TimerCause;

    private readonly CrossReplicaObservationHarness _harness = new(redis);

    public ValueTask InitializeAsync() => new ValueTask(_harness.InitializeAsync());

    public ValueTask DisposeAsync() => new ValueTask(_harness.DisposeAsync());

    [Fact]
    public async Task Interrupt_replicas_read_what_the_owner_appends_on_its_hint_without_a_full_round()
    {
        var a = await _harness.StartReplicaAsync("replica-A", readerMode: ObservationReaderMode.Interrupt, idlePollMs: 30_000);
        var b = await _harness.StartReplicaAsync("replica-B", readerMode: ObservationReaderMode.Interrupt, idlePollMs: 30_000);
        var c = await _harness.StartReplicaAsync("replica-C", readerMode: ObservationReaderMode.Interrupt, idlePollMs: 30_000);
        await a.ConnectAsync();
        await EventuallyAsync(() => b.ReaderRoundsCaused(Requested) >= 1 && c.ReaderRoundsCaused(Requested) >= 1,
            "B and C subscribed, and each subscription asked for the full round that follows it");
        var (fullB, dirtyB) = (b.ReaderRounds("full"), b.ReaderRounds("dirty"));
        var (fullC, dirtyC) = (c.ReaderRounds("full"), c.ReaderRounds("dirty"));

        _harness.Device.Emit(3);

        await EventuallyAsync(() => b.Plugin.State.Count == 3 && b.ReaderRounds("dirty") > dirtyB
                                    && c.Plugin.State.Count == 3 && c.ReaderRounds("dirty") > dirtyC,
            "B and C applied what A appended, each on a round a hint started");
        b.ReaderRounds("full").Should().Be(fullB, "B's next full round is thirty seconds away");
        c.ReaderRounds("full").Should().Be(fullC, "C's next full round is thirty seconds away");
        await EventuallyAsync(() => a.HintsPublished > 0, "A counted the hints it handed to the bus");
    }

    [Fact]
    public async Task A_replica_that_hears_no_hint_reads_every_frame_on_its_next_full_round()
    {
        var a = await _harness.StartReplicaAsync("replica-A", readerMode: ObservationReaderMode.Interrupt, idlePollMs: 1_000);
        var b = await _harness.StartReplicaAsync("replica-B", readerMode: ObservationReaderMode.Interrupt, idlePollMs: 1_000);
        a.Nudges.DropObservationHints = true;
        await a.ConnectAsync();
        await EventuallyAsync(() => b.ReaderRoundsCaused(Requested) >= 1, "B's startup rounds are behind it");
        var timers = b.ReaderRoundsCaused(Timer);

        _harness.Device.Emit(3);

        var seen = timers;
        await EventuallyAsync(() => b.Plugin.State.Count == 3 && (seen = b.ReaderRoundsCaused(Timer)) > timers,
            "B applied what A appended with every hint lost");
        seen.Should().BeInRange(timers + 1, timers + 4);
        b.ReaderRounds("dirty").Should().Be(0, "no hint reached B");
        await EventuallyAsync(() => a.Nudges.Dropped > 0, "A did publish, and the bus lost it");
    }

    [Fact]
    public async Task A_subscription_redis_killed_is_restored_with_a_full_round_and_carries_hints_again()
    {
        var a = await _harness.StartReplicaAsync("replica-A", readerMode: ObservationReaderMode.Interrupt, idlePollMs: 30_000);
        var b = await _harness.StartReplicaAsync("replica-B", readerMode: ObservationReaderMode.Interrupt, idlePollMs: 30_000);
        await a.ConnectAsync();
        await EventuallyAsync(() => b.ReaderRoundsCaused(Requested) >= 1, "B subscribed and read everything once");
        var channelsA = await _harness.SubscribedChannelsAsync("replica-A");
        var channelsB = await _harness.SubscribedChannelsAsync("replica-B");
        channelsA.Should().NotBeNull();
        channelsB.Should().NotBeNull();
        var requested = b.ReaderRoundsCaused(Requested);

        (await _harness.KillSubscriptionsAsync()).Should().Be(2, "A and B each hold one pub/sub connection");

        await EventuallyAsync(() => b.ReaderRoundsCaused(Requested) > requested,
            "B's reconnect asked for a full round, since hints sent while it was down are gone");
        await EventuallyAsync(async () => await _harness.SubscribedChannelsAsync("replica-A") == channelsA
                                          && await _harness.SubscribedChannelsAsync("replica-B") == channelsB,
            "A's and B's new connections hold every channel again");
        var (timers, dirty) = (b.ReaderRoundsCaused(Timer), b.ReaderRounds("dirty"));

        _harness.Device.Emit(3);

        await EventuallyAsync(() => b.Plugin.State.Count == 3 && b.ReaderRounds("dirty") > dirty,
            "B applied what A appended, on a round a hint started");
        b.ReaderRoundsCaused(Timer).Should().Be(timers, "B's next timer round is thirty seconds away");
    }

    [Fact]
    public async Task A_polling_owner_hands_no_hint_to_the_bus_and_its_peer_reads_on_its_interval()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B");
        await a.ConnectAsync();

        _harness.Device.Emit(3);
        await EventuallyAsync(() => b.Plugin.State.Count == 3, "B polled what A appended");
        _harness.Device.Emit(1);
        await EventuallyAsync(() => b.Plugin.State.Count == 4, "B polled A's next append");

        a.Nudges.Hints.Should().Be(0);
    }
}
