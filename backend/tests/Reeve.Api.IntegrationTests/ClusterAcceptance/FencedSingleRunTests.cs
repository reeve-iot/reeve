using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class FencedSingleRunTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ReadmissionBound = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    private static readonly IReadOnlyDictionary<string, string> PromptRejoin = new Dictionary<string, string>
    {
        ["Cluster:RejoinBackoff"] = "00:00:05",
    };

    private static readonly IReadOnlyDictionary<string, string> RejoinAfterTheRunEnded = new Dictionary<string, string>
    {
        ["Cluster:RejoinBackoff"] = "00:01:00",
    };

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    [Trait("History", "FencedSingleRun")]
    public async Task A_fenced_hosts_Single_run_stops_dispatching_at_step_4_and_ends_at_its_next_beat_while_a_peer_takes_over()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "fenced-run");
        var replica = await factory.StartReplicaAsync("fenced-run", settings: RejoinAfterTheRunEnded);
        var instance = await factory.CreatePluginInstanceAsync("virtual-devices", "Dispatch target");
        await factory.PublishPluginInstancesAsync();
        await Waits.UntilAsync(
            () => factory.Hosts.All(host => host.GetRequiredService<IPluginInstanceManager>().IsInstanceRunning(instance)),
            "every host runs the dispatch target");
        var cluster = factory.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;

        var slack = cluster.RenewTimeout;
        var beat = HeldWorkflow.HeartbeatOf(factory.Services);
        var stepsBound = beat + RunJournal.CancelTime + RunJournal.TickInterval + slack;
        var held = await HeldWorkflow.CreateAsync(factory, dispatchTo: instance);
        Exception? failure = null;
        try
        {
            var holder = replica.Services;
            _ = held.TriggerOn(holder);
            var old = await held.Journal.FirstAsync(run => run.ReplicaId == replica.ReplicaId, "the replica runs the Single workflow");
            await Waits.UntilAsync(() => old.Dispatches.Count > 0, "the run dispatches while its host serves");
            var oldLock = factory.Mutexes.Of(held.BudgetKey).Single(tenure => tenure.ReplicaId == old.ReplicaId);
            var step0 = FenceSteps.LeavesServingAsync(holder);
            var step4 = FenceSteps.DispatchClosesAsync(holder);

            var others = () => (IReadOnlyList<IServiceProvider>)[.. factory.Hosts.Where(host => host != holder)];
            var peerRun = held.TriggerUntilAsync(
                others, run => run.ReplicaId != old.ReplicaId, "a peer runs the workflow", factory.AckTimeout + cluster.RenewTimeout + stepsBound + Overrun);
            await ClusterAcceptanceFactory.FenceAsync(holder);
            var fencedAt = await step0;
            var dispatchClosedAt = await step4.WaitAsync(Overrun);
            await Waits.UntilAsync(() => oldLock.LostAt is not null, "the run's lock fired Lost");
            Stopwatch.GetElapsedTime(fencedAt, oldLock.LostAt!.Value).Duration().Should().BeLessThanOrEqualTo(
                slack, "the lock reads Lost at step 0, on the same phase change");
            oldLock.LostAt.Should().BeLessThan(
                oldLock.RenewalRefusedAt ?? long.MaxValue, "Lost comes from the phase change, not from a renewal refused after it");

            await Waits.UntilAsync(() => old.ExitedAt is not null, "the fenced run ends", stepsBound + Overrun);
            old.CancelledAt.Should().NotBeNull("the beat's re-acquire is refused, and that cancels the run");
            var lastStep = old.Ticks[^1];
            Stopwatch.GetElapsedTime(fencedAt, lastStep).Should().BeLessThanOrEqualTo(
                stepsBound, "a Single run's non-dispatch steps go on until its next heartbeat, plus the step in flight");
            old.Dispatches.Should().NotBeEmpty().And.OnlyContain(at => at < dispatchClosedAt, "a fenced host dispatches nothing from step 4");

            var next = await peerRun;
            Stopwatch.GetElapsedTime(fencedAt, next.EnteredAt).Should().BeGreaterThan(
                -slack, "a peer's run that entered before step 0, by more than a stamp's latency, ran beside the unfenced one");
            Stopwatch.GetElapsedTime(next.EnteredAt, lastStep).Should().BeLessThanOrEqualTo(
                stepsBound, "the two runs' non-dispatch steps overlap by at most the heartbeat and the cancel time");

            await ReplicaPhases.WaitForPhaseAsync(holder, ReplicaPhase.Serving, ReadmissionBound);
            await HeldWorkflow.WaitDecidedAsync(held.TriggerOn(holder), Overrun);
            held.Journal.Runs.Where(run => run.ReplicaId == old.ReplicaId).Should().ContainSingle(
                "a trigger on the readmitted host is skipped while the peer's run holds the budget");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await held.EndAsync(Overrun);
            held.Dispose();
            await factory.StopReplicaAsync(replica);
            await factory.RestoreFleetAsync(failure);
        }
    }

    [Fact]
    [Trait("History", "ReadmittedSingleRun")]
    public async Task A_readmitted_hosts_beat_cannot_take_back_the_lock_its_run_lost_so_the_run_ends_instead_of_resuming()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "readmitted-run");
        FencedReplica? replica = null;
        HeldWorkflow? held = null;
        NpgsqlConnection? pin = null;
        NpgsqlTransaction? pinned = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync("readmit-run", settings: PromptRejoin);
            var replicaId = replica.ReplicaId;
            var slack = replica.Services.GetRequiredService<IOptions<ClusterOptions>>().Value.RenewTimeout;
            held = await HeldWorkflow.CreateAsync(factory);
            _ = held.TriggerOn(replica.Services);
            var run = await held.Journal.FirstAsync(candidate => candidate.ReplicaId == replicaId, "the replica runs the workflow");
            var oldLock = factory.Mutexes.Of(held.BudgetKey).Single();

            pin = new NpgsqlConnection(factory.PostgresConnectionString);
            await pin.OpenAsync();
            pinned = await pin.BeginTransactionAsync();
            (await PinRunRowsAsync(pin, pinned, held.WorkflowId)).Should().Be(1, "the run's state row exists before its block runs");
            var pinPid = pin.ProcessID;

            var step0 = FenceSteps.LeavesServingAsync(replica.Services);
            await replica.FenceAsync();
            await step0.WaitAsync(Overrun);
            await Waits.UntilAsync(() => oldLock.LostAt is not null, "the run's lock fired Lost at the fence");
            await ReplicaPhases.WaitForPhaseAsync(replica.Services, ReplicaPhase.Serving, ReadmissionBound);
            var servingAt = Stopwatch.GetTimestamp();
            await Waits.UntilAsync(
                () => WaitsOnAsync(pinPid), "the run's next beat waits on its pinned row", HeldWorkflow.HeartbeatOf(replica.Services) + Overrun);

            await pinned.CommitAsync();
            var releasedAt = Stopwatch.GetTimestamp();
            await Waits.UntilAsync(() => run.ExitedAt is not null, "the readmitted host's beat ends the run", RunJournal.CancelTime + Overrun);
            run.CancelledAt.Should().BeGreaterThan(servingAt, "the re-acquire was refused on a host that serves again, not by the fenced one");
            Stopwatch.GetElapsedTime(releasedAt, run.ExitedAt!.Value).Should().BeLessThanOrEqualTo(
                RunJournal.CancelTime + RunJournal.TickInterval + slack, "the beat goes on once its row is free, and its refusal cancels the run");
            factory.Mutexes.Of(held.BudgetKey).Should().ContainSingle(
                "the beat took no new tenure of the budget: the run does not resume its tenure under a fresh lock");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (pinned is not null)
            {
                await pinned.DisposeAsync();
            }

            if (pin is not null)
            {
                await pin.DisposeAsync();
            }

            if (held is not null)
            {
                await held.EndAsync(Overrun);
                held.Dispose();
            }

            if (replica is not null)
            {
                await factory.StopReplicaAsync(replica);
            }

            await factory.RestoreFleetAsync(failure);
        }
    }

    private static async Task<int> PinRunRowsAsync(NpgsqlConnection pin, NpgsqlTransaction transaction, Guid workflowId)
    {
        await using var command = new NpgsqlCommand(
            "SELECT execution_id FROM automation.workflow_executions_state WHERE workflow_id = @id FOR UPDATE", pin, transaction);
        command.Parameters.AddWithValue("id", workflowId);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = 0;
        while (await reader.ReadAsync())
        {
            rows++;
        }

        return rows;
    }

    private Task<bool> WaitsOnAsync(int pid) =>
        AcceptanceSupport.ScalarAsync<bool>(
            factory, "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @pid = ANY (pg_blocking_pids(pid)))", ("pid", pid));
}
