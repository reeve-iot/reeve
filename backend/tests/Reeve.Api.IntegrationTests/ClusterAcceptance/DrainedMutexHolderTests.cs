using Reeve.Application.Bootstrap;
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;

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
    public async Task A_draining_hosts_connection_run_and_leadership_fire_Lost_at_drain_start_and_A_acquires_each_only_after_its_release()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "drain-mutexes");
        FencedReplica? replica = null;
        HeldWorkflow? held = null;
        var holders = new List<ConnectionHolder>();
        IWorkloadLeadership? leadership = null;
        Task<IWorkloadLeadership>? peerLeadership = null;
        Task? drain = null;
        Task? resignation = null;
        var stopContending = new CancellationTokenSource();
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
            leadership = await ElectionOf(replica.Services).TryAcquireAsync(CancellationToken.None);
            leadership.Should().NotBeNull("nothing else leads the engine in the fleet");
            var leading = leadership!;
            resignation = Task.Run(async () =>
            {
                await LostAsync(leading.Lost);
                await Task.Delay(StopTime);
                await leading.DisposeAsync();
            });
            peerLeadership = ContendAsync(factory.Services, stopContending.Token);

            var drainStart = Stopwatch.GetTimestamp();
            drain = replica.DrainAsync(CancellationToken.None);
            var peerRun = held.TriggerUntilAsync(
                () => [factory.Services], candidate => candidate.ReplicaId != drained, "A runs the workflow", beat + RunJournal.CancelTime + Overrun);

            foreach (var key in new[] { held.BudgetKey, holders[0].Key, WorkloadLeaderElection.Key })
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
            (await peerLeadership.WaitAsync(Overrun)).Lost.IsCancellationRequested.Should().BeFalse("A leads now");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await stopContending.CancelAsync();
            foreach (var holder in holders)
            {
                await holder.DisposeAsync();
            }

            if (peerLeadership is not null)
            {
                await QuietlyAsync(DisposeLeadershipAsync(peerLeadership));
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

            await QuietlyAsync(resignation);

            stopContending.Dispose();
            await factory.RestoreFleetAsync(failure);
        }
    }

    private static IWorkloadLeaderElection ElectionOf(IServiceProvider host) =>
        new WorkloadLeaderElection(host.GetRequiredService<IClusterMutexProvider>(), host.GetRequiredService<ISafeModeState>());

    private static async Task<IWorkloadLeadership> ContendAsync(IServiceProvider host, CancellationToken stop)
    {
        while (true)
        {
            if (await ElectionOf(host).TryAcquireAsync(CancellationToken.None) is { } leads)
            {
                return leads;
            }

            await Task.Delay(ConnectionHolder.RetryInterval, stop);
        }
    }

    private static async Task DisposeLeadershipAsync(Task<IWorkloadLeadership> leadership) => await (await leadership).DisposeAsync();

    private static async Task LostAsync(CancellationToken lost)
    {
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lost.UnsafeRegister(_ => fired.TrySetResult(), null);
        await fired.Task;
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
