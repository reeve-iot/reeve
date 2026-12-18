using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostFlowsAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string ActionId = "pair";
    private const string RepairFlowId = "fixture-repair";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_configuration_flow_started_at_one_replica_is_submitted_at_the_other_and_creates_the_instance()
    {
        await RunAsync("pool-flow-config", async rig =>
        {
            using var start = await rig.StartConfigFlowAsync(rig.C, PoolHostArrangement.PluginTypeId);
            start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
            using var started = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
            var flowId = started.RootElement.GetProperty("flowId").GetString()!;

            using var submit = await rig.SubmitFlowAsync(
                rig.B, flowId, "start", new Dictionary<string, object?> { ["host"] = "example", ["probe"] = rig.Probe.Path });

            submit.StatusCode.Should().Be(HttpStatusCode.OK, await submit.Content.ReadAsStringAsync());
            using var done = JsonDocument.Parse(await submit.Content.ReadAsStringAsync());
            done.RootElement.GetProperty("done").GetBoolean().Should().BeTrue("the step ran in the pool for a flow another replica started");
            var instanceId = done.RootElement.GetProperty("pluginInstanceId").GetGuid();
            rig.Track(instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
        });
    }

    [Fact]
    public async Task An_action_flow_of_a_pooled_instance_started_at_one_replica_runs_its_submit_at_the_other()
    {
        await RunAsync("pool-flow-action", async rig =>
        {
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);

            using var start = await rig.StartActionFlowAsync(rig.C, instanceId, ActionId);
            start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
            using var started = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
            var flowId = started.RootElement.GetProperty("flowId").GetString()!;
            using var submit = await rig.SubmitFlowAsync(rig.B, flowId, started.RootElement.GetProperty("step").GetProperty("id").GetString()!, new Dictionary<string, object?>());

            submit.StatusCode.Should().Be(HttpStatusCode.OK, await submit.Content.ReadAsStringAsync());
            using var done = JsonDocument.Parse(await submit.Content.ReadAsStringAsync());
            done.RootElement.GetProperty("done").GetBoolean().Should().BeTrue("the submit ran in the pool, where the instance runs");
        });
    }

    [Fact]
    public async Task An_alert_of_a_pooled_instance_offers_its_repair_and_the_repair_flow_runs_its_steps_in_the_pool_from_either_replica()
    {
        await RunAsync("pool-flow-repair", async rig =>
        {
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);
            var alertId = await rig.RaiseRepairableAlertAsync(instanceId, RepairFlowId);

            var offered = await rig.C.Client.GetFromJsonAsync<AlertListResponse>("/api/alerts");
            using var start = await rig.StartRepairFlowAsync(rig.C, alertId);
            start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
            using var started = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
            var flowId = started.RootElement.GetProperty("flowId").GetString()!;
            using var submit = await rig.SubmitRepairFlowAsync(rig.B, alertId, flowId, started.RootElement.GetProperty("step").GetProperty("id").GetString()!);

            offered!.Items.Single(item => item.Id == alertId).RepairFlowId.Should().Be(RepairFlowId);
            submit.StatusCode.Should().Be(HttpStatusCode.OK, await submit.Content.ReadAsStringAsync());
            using var answered = JsonDocument.Parse(await submit.Content.ReadAsStringAsync());
            answered.RootElement.GetProperty("message").GetString().Should().Contain("The fixture repair has no step", "the step was answered by the plugin's repair flow in the pool");
        });
    }

    private async Task RunAsync(string name, Func<PoolHostArrangement, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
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
