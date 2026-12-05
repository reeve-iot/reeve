using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using static Reeve.Infrastructure.IntegrationTests.Workloads.CrossReplicaObservationHarness;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("RedisIntegration")]
public sealed class WorkloadCrossReplicaFailureTests(RedisContainerFixture redis) : IAsyncLifetime
{
    private readonly CrossReplicaObservationHarness _harness = new(redis);

    public ValueTask InitializeAsync() => new ValueTask(_harness.InitializeAsync());

    public ValueTask DisposeAsync() => new ValueTask(_harness.DisposeAsync());

    [Fact]
    public async Task A_handover_buffer_filled_past_its_own_cap_is_released_early_and_loses_no_frame_from_ingestion()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B", pollMs: 600_000, reading: false,
            handoverBufferBytes: BufferCost(7, 9));

        var sessionA = await a.ConnectAsync();
        await EventuallyAsync(async () => (await _harness.Store.ReadCheckpointAsync(_harness.Instance))?.SessionId == sessionA.SessionId,
            "the first owner published the checkpoint its handover ends with");
        _harness.Device.Emit(3);
        await EventuallyAsync(async () => await _harness.Store.ReadCheckpointAsync(_harness.Instance) is { Complete: true, Q: 3 },
            "the first owner vouched for a state holding its first frames");
        await b.StartReadingAsync();
        await EventuallyAsync(() => b.Plugin.State.Count == 3, "B restored that checkpoint and stopped there");
        _harness.Device.Emit(3);
        await EventuallyAsync(() => _harness.Device.Acked == 6, "the owner took the tail B has not read");

        var slow = b.Plugin.HoldAt("observe:f4");
        var sessionB = await b.ConnectAsync();
        await slow.Reached.WaitAsync(Deadline);
        _harness.Device.Emit(4);
        await EventuallyAsync(() => _harness.Device.AckedBy(sessionB).Count == 4,
            "the new owner acked every frame, including the one its buffer had no room for");
        await EventuallyAsync(() => b.HandoverOutcomes().Contains(ObservationHandover.BufferFullOutcome),
            "the handover recorded the buffer's cap as what ended it while its drain was still held, not the drain timeout");

        slow.Release();
        await EventuallyAsync(() => b.Plugin.Gaps.Contains(ObservationGapReason.OwnerIncomplete)
                                    && b.Plugin.Delivered.Count(d => d.StartsWith("ingest:", StringComparison.Ordinal)) == 4,
            "the owner reported an incomplete view and then flushed what it held");

        b.HandoverOutcomes().Should().NotContain(ObservationHandover.TimeoutOutcome);
        (await _harness.OpensAsync()).Should().Contain($"open:{sessionB.Tag}:prior={sessionA.Tag}:clean=1",
            "its predecessor closed cleanly, so nothing but its buffer's cap can have left this owner unable to vouch");
        b.Plugin.Gaps.Should().NotContain(ObservationGapReason.SequenceJump)
            .And.NotContain(ObservationGapReason.ChainBroken)
            .And.NotContain(ObservationGapReason.SessionEndedUnclean);
        b.Plugin.Delivered.Where(d => d.StartsWith("ingest:", StringComparison.Ordinal)).Should()
            .Equal([.. _harness.Device.AckedBy(sessionB).Select(f => $"ingest:{f}")],
                "no frame is lost from ingestion: every frame the new owner acked reached the plugin, in arrival order");
        b.Plugin.Duplicates.Should().BeEmpty("B was called {0}", string.Join(",", b.Plugin.Calls));
        b.Plugin.State.Should().Equal(Frames(1, 10), "the plugin re-read what the owner could not vouch for");
        await EventuallyAsync(async () => await _harness.Store.ReadCheckpointAsync(_harness.Instance) is { } checkpoint
                                          && checkpoint.SessionId == sessionB.SessionId && checkpoint.Q == sessionB.LastAssignedQ,
            "a release that flushes drops no frame, so no checkpoint of that session is capped below one");
        await EventuallyAsync(async () => await _harness.Store.ReadCursorAsync(_harness.Instance) is { LastQ: 4 },
            "the frame the buffer had no room for still reached the stream");
        (await _harness.ChainAsync()).Should().Contain($"data:{sessionB.Tag}:4", "the stream holds the frame that did not fit");
    }

    [Fact]
    public async Task The_second_instance_to_reserve_the_process_handover_budget_is_the_one_released_early()
    {
        var a = await _harness.StartReplicaAsync("replica-A", second: true);
        var b = await _harness.StartReplicaAsync("replica-B", pollMs: 600_000, reading: false, second: true,
            handoverBufferBytes: BufferCost(7, 10), handoverProcessBytes: BufferCost(7, 10));

        var firstOwner = await a.ConnectAsync();
        var secondOwner = await a.ConnectSecondAsync();
        _harness.Device.Emit(3);
        _harness.SecondDevice.Emit(3);
        await EventuallyAsync(async () =>
                await _harness.Store.ReadCheckpointAsync(_harness.Instance) is { Complete: true, Q: 3 } one
                && one.SessionId == firstOwner.SessionId
                && await _harness.Store.ReadCheckpointAsync(_harness.Second) is { Complete: true, Q: 3 } other
                && other.SessionId == secondOwner.SessionId,
            "both owners vouched for a state holding their first frames");
        await b.StartReadingAsync();
        await EventuallyAsync(() => b.Plugin.State.Count == 3 && b.SecondPlugin.State.Count == 3,
            "B restored both checkpoints and stopped there");
        _harness.Device.Emit(3);
        _harness.SecondDevice.Emit(3);
        await EventuallyAsync(() => _harness.Device.Acked == 6 && _harness.SecondDevice.Acked == 6,
            "both owners took the tail B has not read");

        var drainOne = b.Plugin.HoldAt("observe:f4");
        var drainTwo = b.SecondPlugin.HoldAt("observe:f204");
        var sessionOne = await b.ConnectAsync();
        await drainOne.Reached.WaitAsync(Deadline);
        _harness.Device.Emit(4);
        await sessionOne.RepliedAsync(_harness.Device.Reply()).WaitAsync(Deadline);

        var sessionTwo = await b.ConnectSecondAsync();
        await drainTwo.Reached.WaitAsync(Deadline);
        _harness.SecondDevice.Emit(1);
        await EventuallyAsync(() => _harness.SecondDevice.AckedBy(sessionTwo).Count == 1,
            "the second instance's new owner acked the frame the process budget had no room for");
        // The ack reaches the device before the receive loop offers that frame to the handover, so the release below
        // must wait until the overflow has actually let the held drain go.
        await EventuallyAsync(() => b.HandoverOutcomes().Contains(ObservationHandover.BufferFullOutcome),
            "the frame the process budget had no room for released the second handover while its drain was still held");

        drainTwo.Release();
        await EventuallyAsync(() => b.SecondPlugin.Gaps.Contains(ObservationGapReason.OwnerIncomplete),
            "the instance that asked second is the one that gives up on its drain");
        b.Plugin.Gaps.Should().NotContain(ObservationGapReason.OwnerIncomplete,
            "the instance that reserved first is still draining and has given up on nothing");

        drainOne.Release();
        await EventuallyAsync(() => b.Plugin.State.Count == 10, "the first instance's buffer flushed whole");
        b.Plugin.Gaps.Should().BeEmpty("the first instance drained whole; its plugin was called {0}",
            string.Join(",", b.Plugin.Calls));
        b.Plugin.Delivered.Should().Equal(
            [.. Frames(4, 6).Select(f => $"observe:{f}"), .. Frames(7, 10).Select(f => $"ingest:{f}")],
            "the drain that kept its budget handed the tail over before its own frames");
        await EventuallyAsync(() => b.SecondPlugin.Delivered.Contains("ingest:f207"),
            "ingestion carries on for the instance whose buffer was let go of");
        await EventuallyAsync(() => b.HandoverOutcomes().Count(o => o == ObservationHandover.BufferFullOutcome) == 1,
            "exactly one of the two handovers recorded the process cap as what released it");
        b.HandoverOutcomes().Should().NotContain(ObservationHandover.TimeoutOutcome);
        _harness.AllPlugins().Should().NotBeEmpty().And.OnlyContain(p => p.MaxConcurrent == 1 && p.Duplicates.Count == 0);
        b.SecondPlugin.Duplicates.Should().BeEmpty("the second instance was called {0}", string.Join(",", b.SecondPlugin.Calls));
    }

    [Fact]
    public async Task A_new_owner_whose_Redis_is_gone_at_the_open_releases_at_once_and_still_answers_a_command()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B", pollMs: 600_000, reading: false);

        var sessionA = await a.ConnectAsync();
        await EventuallyAsync(async () => (await _harness.Store.ReadCheckpointAsync(_harness.Instance))?.SessionId == sessionA.SessionId,
            "the first owner published the checkpoint its handover ends with");
        _harness.Device.Emit(3);
        await EventuallyAsync(async () => await _harness.Store.ReadCheckpointAsync(_harness.Instance) is { Complete: true, Q: 3 },
            "the first owner vouched for a state holding its first frames");
        await b.StartReadingAsync();
        await EventuallyAsync(() => b.Plugin.State.Count == 3, "B restored that checkpoint and stopped there");
        _harness.Device.Emit(3);
        await EventuallyAsync(() => _harness.Device.Acked == 6, "the owner took the tail B has not read");

        b.Outage.Broken = true;
        var sessionB = await b.ConnectAsync();
        _harness.Device.Emit(2);
        await sessionB.RepliedAsync(_harness.Device.Reply()).WaitAsync(Deadline);
        await EventuallyAsync(() => b.Plugin.Gaps.Contains(ObservationGapReason.OwnerIncomplete),
            "an open that cannot reach Redis is released rather than waited out");

        await EventuallyAsync(() => b.HandoverOutcomes().Contains(ObservationHandover.RedisErrorOutcome),
            "the handover recorded the unreachable Redis as what ended it, not the drain timeout");
        b.HandoverOutcomes().Should().NotContain(ObservationHandover.TimeoutOutcome);
        await EventuallyAsync(() => b.Plugin.Delivered.Count(d => d.StartsWith("ingest:", StringComparison.Ordinal)) == 2,
            "ingestion is unaffected by a Redis that cannot be reached");
        b.Plugin.Delivered.Where(d => d.StartsWith("ingest:", StringComparison.Ordinal)).Should()
            .Equal([.. _harness.Device.AckedBy(sessionB).Select(f => $"ingest:{f}")],
                "every frame the new owner acked reached the plugin, in arrival order");
        (await _harness.ChainAsync()).Should().NotContain(e => e.Contains(sessionB.Tag, StringComparison.Ordinal),
            "the session never opened a chain, which is what its handover gave up waiting for");
        b.Outage.Broken = false;
    }

    [Fact]
    public async Task An_owner_whose_heartbeats_are_blocked_closes_its_connection_on_the_reply_that_says_it_is_not_current()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B");
        b.Nudges.DropTerminate = true;
        a.Outage.Block("HeartbeatAsync");

        var sessionA = await a.ConnectAsync();
        _harness.Device.Emit(3);
        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.LastQ == 3,
            "the old owner still appends while its heartbeats are blocked");

        var sessionB = await b.ConnectAsync(_harness.Spare);
        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.Pending == sessionB.Tag,
            "the new connection waits for a close the old owner never hears of");
        sessionA.Ended.IsCompleted.Should().BeFalse("nothing has told the old owner that it was superseded");

        b.Time.Skip(Grace);
        await EventuallyAsync(async () => (await _harness.OpensAsync()).Any(o => o.StartsWith($"open:{sessionB.Tag}",
            StringComparison.Ordinal)), "the new owner forced its open once the grace had passed");

        _harness.Device.Emit(1);
        await sessionA.Ended.WaitAsync(Deadline);
        sessionA.CloseReason.Should().Be(ObservationSessionWriter.SupersededReason,
            "a writer answered NOT_CURRENT over a presence that names someone else closes its connection");
        (await a.Registry.GetSessionAsync(_harness.Instance))?.SessionId.Should().Be(sessionB.SessionId,
            "presence no longer names the session that was ingesting");

        _harness.Device.Emit(2);
        _harness.Spare.Emit(1);
        await EventuallyAsync(() => b.Plugin.Delivered.Contains("ingest:f101"),
            "the new owner ingests from the connection that replaced it");
        a.Plugin.Delivered.Should().NotContain(["ingest:f5", "ingest:f6"], "the old session's frames stopped reaching the plugin");
        _harness.Device.AckedBy(sessionA).Should().Equal(Frames(1, 4), "the old socket acked nothing after its close");
        (await _harness.OpensAsync()).Should().Equal($"open:{sessionA.Tag}",
            $"open:{sessionB.Tag}:prior={sessionA.Tag}:clean=0");
        b.Plugin.Gaps.Should().Contain(ObservationGapReason.OwnerIncomplete,
            "an open forced over a live owner leaves the new one unable to vouch for its view");
    }

    [Fact]
    public async Task A_session_on_a_replica_without_the_flag_joins_the_chain_and_a_later_checkpoint_makes_the_others_whole()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var m = await _harness.StartReplicaAsync("replica-M", enabled: false);
        var c = await _harness.StartReplicaAsync("replica-C");

        var sessionA = await a.ConnectAsync();
        _harness.Device.Emit(3);
        await EventuallyAsync(() => c.Plugin.State.Count == 3, "the third replica read the first owner's frames");

        var sessionM = await m.ConnectAsync();
        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.SessionId == sessionM.SessionId,
            "the replica without the flag took the chain over");
        await sessionA.Ended.WaitAsync(Deadline);
        _harness.Device.Emit(4);
        await EventuallyAsync(() => m.Plugin.State.Count == 4, "it ingests what the device reports");
        await EventuallyAsync(() => a.Plugin.Gaps.Contains(ObservationGapReason.NotReplicated)
                                    && c.Plugin.Gaps.Contains(ObservationGapReason.NotReplicated),
            "every replicating replica is told the span it covers is not being replicated");

        (await _harness.ChainAsync()).Should().NotContain(e => e.StartsWith($"data:{sessionM.Tag}", StringComparison.Ordinal),
            "a session that replicates nothing appends nothing");
        a.Plugin.State.Should().Equal(Frames(1, 3), "nothing of that span reached the replicas");
        c.Plugin.State.Should().Equal(Frames(1, 3));
        a.Readers.Find(_harness.Instance)!.Complete.Should().BeFalse("the gap the span left is open on every replica");
        c.Readers.Find(_harness.Instance)!.Complete.Should().BeFalse();

        await sessionM.CloseAsync("the adapter moved on");
        await sessionM.Ended.WaitAsync(Deadline);
        var sessionC = await c.ConnectAsync();
        _harness.Device.Emit(2);
        await EventuallyAsync(() => c.Plugin.Gaps.Contains(ObservationGapReason.OwnerIncomplete),
            "the next replicating owner cannot vouch for the span it did not see");
        await EventuallyAsync(() =>
        {
            a.Time.SkipWallClock(TimeSpan.FromSeconds(30));
            return a.Plugin.State.SequenceEqual(Frames(1, 9)) && a.Readers.Find(_harness.Instance)!.Complete;
        }, "the checkpoint the next replicating owner published made the follower whole again");

        c.Plugin.State.Should().Equal(Frames(1, 9), "the new owner re-read what the chain could not hand it");
        (await _harness.ChainAsync()).Should().Equal([
            $"open:{sessionA.Tag}", .. Enumerable.Range(1, 3).Select(q => $"data:{sessionA.Tag}:{q}"),
            $"close:{sessionA.Tag}:3", $"open:{sessionM.Tag}:prior={sessionA.Tag}:clean=1", $"close:{sessionM.Tag}:0",
            $"open:{sessionC.Tag}:prior={sessionM.Tag}:clean=1",
            .. Enumerable.Range(1, 2).Select(q => $"data:{sessionC.Tag}:{q}")]);
        a.Plugin.Duplicates.Should().BeEmpty("A was called {0}", string.Join(",", a.Plugin.Calls));
    }

    [Fact]
    public async Task A_short_opt_off_session_leaves_a_gap_before_the_next_replicating_owner()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var m = await _harness.StartReplicaAsync("replica-M", enabled: false);
        var c = await _harness.StartReplicaAsync("replica-C");

        var sessionM = await m.ConnectAsync();
        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.SessionId == sessionM.SessionId,
            "the non-replicating session announces its ownership");
        _harness.Device.Emit(2);
        await sessionM.CloseAsync("the adapter moved on");
        await sessionM.Ended.WaitAsync(Deadline);

        await c.ConnectAsync();
        await EventuallyAsync(() => a.Plugin.Gaps.Contains(ObservationGapReason.NotReplicated)
                                    && c.Plugin.Gaps.Contains(ObservationGapReason.NotReplicated),
            "both readers record the short opt-off span immediately");
        a.Readers.Find(_harness.Instance)!.Complete.Should().BeFalse();
        c.Readers.Find(_harness.Instance)!.Complete.Should().BeFalse();
    }
}
