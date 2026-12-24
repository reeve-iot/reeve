using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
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
    public async Task The_key_of_a_holder_that_loses_its_database_connection_is_free_for_a_peer()
    {
        await RunAsync("gate-lost", async holder =>
        {
            var key = NewKey();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = GateOf(holder.Services).RunUnderLeaderAsync(key, async _ =>
            {
                entered.SetResult();
                await release.Task;
            }, CancellationToken.None);
            await entered.Task.WaitAsync(Bound);

            factory.Kill(holder.Services);

            await Waits.UntilAsync(() => RunsAsync(factory.Services, key), "a peer takes the key of the lost holder", Bound);
            factory.Reconnect(holder.Services);
            release.SetResult();
            await work.WaitAsync(Bound);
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

    private async Task RunAsync(string name, Func<ReplicaHost, Task> scenario)
    {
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
