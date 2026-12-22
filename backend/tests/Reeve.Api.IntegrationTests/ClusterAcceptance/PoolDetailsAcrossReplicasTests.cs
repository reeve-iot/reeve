using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolDetailsAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task The_details_of_a_two_replica_pool_report_an_instance_on_the_replica_that_runs_it()
    {
        var rig = await PoolHostArrangement.StartAsync(factory, "pool-details");
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            var alone = await DetailsAsync(rig, pool, details => details.Replicas is { Count: 1 } && IsPlaced(details, instanceId));
            var running = alone.Replicas!.Single().Key;

            await rig.AddSiloAsync(pool);
            var both = await DetailsAsync(
                rig, pool,
                details => details.Replicas?.Count(replica => replica.State == PluginPoolReplicaState.Active) == 2 && IsPlaced(details, instanceId));

            both.Replicas!.Select(replica => replica.Key).Should().HaveCount(2).And.OnlyHaveUniqueItems().And.Contain(running);
            var instance = both.Instances.Single(candidate => candidate.InstanceId == instanceId);
            instance.ReplicaKey.Should().Be(running);
            instance.State.Should().Be(PluginPoolInstanceState.Running);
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

    private static bool IsPlaced(PluginPoolDetailsResponse details, Guid instanceId) =>
        details is { StatesReadable: true, PlacementReadable: true }
        && details.Instances.Any(instance => instance is { State: PluginPoolInstanceState.Running, ReplicaKey: not null } && instance.InstanceId == instanceId);

    private static async Task<PluginPoolDetailsResponse> DetailsAsync(
        PoolHostArrangement rig, PoolHostArrangement.HostedPool pool, Func<PluginPoolDetailsResponse, bool> reached)
    {
        PluginPoolDetailsResponse? last = null;
        await Waits.UntilAsync(
            async () =>
            {
                last = await rig.B.Client.GetFromJsonAsync<PluginPoolDetailsResponse>($"/api/plugins/pools/{pool.Id}/details", JsonSerializerOptions.Web);
                return reached(last!);
            },
            "the details of the pool reach the expected reading",
            PoolHostBounds.Convergence);
        return last!;
    }
}
