using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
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
    public async Task A_pooled_trigger_is_armed_by_the_trigger_host_and_armed_again_by_the_next_ensure_after_its_silo_was_lost()
    {
        await RunAsync("pool-trigger-ensure", async rig =>
        {
            var holder = await UnitKinds.WaitForHolderAsync(factory.Hosts, TriggerHostOwnedUnit.Key);
            holder.Should().NotBeSameAs(rig.B.Services, "replica B was built without the trigger-host kind");
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            await rig.WaitConnectedEverywhereAsync(pool);
            var ensure = holder.GetRequiredService<AutomationTriggerReloader>();

            var workflowId = await CreateFiringAutomationAsync(rig);

            await Waits.UntilAsync(
                async () =>
                {
                    ensure.RequestSyncHere();
                    return await SucceededRunsAsync(rig, workflowId) >= 1;
                },
                "the trigger the trigger host armed in the pool fires and its run completes",
                PoolHostBounds.PoolStart);

            var runsBeforeLoss = await SucceededRunsAsync(rig, workflowId);
            await rig.LoseSiloAsync(pool);
            await rig.WaitConnectedEverywhereAsync(pool);

            await Waits.UntilAsync(
                async () =>
                {
                    ensure.RequestSyncHere();
                    return await SucceededRunsAsync(rig, workflowId) > runsBeforeLoss;
                },
                "the next ensure arms the trigger again in the new silo and it fires",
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
