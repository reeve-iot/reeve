using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Api.IntegrationTests.Fixtures;
using Reeve.Cluster;
using Reeve.Cluster.AspNetCore;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class SlotsAcceptanceTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const int Limit = 2;

    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    private ClusterOptions Cluster => factory.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;

    private ClusterMutexOptions RunSlots => factory.Services.GetRequiredService<IOptions<ClusterMutexOptions>>().Value;

    [Fact]
    [Trait("History", "SlotsParallelLimit")]
    public async Task A_Parallel_workflow_started_from_three_replicas_runs_at_most_two_at_once_and_a_finished_runs_place_goes_to_another_replica()
    {
        await StartFleetAsync("slots-limit");
        var held = await HeldWorkflow.CreateAsync(factory, mode: "Parallel", maxConcurrentRuns: Limit);
        Exception? failure = null;
        try
        {
            var triggers = Enumerable.Range(0, 3).SelectMany(_ => factory.Hosts.Select(held.TriggerOn)).ToArray();
            await Waits.UntilAsync(
                () => held.Journal.Runs.Count >= Limit && triggers.Count(trigger => !trigger.IsCompleted) <= Limit,
                "two runs enter their step and every trigger past the limit is dropped");
            held.Journal.Runs.Should().HaveCount(Limit, "nine triggers on three replicas start two runs");
            triggers.Where(trigger => trigger.IsCompleted).Should().NotBeEmpty().And.OnlyContain(trigger => trigger.IsCompletedSuccessfully, "a dropped trigger is not a failure");

            var finished = held.Journal.Runs[0];
            held.Journal.Finish(finished);
            await Waits.UntilAsync(() => finished.ExitedAt is not null, "the finished run leaves its step");
            var next = await held.TriggerUntilAsync(
                () => [.. factory.Hosts.Where(host => FenceSteps.ReplicaIdOf(host) != finished.ReplicaId)],
                run => run.EnteredAt > finished.ExitedAt,
                "another replica takes the finished run's place",
                Overrun);

            Stopwatch.GetElapsedTime(finished.ExitedAt!.Value, next.EnteredAt).Should().BeLessThan(
                RunSlots.TimeToLive - RunSlots.RenewInterval, "the finished run's release frees its place; nothing waits for its time to live");
            await AssertEveryTriggerDroppedAsync(held, factory.Hosts, "both places are held again");
            OverLimit(held.Journal.Runs, Limit).Should().BeEmpty("no instant had more than two runs inside their step");
            (await ValidSlotsAsync(RunSlotKey(held))).Should().Be(Limit);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await EndAsync(held, failure);
        }
    }

    [Fact]
    [Trait("History", "SlotsLoweredLimit")]
    public async Task Lowering_a_Parallel_workflows_limit_refuses_new_runs_and_stops_none_of_those_running()
    {
        await StartFleetAsync("slots-lowered");
        var (b, _) = await factory.PeersAsync();
        var held = await HeldWorkflow.CreateAsync(factory, mode: "Parallel", maxConcurrentRuns: Limit);
        Exception? failure = null;
        try
        {
            var onA = await StartOneAsync(held, factory.Services);
            var onB = await StartOneAsync(held, b.Services);

            var (lowered, elapsed) = await AcceptanceSupport.TimedAsync(() => held.SetLimitAsync(factory, 1));
            using (lowered)
            {
                await AcceptanceSupport.AssertAcknowledgedAsync(factory, lowered, elapsed);
            }

            var loweredAt = Stopwatch.GetTimestamp();
            var beat = HeldWorkflow.HeartbeatOf(factory.Services);
            while (Stopwatch.GetElapsedTime(loweredAt) <= beat + Cluster.RenewTimeout)
            {
                await AssertEveryTriggerDroppedAsync(held, factory.Hosts, "two runs hold places above the lowered limit");
                await Task.Delay(ConnectionHolder.RetryInterval);
            }

            foreach (var run in new[] { onA, onB })
            {
                run.CancelledAt.Should().BeNull("a lowered limit stops no run that holds a place");
                run.Ticks[^1].Should().BeGreaterThan(loweredAt + StopwatchTicks(beat), "the run goes on past its first beat under the new limit");
            }

            held.Journal.Finish(onA);
            await Waits.UntilAsync(() => onA.ExitedAt is not null, "the first run leaves its step");
            await Waits.UntilAsync(async () => await ValidSlotsAsync(RunSlotKey(held)) == 1, "A's run gives its place back");
            await AssertEveryTriggerDroppedAsync(held, factory.Hosts, "the run still holding a place fills the lowered limit");

            onB.CancelledAt.Should().BeNull("a lowered limit stops no run that holds a place, at any of its beats");
            held.Journal.Finish(onB);
            await Waits.UntilAsync(() => onB.ExitedAt is not null, "the second run leaves its step");
            var after = await held.TriggerUntilAsync(
                () => factory.Hosts, run => run.EnteredAt > onB.ExitedAt, "a run starts once the count is below the new limit", Overrun);
            Stopwatch.GetElapsedTime(onB.ExitedAt!.Value, after.EnteredAt).Should().BeLessThan(
                RunSlots.TimeToLive - RunSlots.RenewInterval, "B's release frees its place; nothing waits for its time to live");
            await AssertEveryTriggerDroppedAsync(held, factory.Hosts, "one run fills the lowered limit");
            OverLimit([.. held.Journal.Runs.Where(run => run.EnteredAt > loweredAt)], 1).Should().BeEmpty();
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await EndAsync(held, failure);
        }
    }

    [Fact]
    [Trait("History", "SlotsFencedHolder")]
    public async Task A_fenced_holders_run_is_cancelled_with_its_budget_lost_by_its_next_beat_and_a_peer_runs_past_the_limit_only_until_then()
    {
        await StartFleetAsync("slots-fenced");
        var (b, _) = await factory.PeersAsync();
        var instance = await factory.CreatePluginInstanceAsync("virtual-devices", "Dispatch target");
        await factory.PublishPluginInstanceAsync(instance);
        await Waits.UntilAsync(
            () => factory.Hosts.All(host => host.GetRequiredService<IPluginInstanceManager>().IsInstanceRunning(instance)),
            "every host runs the dispatch target");

        var slack = Cluster.RenewTimeout;
        var beat = HeldWorkflow.HeartbeatOf(factory.Services);
        var stepsBound = beat + RunJournal.CancelTime + RunJournal.TickInterval + slack;
        var held = await HeldWorkflow.CreateAsync(factory, dispatchTo: instance, mode: "Parallel", maxConcurrentRuns: Limit);
        using var asking = new CancellationTokenSource();
        Task<HeldRun>? peerRun = null;
        Exception? failure = null;
        try
        {
            var onB = held.TriggerOn(b.Services);
            var bRun = await held.Journal.FirstAsync(run => run.ReplicaId == b.ReplicaId, "B runs the workflow");
            var aRun = await StartOneAsync(held, factory.Services);
            await Waits.UntilAsync(() => bRun.Dispatches.Count > 0, "B's run dispatches while B serves");
            var step0 = FenceSteps.LeavesServingAsync(b.Services);
            var step4 = FenceSteps.DispatchClosesAsync(b.Services);

            peerRun = held.TriggerUntilAsync(
                () => [.. factory.Hosts.Where(host => host != b.Services)],
                run => run != aRun && run != bRun,
                "a peer takes B's place",
                factory.AckTimeout + Cluster.RenewTimeout + stepsBound + Overrun,
                asking.Token);
            await factory.StallFenceAsync(b.Services);
            var fencedAt = await step0;
            var dispatchClosedAt = await step4.WaitAsync(Overrun);
            (await ValidSlotsAsync(RunSlotKey(held), b.ReplicaId)).Should().Be(0, "fence step 3 ended B's place");
            bRun.ExitedAt.Should().BeNull("B's run is still in its step, so its own release, which follows its end, has not come");

            await Waits.UntilAsync(() => bRun.ExitedAt is not null, "B's run ends", stepsBound + Overrun);
            Stopwatch.GetElapsedTime(fencedAt, bRun.CancelledAt ?? long.MaxValue).Should().BeLessThanOrEqualTo(
                beat + slack, "the heartbeat after step 0 finds the place lost and cancels the run");
            await FluentActions.Awaiting(() => onB.WaitAsync(Overrun)).Should().ThrowAsync<WorkflowRunBudgetLostException>(
                "the beat's re-acquire is refused on a host that is not serving, so the run ends with its budget lost");
            Stopwatch.GetElapsedTime(fencedAt, bRun.Ticks[^1]).Should().BeLessThanOrEqualTo(
                stepsBound, "B's non-dispatch steps go on until its next heartbeat, plus the step in flight");
            bRun.Dispatches.Should().NotBeEmpty().And.OnlyContain(at => at < dispatchClosedAt, "a fenced host dispatches nothing from step 4");

            var next = await peerRun;
            Stopwatch.GetElapsedTime(fencedAt, next.EnteredAt).Should().BeGreaterThan(
                -slack, "B's place is free only from fence step 3, so no peer's run entered before step 0");
            OverLimit(held.Journal.Runs, Limit).Should().NotBeEmpty().And.OnlyContain(
                span => Stopwatch.GetElapsedTime(fencedAt, span.From) > -slack
                    && Stopwatch.GetElapsedTime(fencedAt, span.To) <= stepsBound + RunJournal.TickInterval,
                "more than two run only from step 0 until B's run has ended at its next heartbeat");
            aRun.CancelledAt.Should().BeNull("the serving holder's run is not touched by B's fence");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await SettleAsync(asking, peerRun);
            await EndAsync(held, failure);
        }
    }

    [Fact]
    [Trait("History", "SlotsDrainingHolder")]
    public async Task A_draining_holders_place_is_kept_through_a_held_teardown_past_drain_step_4_and_its_member_lease_and_a_peer_takes_it_only_after_the_release()
    {
        await StartFleetAsync("slots-draining");
        var (b, _) = await factory.PeersAsync();
        var slack = Cluster.RenewTimeout;
        var beat = HeldWorkflow.HeartbeatOf(factory.Services);
        var held = await HeldWorkflow.CreateAsync(factory, mode: "Parallel", maxConcurrentRuns: Limit);
        held.Journal.TeardownHeld = true;
        using var asking = new CancellationTokenSource();
        Task? peersAsk = null;
        var drained = false;
        Exception? failure = null;
        try
        {
            var onB = held.TriggerOn(b.Services);
            var bRun = await held.Journal.FirstAsync(run => run.ReplicaId == b.ReplicaId, "B runs the workflow");
            var (aRun, _) = await StartTriggeredAsync(held, factory.Services);
            var drainStart = FenceSteps.LeavesServingAsync(b.Services);

            var stop = b.DrainAsync(CancellationToken.None);
            drained = true;
            var drainedAt = await drainStart.WaitAsync(Overrun);
            peersAsk = AskUntilCancelledAsync(held, () => [.. factory.Hosts.Where(host => host != b.Services)], asking.Token);

            await Waits.UntilAsync(() => bRun.CancelledAt is not null, "B's run is cancelled", beat + slack + Overrun);
            Stopwatch.GetElapsedTime(drainedAt, bRun.CancelledAt!.Value).Should().BeLessThanOrEqualTo(
                beat + slack, "the first heartbeat after drain start cancels the run");
            await stop.WaitAsync(FencedReplica.Wait);
            (await AcceptanceSupport.MemberStateAsync(factory, b.ReplicaId)).Should().Be("draining", "drain step 4 wrote the row");
            await Waits.UntilAsync(() => LeaseEndedAsync(b.ReplicaId), "the draining member's lease has ended", Cluster.LeaseTtl + Overrun);

            await Task.Delay(RunSlots.TimeToLive);
            bRun.ExitedAt.Should().BeNull("the teardown is still held");
            (await ValidSlotsAsync(RunSlotKey(held), b.ReplicaId)).Should().Be(1, "B's own place is renewed on its own, not with the member lease");

            held.Journal.Finish(bRun);
            var releasedFrom = Stopwatch.GetTimestamp();
            await Waits.UntilAsync(() => bRun.ExitedAt is not null, "B's teardown ends");
            var next = await held.Journal.FirstAsync(
                run => run != aRun && run != bRun, "a peer takes B's place once the coordinator released it", Overrun);
            asking.Cancel();
            await peersAsk;

            next.EnteredAt.Should().BeGreaterThan(releasedFrom, "no peer took B's place before its teardown ended");
            Stopwatch.GetElapsedTime(releasedFrom, next.EnteredAt).Should().BeLessThan(
                RunSlots.TimeToLive - RunSlots.RenewInterval, "B's release frees its place; nothing waits for its time to live");
            next.ReplicaId.Should().NotBe(b.ReplicaId);
            await FluentActions.Awaiting(() => onB.WaitAsync(Overrun)).Should().ThrowAsync<WorkflowRunBudgetLostException>(
                "a draining host's beat cannot take its place back, so the run ends with its budget lost");
            OverLimit(held.Journal.Runs, Limit).Should().BeEmpty("a drain lets no peer exceed the limit");
            aRun.CancelledAt.Should().BeNull("the serving holder's run goes on through a peer's drain");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            asking.Cancel();
            if (peersAsk is not null)
            {
                await peersAsk;
            }

            if (drained)
            {
                await factory.RetireAsync(b);
            }

            await EndAsync(held, failure);
        }
    }

    private async Task StartFleetAsync(string name)
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, name);
    }

    private static async Task<HeldRun> StartOneAsync(HeldWorkflow held, IServiceProvider host) =>
        (await StartTriggeredAsync(held, host)).Run;

    private static async Task<(HeldRun Run, Task Trigger)> StartTriggeredAsync(HeldWorkflow held, IServiceProvider host)
    {
        var replicaId = FenceSteps.ReplicaIdOf(host);
        var before = held.Journal.Runs.ToHashSet();
        var trigger = held.TriggerOn(host);
        var run = await held.Journal.FirstAsync(
            run => run.ReplicaId == replicaId && !before.Contains(run), "the host starts a run in a free place");
        return (run, trigger);
    }

    private static async Task AssertEveryTriggerDroppedAsync(HeldWorkflow held, IEnumerable<IServiceProvider> hosts, string because)
    {
        var round = hosts.Select(held.TriggerOn).ToArray();
        await Waits.UntilAsync(() => round.All(trigger => trigger.IsCompleted), because, Overrun);
        round.Should().NotBeEmpty().And.OnlyContain(trigger => trigger.IsCompletedSuccessfully, because);
    }

    private static async Task AskUntilCancelledAsync(HeldWorkflow held, Func<IReadOnlyList<IServiceProvider>> hosts, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            foreach (var host in hosts())
            {
                _ = held.TriggerOn(host);
            }

            try
            {
                await Task.Delay(ConnectionHolder.RetryInterval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static List<(long From, long To)> OverLimit(IReadOnlyList<HeldRun> runs, int limit)
    {
        var edges = runs
            .SelectMany(run => new[] { (At: run.EnteredAt, Step: 1), (At: run.ExitedAt ?? long.MaxValue, Step: -1) })
            .OrderBy(edge => edge.At).ThenBy(edge => edge.Step);
        var spans = new List<(long From, long To)>();
        var running = 0;
        var from = 0L;
        foreach (var (at, step) in edges)
        {
            var before = running;
            running += step;
            if (before <= limit && running > limit)
            {
                from = at;
            }
            else if (before > limit && running <= limit)
            {
                spans.Add((from, at));
            }
        }

        if (running > limit)
        {
            spans.Add((from, long.MaxValue));
        }

        return spans;
    }

    private static long StopwatchTicks(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);

    private static string RunSlotKey(HeldWorkflow held) => ReeveRunSlotGate.KeyOf(held.WorkflowId);

    private async Task<long> ValidSlotsAsync(string key, string? holder = null) =>
        await AcceptanceSupport.ScalarAsync<long>(
            factory,
            "SELECT count(*) FROM reeve_cluster.slot WHERE key = @key AND reeve_cluster.slot_valid(key, id, token) "
                + "AND (@holder = '' OR holder_replica = @holder)",
            ("key", key),
            ("holder", holder ?? string.Empty));

    private Task<bool> LeaseEndedAsync(string replicaId) =>
        AcceptanceSupport.ScalarAsync<bool>(
            factory, "SELECT lease_expires_at < clock_timestamp() FROM reeve_cluster.member WHERE replica_id = @id", ("id", replicaId));

    private async Task EndAsync(HeldWorkflow held, Exception? failure)
    {
        try
        {
            await held.EndAsync(Overrun);
            held.Dispose();
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    private static async Task SettleAsync(CancellationTokenSource asking, Task? loop)
    {
        await asking.CancelAsync();
        try
        {
            if (loop is not null)
            {
                await loop;
            }
        }
        catch (Exception)
        {
        }
    }
}
