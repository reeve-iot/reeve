using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using static Reeve.Infrastructure.IntegrationTests.Workloads.CrossReplicaObservationHarness;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("RedisIntegration")]
public sealed class WorkloadCrossReplicaObservationTests(RedisContainerFixture redis) : IAsyncLifetime
{
    private readonly CrossReplicaObservationHarness _harness = new(redis);

    public ValueTask InitializeAsync() => new ValueTask(_harness.InitializeAsync());

    public ValueTask DisposeAsync() => new ValueTask(_harness.DisposeAsync());

    [Fact]
    public async Task A_clean_supersede_hands_the_new_owner_its_predecessors_tail_first_and_a_third_replica_sees_it_in_order()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B", pollMs: 600_000, reading: false);
        var c = await _harness.StartReplicaAsync("replica-C", reading: false);

        var sessionA = await a.ConnectAsync();
        await EventuallyAsync(async () => (await _harness.Store.ReadCheckpointAsync(_harness.Instance))?.SessionId == sessionA.SessionId,
            "the first owner published the checkpoint its handover ends with");
        _harness.Device.Emit(3);
        await EventuallyAsync(async () => await _harness.Store.ReadCheckpointAsync(_harness.Instance) is { Complete: true, Q: 3 },
            "the first owner vouched for a state holding its first frames");

        await b.StartReadingAsync();
        await c.StartReadingAsync();
        await EventuallyAsync(() => b.Plugin.State.Count == 3 && c.Plugin.State.Count == 3, "both followers restored it");
        _harness.Device.Emit(17);
        await EventuallyAsync(() => _harness.Device.Acked == 20, "the owner took its tail");
        b.Plugin.State.Should().HaveCount(3, "B has not read any of the tail yet");

        var sessionB = await b.ConnectAsync();
        _harness.Device.Emit(5);

        await EventuallyAsync(() => b.Plugin.State.Count == 25 && c.Plugin.State.Count == 25, "both replicas hold every frame");
        await sessionA.Ended.WaitAsync(Deadline);

        _harness.Device.AckedBy(sessionA).Should().Equal(Frames(1, 20));
        _harness.Device.AckedBy(sessionB).Should().Equal(Frames(21, 25));
        b.Plugin.State.Should().Equal(Frames(1, 25));
        b.Plugin.Delivered.Should().Equal(
            [.. Frames(4, 20).Select(f => $"observe:{f}"), .. Frames(21, 25).Select(f => $"ingest:{f}")],
            "the new owner ingests nothing before its predecessor's tail has been observed");
        b.Plugin.Gaps.Should().BeEmpty("a predecessor that closed cleanly leaves the new owner nothing to recover");
        c.Plugin.State.Should().Equal(Frames(1, 25));
        c.Plugin.Gaps.Should().BeEmpty();
        var follower = c.Readers.Find(_harness.Instance)!;
        (follower.CurrentSession, follower.LastQ, follower.Complete).Should().Be((sessionB.SessionId, 5L, true));

