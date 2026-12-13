using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostTriggerLaneTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_pooled_trigger_fires_at_the_pool_host_that_does_not_hold_the_trigger_host_and_fires_from_the_new_host_after_the_pool_moves()
    {
        await RunAsync("pool-host-trigger", async rig =>
        {
            var holder = await UnitKinds.WaitForHolderAsync([factory.Services, rig.B.Services, rig.C.Services], TriggerHostOwnedUnit.Key);
            holder.Should().NotBeSameAs(rig.B.Services, "replica B was built without the trigger-host kind");
            var pool = await rig.CreatePoolAsync();
            var first = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, first, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);

            var workflowId = await CreateFiringAutomationAsync(rig);

            await Waits.UntilAsync(
                async () => await SucceededRunsAsync(rig, workflowId) >= 1,
                "the trigger armed at the pool host fires and its run completes",
                PoolHostBounds.PoolStart);

            var runsBeforeMove = await SucceededRunsAsync(rig, workflowId);
            await first.DisposeAsync();
            var second = rig.StartProcess(rig.BridgeC, pool);
            await rig.WaitAdmittedAsync(rig.C, second, pool, PoolHostBounds.AdmissionAfterLoss(rig.C.Services));

            await Waits.UntilAsync(
                async () => await SucceededRunsAsync(rig, workflowId) > runsBeforeMove,
                "the trigger armed from the new pool host fires and its run completes",
                PoolHostBounds.PoolStart);
        });
    }

    private static async Task<Guid> CreateFiringAutomationAsync(PoolHostArrangement rig)
    {
        var workflowResponse = await PoolHostArrangement.Within(
            rig.B.Client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Pool trigger lane", null, SeededWorkflow.StartOnly, null, null)),
            PoolHostBounds.Rest,
            "the workflow is created");
        workflowResponse.StatusCode.Should().Be(HttpStatusCode.Created, await workflowResponse.Content.ReadAsStringAsync());
        var workflow = await workflowResponse.Content.ReadCreatedWorkflowAsync();

        var automationResponse = await PoolHostArrangement.Within(
            rig.B.Client.PostAsJsonAsync(
                "api/automations",
                new CreateAutomationRequest(
                    "Pool trigger lane", null, workflow!.Id, null,
                    [new CreateAutomationTriggerRequest(PoolHostArrangement.FiringTriggerTypeId, """{"fire":"start"}""")])),
            PoolHostBounds.Rest,
            "the automation is created");
        automationResponse.StatusCode.Should().Be(HttpStatusCode.Created, await automationResponse.Content.ReadAsStringAsync());
        return workflow.Id;
    }

    private static async Task<int> SucceededRunsAsync(PoolHostArrangement rig, Guid workflowId)
    {
        await using var scope = rig.B.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .CountAsync(log => log.WorkflowId == workflowId && log.Status == WorkflowExecutionStatus.Succeeded);
    }

    private async Task RunAsync(string name, Func<PoolHostArrangement, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(
            factory, name, services => UnitKinds.Remove(services, kind => kind == TriggerHostOwnedUnit.Key));
        Exception? failure = null;
        try
        {
            await history(rig);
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
