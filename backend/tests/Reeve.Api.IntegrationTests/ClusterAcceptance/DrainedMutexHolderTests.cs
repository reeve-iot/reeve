using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "DrainMutexes")]
public sealed class DrainedMutexHolderTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan StopTime = TimeSpan.FromSeconds(3);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_draining_hosts_connection_and_run_fire_Lost_at_drain_start_and_A_acquires_each_only_after_its_release()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "drain-mutexes");
        FencedReplica? replica = null;
        HeldWorkflow? held = null;
        var holders = new List<ConnectionHolder>();
        Task? drain = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync("drain-mutex");
            var drained = FenceSteps.ReplicaIdOf(replica.Services);
            var cluster = replica.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;

            var slack = cluster.RenewTimeout;
            var beat = HeldWorkflow.HeartbeatOf(replica.Services);
            held = await HeldWorkflow.CreateAsync(factory);

            _ = held.TriggerOn(replica.Services);
            var run = await held.Journal.FirstAsync(candidate => candidate.ReplicaId == drained, "the history replica runs the workflow");
            var connections = new ConnectionJournal();
            var instanceId = Guid.NewGuid();
            var resource = $"bridge-{Guid.NewGuid():N}";
            holders.Add(ConnectionHolder.StartOn(replica.Services, instanceId, resource, StopTime, connections));
            await connections.FirstAsync(tenure => tenure.ReplicaId == drained, "the history replica connects");
            holders.Add(ConnectionHolder.StartOn(factory.Services, instanceId, resource, StopTime, connections));

            var drainStart = Stopwatch.GetTimestamp();
            drain = replica.DrainAsync(CancellationToken.None);
            var peerRun = held.TriggerUntilAsync(
                () => [factory.Services], candidate => candidate.ReplicaId != drained, "A runs the workflow", beat + RunJournal.CancelTime + Overrun);

            foreach (var key in new[] { held.BudgetKey, holders[0].Key })
            {
                var old = factory.Mutexes.Of(key).First(tenure => tenure.ReplicaId == drained);
                await Waits.UntilAsync(() => old.LostAt is not null, $"{key} fired Lost on the draining host", Overrun);
                var lostAt = old.LostAt!.Value;
                lostAt.Should().BeGreaterThan(drainStart, $"{key}: Lost is the drain's, not an earlier loss");
                Stopwatch.GetElapsedTime(drainStart, lostAt).Should().BeLessThanOrEqualTo(
                    slack, $"{key}: Lost fires at drain start, not when the drain stops the holders");
                await Waits.UntilAsync(() => old.DisposedAt is not null, $"{key} is released by its holder", beat + RunJournal.CancelTime + Overrun);

                MutexTenure? next = null;
                await Waits.UntilAsync(() => (next = factory.Mutexes.NextOf(key, old.AcquiredAt, notOn: drained)) is not null, $"A acquires {key}", Overrun);
                next!.AcquiredAt.Should().BeGreaterThan(
                    old.DisposeStartedAt!.Value, $"{key}: the slot stays held until the holder disposes, so the overlap is zero");
            }

            await peerRun;
            run.CancelledAt.Should().NotBeNull("the beat's re-acquire on a draining host is refused, which ends the run");
            Stopwatch.GetElapsedTime(drainStart, run.ExitedAt!.Value).Should().BeLessThanOrEqualTo(
                beat + RunJournal.CancelTime + RunJournal.TickInterval + slack, "the run ends at its next heartbeat after drain start");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            foreach (var holder in holders)
            {
                await holder.DisposeAsync();
            }

            if (held is not null)
            {
                await held.EndAsync(Overrun);
                held.Dispose();
            }

            await QuietlyAsync(drain);
            if (replica is not null)
            {
                await factory.StopReplicaAsync(replica);
            }

            await factory.RestoreFleetAsync(failure);
        }
    }

    private static async Task QuietlyAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.WaitAsync(FencedReplica.Wait);
        }
        catch (Exception)
        {
        }
    }
}
