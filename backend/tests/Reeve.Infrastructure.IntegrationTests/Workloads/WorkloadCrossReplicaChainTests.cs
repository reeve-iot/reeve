using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using static Reeve.Infrastructure.IntegrationTests.Workloads.CrossReplicaObservationHarness;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("RedisIntegration")]
public sealed class WorkloadCrossReplicaChainTests(RedisContainerFixture redis) : IAsyncLifetime
{
    private readonly CrossReplicaObservationHarness _harness = new(redis);

    public ValueTask InitializeAsync() => new ValueTask(_harness.InitializeAsync());

    public ValueTask DisposeAsync() => new ValueTask(_harness.DisposeAsync());

    [Fact]
    public async Task A_predecessor_whose_presence_entry_is_already_gone_is_still_drained_through_the_chain()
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

        _harness.Device.Emit(7);
        await EventuallyAsync(() => _harness.Device.Acked == 10, "the owner took the tail B has not read");
        await sessionA.CloseAsync("the adapter went away");
        await sessionA.Ended.WaitAsync(Deadline);
        await EventuallyAsync(async () => await a.Registry.GetSessionAsync(_harness.Instance) is null,
            "A's presence entry is gone before B says HELLO");

        var sessionB = await b.ConnectAsync();
        _harness.Device.Emit(5);
        await EventuallyAsync(() => b.Plugin.State.Count == 15, "B holds every frame the device reported");
        await EventuallyAsync(async () => await _harness.Store.ReadCursorAsync(_harness.Instance) is { LastQ: 5 },
            "the new owner's own frames reached the stream");

