using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class ClusterWorkflowRunLockTests(ClusterAcceptanceFactory factory)
{
    private static IWorkflowRunLockProvider LocksOf(IServiceProvider host) => host.GetRequiredService<IWorkflowRunLockProvider>();

    private static string NewBudgetKey() => $"WorkflowRunBudget_{Guid.NewGuid():N}";

    [Fact]
    public async Task A_Single_workflows_budget_is_held_by_one_of_two_hosts_and_moves_after_the_release()
    {
        await RunAsync("run-lock-b", null, async b =>
        {
            var key = NewBudgetKey();
            var onA = await LocksOf(factory.Services).TryAcquireAsync(key);
            onA.Should().NotBeNull();

            (await LocksOf(b.Services).TryAcquireAsync(key)).Should().BeNull("a run on the other host is skipped while this one holds the budget");
            (await LocksOf(factory.Services).TryAcquireAsync(key)).Should().BeNull("a held key is not re-entered, on the host that holds it either");
            await onA!.DisposeAsync();

            var onB = await LocksOf(b.Services).TryAcquireAsync(key);
            onB.Should().NotBeNull("the release was awaited, so the key is free");
            await onB!.DisposeAsync();
            var again = await LocksOf(factory.Services).TryAcquireAsync(key);
            again.Should().NotBeNull("a same-host re-acquire after a release succeeds");
            await again!.DisposeAsync();
        });
    }

    [Fact]
    public async Task A_fenced_and_readmitted_holders_beat_is_answered_taken_until_the_old_lock_is_disposed()
    {
        await RunAsync("run-lock-readmit", null, async holder =>
        {
            var key = NewBudgetKey();
            var locks = LocksOf(holder.Services);
            var held = await locks.TryAcquireAsync(key);
            held.Should().NotBeNull();

            await holder.FenceAsync();
            await ReplicaPhases.WaitForPhaseAsync(holder.Services, Reeve.Cluster.ReplicaPhase.Serving, TimeSpan.FromSeconds(120));

            (await held!.IsValidAsync()).Should().BeFalse("the old tenure stays over after readmission");
            (await locks.TryAcquireAsync(key)).Should().BeNull("the key is free and the host serves, yet the beat's re-acquire must end the run");

            await held.DisposeAsync();
            var next = await locks.TryAcquireAsync(key);
            next.Should().NotBeNull("once the ended run released, the next run on this host is not skipped");
            await next!.DisposeAsync();
        });
    }

    [Fact]
    public async Task A_draining_holders_run_ends_at_its_next_beat_and_a_peer_acquires_only_after_the_release()
    {
        await RunAsync("run-lock-drain", null, async holder =>
        {
            var key = NewBudgetKey();
            var held = await LocksOf(holder.Services).TryAcquireAsync(key);
            held.Should().NotBeNull();

            var stop = holder.DrainAsync(CancellationToken.None);
            await Waits.UntilAsync(async () => !await held!.IsValidAsync(), "the lock reads invalid from drain start", TimeSpan.FromSeconds(30));
            await stop.WaitAsync(TimeSpan.FromSeconds(60));

            (await LocksOf(holder.Services).TryAcquireAsync(key)).Should().BeNull("the beat's re-acquire on a draining host is answered taken, which ends the run");
            (await LocksOf(factory.Services).TryAcquireAsync(key)).Should().BeNull("a peer waits for the run to end and release");

            await held!.DisposeAsync();

            var onPeer = await LocksOf(factory.Services).TryAcquireAsync(key);
            onPeer.Should().NotBeNull("the run ended and released, so the overlap is zero");
            await onPeer!.DisposeAsync();
        });
    }

    [Fact]
    public async Task A_fenced_holders_lock_moves_to_a_peer_and_the_old_lock_stays_invalid()
    {
        await RunAsync("run-lock-fence", null, async holder =>
        {
            var key = NewBudgetKey();
            var held = await LocksOf(holder.Services).TryAcquireAsync(key);
            held.Should().NotBeNull();

            await holder.FenceAsync();

            (await held!.IsValidAsync()).Should().BeFalse("the lock reads invalid from fence step 0");
            (await LocksOf(holder.Services).TryAcquireAsync(key)).Should().BeNull("a fenced host answers taken and never throws, so the run is not started unlocked");
            IWorkflowRunLock? onPeer = null;
            await Waits.UntilAsync(
                async () => (onPeer = await LocksOf(factory.Services).TryAcquireAsync(key)) is not null,
                "a peer acquires once the fenced member's slot no longer counts",
                TimeSpan.FromSeconds(30));
            await onPeer!.DisposeAsync();
            (await held.IsValidAsync()).Should().BeFalse();
            await held.DisposeAsync();
        });
    }

    [Fact]
    public async Task The_retention_sweeps_run_on_one_host_and_a_draining_host_leads_none()
    {
        await RunAsync("run-lock-gate", null, async b =>
        {
            var key = $"WorkflowVersionRetention_Leader_{Guid.NewGuid():N}";
            var gateA = factory.Services.GetRequiredService<IWorkflowLeaderGate>();
            var gateB = b.Services.GetRequiredService<IWorkflowLeaderGate>();
            var sweepingOnA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishOnA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var leader = gateA.RunUnderLeaderAsync(key, async _ =>
            {
                sweepingOnA.SetResult();
                await finishOnA.Task;
            }, CancellationToken.None);
            await sweepingOnA.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var ranOnB = false;
            await gateB.RunUnderLeaderAsync(key, _ =>
            {
                ranOnB = true;
                return Task.CompletedTask;
            }, CancellationToken.None);
            ranOnB.Should().BeFalse("the other host skips the tick while the leader sweeps");

            finishOnA.SetResult();
            await leader;
            await gateB.RunUnderLeaderAsync(key, _ =>
            {
                ranOnB = true;
                return Task.CompletedTask;
            }, CancellationToken.None);
            ranOnB.Should().BeTrue("the leader released after its sweep, so the next tick has a leader");

            var stop = b.DrainAsync(CancellationToken.None);
            await ReplicaPhases.WaitUntilNotAsync(b.Services, Reeve.Cluster.ReplicaPhase.Serving, TimeSpan.FromSeconds(30));
            ranOnB = false;
            await gateB.RunUnderLeaderAsync(key, _ =>
            {
                ranOnB = true;
                return Task.CompletedTask;
            }, CancellationToken.None);
            ranOnB.Should().BeFalse("a draining host leads no sweep");
            await stop.WaitAsync(TimeSpan.FromSeconds(60));
        });
    }

    private async Task RunAsync(string name, IReadOnlyDictionary<string, string>? settings, Func<FencedReplica, Task> history)
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(TimeSpan.FromSeconds(60));
        FencedReplica? replica = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync(name, settings: settings);
            await history(replica);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                if (replica is not null)
                {
                    await factory.StopReplicaAsync(replica);
                }
            }
            catch (Exception stopFailure) when (failure is not null)
            {
                throw new AggregateException("A replica did not stop after the test failed.", failure, stopFailure);
            }
            finally
            {
                await factory.RestoreFleetAsync(failure);
            }
        }
    }
}
