using System.Net;
using AwesomeAssertions;
using Reeve.Contracts;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "FencedFlowOwner")]
public sealed class FencedFlowOwnerTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ReadmissionBound = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan SubmitBound = TimeSpan.FromSeconds(30);

    private readonly HttpClient onA = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        onA.Dispose();
    }

    [Fact]
    public async Task A_fenced_owner_answers_OwnerBusy_keeps_its_flow_and_continues_it_after_readmission()
    {
        await factory.ResetDatabaseAsync();
        var (b, _) = await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "fenced-flow");
        using var plugin = HeldFlowPlugin.RegisterOnEvery(factory.Hosts);
        Exception? failure = null;
        try
        {
            var flowId = await plugin.StartAsync(b.Client);
            var owner = HeldFlowPlugin.ProcessOf(b.Services);
            var ownerId = FenceSteps.ReplicaIdOf(b.Services);
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(owner);
            using (var first = await HeldFlowPlugin.SubmitUntilAnsweredAsync(onA, flowId, SubmitBound))
            {
                first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
            }

            plugin.Log.SubmitsOf(flowId).Should().Equal([ownerId], "a submit landing on A is relayed to the owner");

            await factory.StallFenceAsync(b.Services);
            using (var onB = await HeldFlowPlugin.SubmitAsync(b.Client, flowId))
            {
                onB.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "a fenced replica serves no request; the balancer retries elsewhere");
            }

            using (var relayed = await HeldFlowPlugin.SubmitAsync(onA, flowId))
            {
                relayed.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await relayed.Content.ReadAsStringAsync());
                (await AcceptanceSupport.ErrorCodeAsync(relayed)).Should().Be(ConfigFlowErrorCodes.FlowOwnerBusy, "the fenced owner takes no step");
            }

            plugin.Log.SubmitsOf(flowId).Should().HaveCount(1, "no step ran while the owner was fenced");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(
                owner, "the owner's process is still present, so nobody adopted its flow");

            ClusterAcceptanceFactory.FaultsOf(b.Services).ClearAll();
            await ReplicaPhases.WaitForPhaseAsync(b.Services, Reeve.Cluster.ReplicaPhase.Serving, ReadmissionBound);
            using (var after = await HeldFlowPlugin.SubmitUntilAnsweredAsync(onA, flowId, SubmitBound))
            {
                after.StatusCode.Should().Be(HttpStatusCode.OK, await after.Content.ReadAsStringAsync());
            }

            plugin.Log.SubmitsOf(flowId).Should().Equal([ownerId, ownerId], "the readmitted owner continues its own flow");
            (await HeldFlowPlugin.StoredOwnerAsync(factory.Services, flowId)).Should().Be(owner);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }
}