        b.Plugin.Delivered.Should().Equal(
            [.. Frames(4, 10).Select(f => $"observe:{f}"), .. Frames(11, 15).Select(f => $"ingest:{f}")],
            "presence is not what the chain is read from: B drained its predecessor's tail before its own frames");
        b.Plugin.Gaps.Should().BeEmpty("a predecessor that closed cleanly leaves the new owner nothing to recover");
        (await _harness.ChainAsync()).Should().Equal([
            $"open:{sessionA.Tag}", .. Enumerable.Range(1, 10).Select(q => $"data:{sessionA.Tag}:{q}"),
            $"close:{sessionA.Tag}:10", $"open:{sessionB.Tag}:prior={sessionA.Tag}:clean=1",
            .. Enumerable.Range(1, 5).Select(q => $"data:{sessionB.Tag}:{q}")]);
        _harness.AllPlugins().Should().NotBeEmpty().And.OnlyContain(p => p.MaxConcurrent == 1 && p.Duplicates.Count == 0);
    }

    [Fact]
    public async Task Three_owners_in_a_row_skip_no_session_and_a_replica_that_only_reads_sees_every_open_in_order()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B");
        var c = await _harness.StartReplicaAsync("replica-C");
        var d = await _harness.StartReplicaAsync("replica-D");

        var sessionA = await a.ConnectAsync();
        _harness.Device.Emit(5);
        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.SessionId == sessionA.SessionId,
            "A owns the chain");

        var sessionB = await b.ConnectAsync();
        _harness.Device.Emit(5);
        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.SessionId == sessionB.SessionId,
            "B took the chain from A");
        var sessionC = await c.ConnectAsync();
        _harness.Device.Emit(5);

        await EventuallyAsync(() => a.Plugin.State.Count == 15 && b.Plugin.State.Count == 15
                                    && c.Plugin.State.Count == 15 && d.Plugin.State.Count == 15,
            "every replica holds every frame");
        await sessionA.Ended.WaitAsync(Deadline);
        await sessionB.Ended.WaitAsync(Deadline);

        (await _harness.OpensAsync()).Should().Equal(
            $"open:{sessionA.Tag}", $"open:{sessionB.Tag}:prior={sessionA.Tag}:clean=1",
            $"open:{sessionC.Tag}:prior={sessionB.Tag}:clean=1");
        foreach (var replica in new[] { a, b, c, d })
        {
            replica.Plugin.State.Should().Equal(Frames(1, 15), "no session was skipped on any replica");
            replica.Plugin.Duplicates.Should().BeEmpty("nothing is delivered twice; it was called {0}",
                string.Join(",", replica.Plugin.Calls));
            replica.Plugin.MaxConcurrent.Should().Be(1);
        }

        d.Plugin.Delivered.Should().Equal([.. Frames(1, 15).Select(f => $"observe:{f}")],
            "a replica that only reads walks the whole chain in q order");
        d.Plugin.Gaps.Should().NotContain(ObservationGapReason.SequenceJump);
        d.Plugin.Gaps.Should().NotContain(ObservationGapReason.ChainBroken);
    }

    [Fact]
    public async Task An_owner_whose_supersede_nudge_was_lost_still_closes_on_the_pending_its_next_heartbeat_reports()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B", pollMs: 600_000, reading: false);
        b.Nudges.DropTerminate = true;

        var sessionA = await a.ConnectAsync();
        await EventuallyAsync(async () => (await _harness.Store.ReadCheckpointAsync(_harness.Instance))?.SessionId == sessionA.SessionId,
            "the first owner published the checkpoint its handover ends with");
        _harness.Device.Emit(3);
        await EventuallyAsync(async () => await _harness.Store.ReadCheckpointAsync(_harness.Instance) is { Complete: true, Q: 3 },
            "the first owner vouched for a state holding its first frames");
        await b.StartReadingAsync();
        await EventuallyAsync(() => b.Plugin.State.Count == 3, "B restored that checkpoint and stopped there");
        _harness.Device.Emit(7);
        await EventuallyAsync(() => _harness.Device.Acked == 10, "the owner took the tail B has not read");

        var sessionB = await b.ConnectAsync();
        _harness.Device.Emit(5);
        await sessionA.Ended.WaitAsync(Deadline);
        await EventuallyAsync(() => b.Plugin.State.Count == 15, "B holds every frame the device reported");
        await EventuallyAsync(async () => await _harness.Store.ReadCursorAsync(_harness.Instance) is { LastQ: 5 },
            "the new owner's own frames reached the stream");

        b.Nudges.Dropped.Should().BeGreaterThan(0, "the test only proves anything if the nudge really was lost");
        b.Plugin.Delivered.Should().Equal(
            [.. Frames(4, 10).Select(f => $"observe:{f}"), .. Frames(11, 15).Select(f => $"ingest:{f}")],
            "a close reached through pending ends exactly where the nudged one does");
        b.Plugin.Gaps.Should().BeEmpty();
        (await _harness.ChainAsync()).Should().Equal([
            $"open:{sessionA.Tag}", .. Enumerable.Range(1, 10).Select(q => $"data:{sessionA.Tag}:{q}"),
            $"close:{sessionA.Tag}:10", $"open:{sessionB.Tag}:prior={sessionA.Tag}:clean=1",
            .. Enumerable.Range(1, 5).Select(q => $"data:{sessionB.Tag}:{q}")]);
        _harness.AllPlugins().Should().NotBeEmpty().And.OnlyContain(p => p.MaxConcurrent == 1 && p.Duplicates.Count == 0);
    }

    [Fact]
    public async Task A_same_replica_supersede_waits_for_the_ingestor_the_superseded_loop_is_stuck_in()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var c = await _harness.StartReplicaAsync("replica-C");

        var session1 = await a.ConnectAsync();
        _harness.Device.Emit(3);
        await EventuallyAsync(() => a.Plugin.Delivered.Contains("ingest:f3"), "the first local session is ingesting");

        var stuck = a.Plugin.HoldAt("ingest:f4");
        _harness.Device.Emit(1);
        await stuck.Reached.WaitAsync(Deadline);

        var session2 = await a.ConnectAsync();
        _harness.Device.Emit(2);
        await EventuallyAsync(() => _harness.Device.AckedBy(session2).Count == 2,
            "the new session acked its frames while the old loop is stuck inside the plugin");
        a.Plugin.Delivered.Should().NotContain("ingest:f5", "the new session's frames wait on the loop before them");
        a.Plugin.MaxConcurrent.Should().Be(1, "a held call is not something a later session may run beside");

        stuck.Release();
        await EventuallyAsync(() => a.Plugin.State.Count == 6 && c.Plugin.State.Count == 6, "every frame reached both replicas");
        await session1.Ended.WaitAsync(Deadline);

        var delivered = a.Plugin.Delivered.ToList();
        delivered.IndexOf("ingest:f5").Should().BeGreaterThan(delivered.IndexOf("ingest:f4"),
            "the new session's first frame was delivered only after the held call returned; A was called {0}",
            string.Join(",", a.Plugin.Calls));
        a.Plugin.MaxConcurrent.Should().Be(1, "the observer and every session's ingestor take turns");
        a.Plugin.Duplicates.Should().BeEmpty("nothing is delivered twice; A was called {0}", string.Join(",", a.Plugin.Calls));
        a.Plugin.State.Should().Equal(Frames(1, 6));
        c.Plugin.State.Should().Equal(Frames(1, 6));
        c.Plugin.Duplicates.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_reply_on_the_new_owners_session_is_answered_while_its_drain_still_holds_the_frames()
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

        var slow = b.Plugin.HoldAt("observe:f4");
        var sessionB = await b.ConnectAsync();
        _harness.Device.Emit(2);
        await slow.Reached.WaitAsync(Deadline);

        var command = _harness.Device.Reply();
        await sessionB.RepliedAsync(command).WaitAsync(Deadline);

        b.Plugin.Delivered.Should().NotContain("ingest:f7", "the drain still holds this session's own frames");
        b.Plugin.Delivered.Should().NotContain("observe:f5", "the drain is still inside the frame before it");

        slow.Release();
        await EventuallyAsync(() => b.Plugin.State.Count == 8, "B holds every frame once the drain ends");
        b.Plugin.Delivered.Should().Equal(
            [.. Frames(4, 6).Select(f => $"observe:{f}"), .. Frames(7, 8).Select(f => $"ingest:{f}")],
            "the reply came back first and the buffered frames still arrived in order");
        b.Plugin.Gaps.Should().BeEmpty();
        _harness.AllPlugins().Should().NotBeEmpty().And.OnlyContain(p => p.MaxConcurrent == 1 && p.Duplicates.Count == 0);
    }
}
