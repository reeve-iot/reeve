using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Xunit;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PooledTypeMoveVerificationAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_type_moved_to_a_pool_whose_host_is_not_the_newest_registration_is_verified_from_the_host_and_its_instance_runs_there()
    {
        var rig = await PoolHostArrangement.StartAsync(factory, "pooled-move-verify");
        Exception? failure = null;
        try
        {
            var from = await rig.CreatePoolAsync();
            var to = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, to);
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, from);
            await rig.WaitAssignedEverywhereAsync(from);
            await rig.WaitAdmittedAsync(rig.B, process, to, PoolHostBounds.Admission);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            using var guard = new CancellationTokenSource(PoolHostBounds.Settled);
            foreach (var replica in new[] { rig.B, rig.C })
            {
                await replica.Services.GetRequiredService<PoolObserverRegistrar>().WhenRegisteredAsync(to.Id, guard.Token);
            }

            await rig.C.Services.GetRequiredService<PoolObserverRegistrar>().RegisterNowAsync(guard.Token);
            await rig.AssignAsync(rig.B, to);

            await rig.WaitAssignedEverywhereAsync(to);
            await Waits.UntilAsync(
                () => rig.B.Services.GetRequiredService<PooledProxies>().PoolOf(instanceId) == to.Id,
                "the instance runs in the pool the type moved to",
                PoolHostBounds.Settled);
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
