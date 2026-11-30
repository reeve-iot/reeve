using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "StaleFlowWrite")]
public sealed class StaleFlowOwnerTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan AdoptionBound = TimeSpan.FromSeconds(90);

    private static readonly TimeSpan SubmitBound = TimeSpan.FromSeconds(30);

    private readonly HttpClient onA = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        onA.Dispose();
    }

    [Fact]
    public async Task A_flow_adopted_after_its_owner_exited_refuses_the_stale_owners_step()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "stale-flow");
        FencedReplica? replica = null;
        HeldFlowPlugin? plugin = null;
        HeldFlowPlugin.SubmitHold? hold = null;
        Exception? failure = null;
        try
        {
            replica = await factory.StartReplicaAsync("flow-exit");
            plugin = HeldFlowPlugin.RegisterOnEvery(factory.Hosts);
            var staleId = FenceSteps.ReplicaIdOf(replica.Services);
            var adopter = HeldFlowPlugin.ProcessOf(factory.Services);
            var flowId = await plugin.StartAsync(replica.Client);
            hold = plugin.HoldNextOn(staleId);
            using var staleClient = replica.CreateUnboundedClient();
            var staleSubmit = HeldFlowPlugin.SubmitAsync(staleClient, flowId);
            await hold.Entered.WaitAsync(SubmitBound);

            var requestWait = replica.Services.GetRequiredService<IOptions<ClusterOptions>>().Value.ProxyReadTimeout!.Value;
            await replica.DrainAsync(CancellationToken.None).WaitAsync(requestWait + SubmitBound);
            (await AcceptanceSupport.MemberStateAsync(factory, staleId)).Should().Be("draining");
            using (var adopted = await HeldFlowPlugin.SubmitUntilAnsweredAsync(onA, flowId, AdoptionBound))
            {
                adopted.StatusCode.Should().Be(HttpStatusCode.OK, await adopted.Content.ReadAsStringAsync());
            }

            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(adopter, "A adopted the flow of a replica that reads as drained");
            plugin.Log.SubmitsOf(flowId).Should().Equal([staleId, FenceSteps.ReplicaIdOf(factory.Services)]);

            hold.Release(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
            using (var refused = await staleSubmit.WaitAsync(SubmitBound))
            {
                refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await refused.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(refused)).Should().Be(
                    ConfigFlowErrorCodes.FlowOwnerBusy, "the stale owner's end is conditioned on it still being the stored owner");
            }

            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(adopter, "the refused end changed nothing");
            (await InstancesOfAsync(plugin.PluginTypeId)).Should().Be(0, "a refused Finish creates no instance");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            hold?.Release(new ConfigFlowResult.Poll(HeldFlowPlugin.StepId, 100));
            plugin?.Dispose();
            if (replica is not null)
            {
                await factory.StopReplicaAsync(replica);
            }

            await factory.RestoreFleetAsync(failure);
        }
    }

    private async Task<int> InstancesOfAsync(string pluginTypeId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginInstances.AsNoTracking().CountAsync(instance => instance.PluginTypeId == pluginTypeId);
    }
}