        (await _harness.ChainAsync()).Should().Equal([
            $"open:{sessionA.Tag}", .. Enumerable.Range(1, 20).Select(q => $"data:{sessionA.Tag}:{q}"),
            $"close:{sessionA.Tag}:20", $"open:{sessionB.Tag}:prior={sessionA.Tag}:clean=1",
            .. Enumerable.Range(1, 5).Select(q => $"data:{sessionB.Tag}:{q}")]);
        _harness.AllPlugins().Should().NotBeEmpty().And.OnlyContain(p => p.MaxConcurrent == 1 && p.Duplicates.Count == 0);
    }

    [Fact]
    public async Task An_owner_killed_with_frames_queued_is_forced_past_after_the_grace_and_every_replica_is_told()
    {
        var a = await _harness.StartReplicaAsync("replica-A");
        var b = await _harness.StartReplicaAsync("replica-B");
        var c = await _harness.StartReplicaAsync("replica-C");

        var sessionA = await a.ConnectAsync();
        _harness.Device.Emit(5);
        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.LastQ == 5 && c.Plugin.State.Count == 5,
            "the owner's first frames reached the stream and the third replica");

        a.Outage.Broken = true;
        _harness.Device.Emit(3);
        await EventuallyAsync(() => sessionA.LastAssignedQ == 8, "the owner assigned the frames it can no longer append");
        await a.KillAsync();
        var cursor = (await _harness.Store.ReadCursorAsync(_harness.Instance))!;
        (cursor.SessionId, cursor.LastQ, cursor.Closed).Should().Be((sessionA.SessionId, 5L, false));

        var sessionB = await b.ConnectAsync();
        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.Pending == sessionB.Tag,
            "the new owner waits for a close that is not coming");
        (await _harness.ChainAsync()).Should().NotContain(e => e.StartsWith($"open:{sessionB.Tag}", StringComparison.Ordinal));

        b.Time.Skip(Grace);
        await EventuallyAsync(async () => (await _harness.ChainAsync()).Any(e => e.StartsWith($"open:{sessionB.Tag}", StringComparison.Ordinal)),
            "the new owner forced its open once the grace had passed");
        _harness.Device.Emit(2);

        await EventuallyAsync(() => b.Plugin.State.Contains(Frame(10)) && c.Plugin.State.Contains(Frame(10))
                                    && b.Plugin.Gaps.Contains(ObservationGapReason.OwnerIncomplete)
                                    && c.Plugin.Gaps.Contains(ObservationGapReason.SessionEndedUnclean),
            "both replicas were told what the dead owner took with it");

        (await _harness.ChainAsync()).Should().Contain($"open:{sessionB.Tag}:prior={sessionA.Tag}:clean=0");
        c.Plugin.Gaps.Should().NotContain(ObservationGapReason.OwnerIncomplete, "only the owner reports its own view incomplete");
        b.Plugin.Gaps.Should().NotContain(ObservationGapReason.SessionEndedUnclean,
            "the owner hears of the loss once, as its own view being incomplete");
        c.Plugin.Delivered.Should().NotContain(d => d.EndsWith(":f6", StringComparison.Ordinal)
                                                    || d.EndsWith(":f7", StringComparison.Ordinal)
                                                    || d.EndsWith(":f8", StringComparison.Ordinal));

        b.Plugin.State.Should().Equal(Frames(1, 10));
        await EventuallyAsync(() =>
        {
            c.Time.SkipWallClock(TimeSpan.FromSeconds(30));
            return c.Plugin.State.SequenceEqual(Frames(1, 10)) && c.Readers.Find(_harness.Instance)!.Complete;
        }, "the third replica recovered from the owner's checkpoint");
        _harness.AllPlugins().Should().NotBeEmpty().And.OnlyContain(p => p.MaxConcurrent == 1 && p.Duplicates.Count == 0);
    }

    [Fact]
    public async Task A_same_replica_supersede_delivers_nothing_twice_and_never_runs_the_observer_beside_the_ingestor()
    {
        var b = await _harness.StartReplicaAsync("replica-B");
        var a = await _harness.StartReplicaAsync("replica-A", pollMs: 600_000, pluginDelay: TimeSpan.FromMilliseconds(2));
        var c = await _harness.StartReplicaAsync("replica-C");

        var sessionX = await b.ConnectAsync();
        _harness.Device.Emit(10);
        await EventuallyAsync(async () => (await _harness.Store.ReadCursorAsync(_harness.Instance))?.LastQ == 10, "the first owner appended");

        var session1 = await a.ConnectAsync();
        _harness.Device.Emit(1);
        await EventuallyAsync(() => a.Plugin.Delivered.Contains("ingest:f11"), "the first local session took over");
        _harness.Device.Emit(29);
        await EventuallyAsync(() => a.Plugin.State.Contains(Frame(20)), "the first local session is ingesting");

        var session2 = await a.ConnectAsync();
        _harness.Device.Emit(10);

        await EventuallyAsync(() => a.Plugin.State.Count == 50 && c.Plugin.State.Count == 50, "every frame reached both replicas");
        await sessionX.Ended.WaitAsync(Deadline);
        await session1.Ended.WaitAsync(Deadline);

        _harness.Device.AckedBy(session1).Should().NotBeEmpty();
        _harness.Device.AckedBy(session2).Should().NotBeEmpty();
        a.Plugin.Duplicates.Should().BeEmpty("nothing is delivered twice; A was called {0}", string.Join(",", a.Plugin.Calls));
        a.Plugin.MaxConcurrent.Should().Be(1, "the observer and every session's ingestor take turns");
        a.Plugin.Delivered.Should().Contain(d => d.StartsWith("observe:", StringComparison.Ordinal), "the observer ran on A");
        a.Plugin.State.Should().Equal(Frames(1, 50));
        c.Plugin.State.Should().Equal(Frames(1, 50));
        c.Plugin.Duplicates.Should().BeEmpty();
    }

    [Fact]
    public async Task A_frame_acked_but_never_dispatched_is_reported_as_a_hole_rather_than_counted_as_applied()
    {
        var b = await _harness.StartReplicaAsync("replica-B");
        var a = await _harness.StartReplicaAsync("replica-A", reading: false);
        var sessionX = await b.ConnectAsync();
        await EventuallyAsync(async () => (await _harness.Store.ReadCheckpointAsync(_harness.Instance))?.SessionId == sessionX.SessionId,
            "the first owner published the checkpoint its handover ends with");
        _harness.Device.Emit(3);
        await EventuallyAsync(async () => await _harness.Store.ReadCheckpointAsync(_harness.Instance) is { Complete: true, Q: 3 },
            "the first owner vouched for its frames");
        await a.StartReadingAsync();
        await EventuallyAsync(() => a.Plugin.State.Count == 3, "A restored the complete checkpoint");

        var sessionA = await a.ConnectAsync();
        _harness.Device.Emit(2);
        await EventuallyAsync(() => a.Plugin.State.Contains(Frame(5)), "A took over cleanly and ingests");
        a.Plugin.Gaps.Should().BeEmpty("a clean handover from a complete checkpoint leaves nothing missing");
        await EventuallyAsync(async () => (await _harness.Store.ReadCheckpointAsync(_harness.Instance))?.SessionId == sessionA.SessionId,
            "A published the checkpoint its handover ends with, so the one read below is its own");

        _harness.Device.CloseOnTaking(Frame(6));
        _harness.Device.Emit(1);
        await sessionA.Ended.WaitAsync(Deadline);
        var rounds = a.Readers.Rounds;
        await EventuallyAsync(() => a.Readers.Rounds > rounds + 2, "A's reader polled after the session ended");

        var reader = a.Readers.Find(_harness.Instance)!;
        var recovered = a.Plugin.State.Contains(Frame(6));
        var holed = !reader.Complete && reader.OpenGapReason == ObservationGapReason.OwnerIncomplete;
        (recovered || holed).Should().BeTrue(
            "A either delivered the frame from the stream or reports the hole it left; it was {0}, gap {1}",
            reader.Complete ? "complete" : "incomplete", reader.OpenGapReason);
        (reader.Complete && !recovered).Should().BeFalse("the replica that acked the frame may not call its view whole");
        _harness.Device.AckedBy(sessionA).Should().Equal(Frame(4), Frame(5), Frame(6));
        a.Plugin.Delivered.Should().NotContain("ingest:f6", "its dispatch was cancelled before the sink ran");
        a.Plugin.Duplicates.Should().BeEmpty("only a restore may hand the plugin again what it holds; A was called {0}",
            string.Join(",", a.Plugin.Calls));
        (await _harness.ChainAsync()).Should().Contain($"data:{sessionA.Tag}:3", "the stream still holds it");
        var checkpoint = await _harness.Store.ReadCheckpointAsync(_harness.Instance);
        checkpoint.Should().NotBeNull();
        checkpoint!.SessionId.Should().Be(sessionA.SessionId, "no other session owned the instance since");
        (checkpoint.Q < 3 || !checkpoint.Complete).Should().BeTrue("no checkpoint may vouch for the frame the plugin never saw");
    }
}
