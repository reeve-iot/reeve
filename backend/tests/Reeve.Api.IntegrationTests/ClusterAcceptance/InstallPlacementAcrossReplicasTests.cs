using AwesomeAssertions;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class InstallPlacementAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_fresh_install_into_a_named_pool_runs_the_instance_created_right_after_in_that_pool()
    {
        var rig = await PoolHostArrangement.StartAsync(factory, "install-placement");
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(
                rig.InstallAsync(PoolHostArrangement.PluginTypeId, pool.Id),
                rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));

            var instanceId = await rig.CreateInstanceAsync(enabled: true);

            await PoolHostArrangement.Within(
                rig.Probe.WaitForLineAsync($"started {process.ProcessId}"),
                PoolHostBounds.PoolStart,
                "the instance starts in the pool process the install named");
            await rig.WaitAssignedEverywhereAsync(pool);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);
            foreach (var replica in new[] { rig.B, rig.C })
            {
                await Waits.UntilAsync(
                    async () => (await rig.PoolOfAsync(replica, pool.Id)).Types!
                        .SingleOrDefault(type => type.PluginTypeId == PoolHostArrangement.PluginTypeId)?.Instances
                        .SingleOrDefault(instance => instance.InstanceId == instanceId)?.RunningPoolId == pool.Id,
                    $"replica {replica.ReplicaId} reports the instance as running in the pool the install named",
                    PoolHostBounds.Settled);
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await rig.FinishAsync(failure);
        }
    }
}
