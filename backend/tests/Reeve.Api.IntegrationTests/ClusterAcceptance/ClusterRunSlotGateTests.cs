using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class ClusterRunSlotGateTests(ClusterAcceptanceFactory factory)
{
    private static IWorkflowRunSlotGate GateOf(IServiceProvider host) => host.GetRequiredService<IWorkflowRunSlotGate>();

    private static string NewToken() => Guid.NewGuid().ToString("N");

    private async Task<long> ValidSlotsAsync(Guid workflow) =>
        await AcceptanceSupport.ScalarAsync<long>(
            factory, "SELECT count(*) FROM reeve_cluster.slot WHERE key = @key AND expires_at > clock_timestamp()", ("key", $"workflow-run-slot:{workflow:N}"));

    [Fact]
    public async Task Two_hosts_hold_at_most_the_limit_of_a_workflow_and_a_release_frees_a_place()
    {
        await RunAsync("run-slot-limit", async b =>
        {
            var workflow = Guid.NewGuid();
            var (onA, onB) = (NewToken(), NewToken());

            (await GateOf(factory.Services).TryAcquireAsync(workflow, onA, 2, default)).Should().BeTrue();
            (await GateOf(b.Services).TryAcquireAsync(workflow, onB, 2, default)).Should().BeTrue();
            (await GateOf(b.Services).TryAcquireAsync(workflow, NewToken(), 2, default)).Should().BeFalse("two places are held across the hosts");
            (await GateOf(factory.Services).TryAcquireAsync(workflow, NewToken(), 2, default)).Should().BeFalse();
            (await GateOf(factory.Services).RenewAsync(workflow, onA, default)).Should().BeTrue();

            await GateOf(factory.Services).ReleaseAsync(workflow, onA);

            var again = NewToken();
            (await GateOf(b.Services).TryAcquireAsync(workflow, again, 2, default)).Should().BeTrue("the release was awaited");
            await GateOf(b.Services).ReleaseAsync(workflow, again);
            await GateOf(b.Services).ReleaseAsync(workflow, onB);
            (await ValidSlotsAsync(workflow)).Should().Be(0);
        });
    }

    [Fact]
    public async Task A_draining_holder_keeps_its_place_renewed_past_drain_step_4_and_the_end_of_its_member_lease_until_it_releases()
    {
        await RunAsync("run-slot-drain", async holder =>
        {
            var workflow = Guid.NewGuid();
            var token = NewToken();
            (await GateOf(holder.Services).TryAcquireAsync(workflow, token, 1, default)).Should().BeTrue();

            var stop = holder.DrainAsync(CancellationToken.None);
            await Waits.UntilAsync(async () => !await GateOf(holder.Services).RenewAsync(workflow, token, default), "the heartbeat's renewal answers false from drain start", TimeSpan.FromSeconds(30));
            await stop.WaitAsync(TimeSpan.FromSeconds(60));
            (await AcceptanceSupport.MemberStateAsync(factory, holder.ReplicaId)).Should().Be("draining", "step 4 wrote the row");
            await Waits.UntilAsync(
                async () => await AcceptanceSupport.ScalarAsync<bool>(
                    factory, "SELECT lease_expires_at < clock_timestamp() FROM reeve_cluster.member WHERE replica_id = @id", ("id", holder.ReplicaId)),
                "the draining member's lease has ended",
                TimeSpan.FromSeconds(120));

            await Task.Delay(TimeSpan.FromSeconds(35));
            (await ValidSlotsAsync(workflow)).Should().Be(1, "a further time to live on, the gate's own renewal kept the place; the member lease is no arm of its validity");
            (await GateOf(factory.Services).TryAcquireAsync(workflow, NewToken(), 1, default)).Should().BeFalse("a peer waits for the holder's release");
            (await GateOf(holder.Services).TryAcquireAsync(workflow, token, 1, default)).Should().BeFalse("the draining host takes no new place");
            (await ValidSlotsAsync(workflow)).Should().Be(1, "the refusal kept the held place");

            await GateOf(holder.Services).ReleaseAsync(workflow, token);

            var onPeer = NewToken();
            (await GateOf(factory.Services).TryAcquireAsync(workflow, onPeer, 1, default)).Should().BeTrue("the holder released it");
            await GateOf(factory.Services).ReleaseAsync(workflow, onPeer);
        });
    }

    [Fact]
    public async Task A_fenced_holders_place_reads_lost_from_step_0_and_frees_for_a_peer_at_step_3()
    {
        await RunAsync("run-slot-fence", async holder =>
        {
            var workflow = Guid.NewGuid();
            var token = NewToken();
            (await GateOf(holder.Services).TryAcquireAsync(workflow, token, 1, default)).Should().BeTrue();

            await holder.FenceAsync();

            (await GateOf(holder.Services).RenewAsync(workflow, token, default)).Should().BeFalse("the heartbeat's renewal reads lost from fence step 0");
            (await GateOf(holder.Services).TryAcquireAsync(workflow, NewToken(), 1, default)).Should().BeFalse("a fenced host answers refused and never throws");
            var onPeer = NewToken();
            await Waits.UntilAsync(
                async () => await GateOf(factory.Services).TryAcquireAsync(workflow, onPeer, 1, default),
                "a peer takes the place once the fenced member's slot no longer counts, well inside the 30 s time to live a lapse would take",
                TimeSpan.FromSeconds(15));
            await GateOf(factory.Services).ReleaseAsync(workflow, onPeer);
            await GateOf(holder.Services).ReleaseAsync(workflow, token);
        });
    }

    private async Task RunAsync(string name, Func<FencedReplica, Task> history)
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(TimeSpan.FromSeconds(60));
        FencedReplica? replica = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync(name);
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
