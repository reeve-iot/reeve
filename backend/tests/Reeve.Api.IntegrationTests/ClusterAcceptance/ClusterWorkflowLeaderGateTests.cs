using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class ClusterWorkflowLeaderGateTests(ClusterAcceptanceFactory factory)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private static IWorkflowLeaderGate GateOf(IServiceProvider host) => host.GetRequiredService<IWorkflowLeaderGate>();

    private static string NewKey() => $"sweep-{Guid.NewGuid():N}";

    [Fact]
    public async Task Of_two_replicas_one_does_the_work_and_the_other_can_once_the_holder_released()
    {
        await RunAsync("gate-b", async b =>
        {
            var key = NewKey();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var onA = GateOf(factory.Services).RunUnderLeaderAsync(key, async _ =>
            {
                entered.SetResult();
                await release.Task;
            }, CancellationToken.None);
            await entered.Task.WaitAsync(Bound);

            (await RunsAsync(b.Services, key)).Should().BeFalse("another replica holds the key");
            (await RunsAsync(factory.Services, key)).Should().BeFalse("a running key is not taken again on the replica that holds it");

            release.SetResult();
            await onA.WaitAsync(Bound);

            (await RunsAsync(b.Services, key)).Should().BeTrue("the holder released the key");
            (await RunsAsync(factory.Services, key)).Should().BeTrue("and so did the second replica after its work");
        });
    }

    [Fact]
    public async Task The_work_of_a_fenced_holder_is_cancelled_and_named_and_a_peer_can_then_do_it()
    {
        await RunAsync("gate-fence", async holder =>
        {
            var key = NewKey();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = GateOf(holder.Services).RunUnderLeaderAsync(key, async held =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, held);
            }, CancellationToken.None);
            await entered.Task.WaitAsync(Bound);

            await holder.FenceAsync();

            var run = () => work.WaitAsync(Bound);
            await run.Should().ThrowAsync<WorkflowSweepLeadershipLostException>();
            await Waits.UntilAsync(() => RunsAsync(factory.Services, key), "a peer takes the key of the fenced holder", Bound);
        });
    }

    private static async Task<bool> RunsAsync(IServiceProvider host, string key)
    {
        var ran = false;
        await GateOf(host).RunUnderLeaderAsync(key, _ =>
        {
            ran = true;
            return Task.CompletedTask;
        }, CancellationToken.None);
        return ran;
    }

    private async Task RunAsync(string name, Func<FencedReplica, Task> scenario)
    {
        await factory.AssertAllServingAsync(Bound);
        var replica = await factory.StartReplicaAsync(name);
        Exception? failure = null;
        try
        {
            await scenario(replica);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.StopReplicaAsync(replica);
            await factory.RestoreFleetAsync(failure);
        }
    }
}
