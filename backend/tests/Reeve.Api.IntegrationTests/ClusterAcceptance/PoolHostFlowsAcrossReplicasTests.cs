using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostFlowsAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string ActionId = "pair";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_configuration_flow_started_at_the_other_replica_for_a_type_in_the_pool_at_the_host_completes_through_it_and_creates_the_instance()
    {
        await RunAsync("pool-host-config-flow", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            await HostKnownAtAsync(rig, pool);

            using var start = await rig.StartConfigFlowAsync(rig.C, PoolHostArrangement.PluginTypeId);
            start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
            using var started = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
            var flowId = started.RootElement.GetProperty("flowId").GetString()!;
            using var submit = await rig.SubmitFlowAsync(
                rig.C, flowId, "start", new Dictionary<string, object?> { ["host"] = "example", ["probe"] = rig.Probe.Path });

            submit.StatusCode.Should().Be(HttpStatusCode.OK, await submit.Content.ReadAsStringAsync());
            using var done = JsonDocument.Parse(await submit.Content.ReadAsStringAsync());
            done.RootElement.GetProperty("done").GetBoolean().Should().BeTrue("the flow that another replica relayed to the host finished through the replica that received the request");
            var instanceId = done.RootElement.GetProperty("pluginInstanceId").GetGuid();
            rig.Track(instanceId);
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {process.ProcessId}"), PoolHostBounds.PoolStart, "the instance the flow created starts in the pool process at the host");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
        });
    }

    [Fact]
    public async Task An_action_flow_started_at_the_other_replica_for_an_instance_at_the_host_runs_its_submit()
    {
        await RunAsync("pool-host-action-flow", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);

            using var start = await rig.StartActionFlowAsync(rig.C, instanceId, ActionId);
            start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync());
            using var started = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
            var flowId = started.RootElement.GetProperty("flowId").GetString()!;
            using var submit = await rig.SubmitFlowAsync(rig.C, flowId, started.RootElement.GetProperty("step").GetProperty("id").GetString()!, new Dictionary<string, object?>());

            submit.StatusCode.Should().Be(HttpStatusCode.OK, await submit.Content.ReadAsStringAsync());
            using var done = JsonDocument.Parse(await submit.Content.ReadAsStringAsync());
            done.RootElement.GetProperty("done").GetBoolean().Should().BeTrue("the submit ran at the host that owns the flow");
        });
    }

    [Fact]
    public async Task A_start_for_a_pool_that_no_replica_hosts_answers_503_not_pool_host()
    {
        await RunAsync("pool-host-flow-no-host", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            await HostKnownAtAsync(rig, pool);
            await process.DisposeAsync();
            await Waits.UntilAsync(
                async () => (await rig.PoolOfAsync(rig.C, pool.Id)).HostReplicaId is null,
                $"replica {rig.C.ReplicaId} no longer names a host of the pool {pool.Id}",
                PoolHostBounds.PoolLossRecorded(rig.B.Services) + PoolHostBounds.StatusView(rig.C.Services));

            using var start = await rig.StartConfigFlowAsync(rig.C, PoolHostArrangement.PluginTypeId);

            start.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await start.Content.ReadAsStringAsync());
            using var problem = JsonDocument.Parse(await start.Content.ReadAsStringAsync());
            problem.RootElement.GetProperty("errorCode").GetString().Should().Be(PluginInstanceNotPoolHostException.ErrorCode);
        });
    }

    private static Task HostKnownAtAsync(PoolHostArrangement rig, PoolHostArrangement.HostedPool pool) =>
        Waits.UntilAsync(
            async () => (await rig.PoolOfAsync(rig.C, pool.Id)).HostReplicaId == rig.B.ReplicaId,
            $"the pool list of replica {rig.C.ReplicaId} names replica {rig.B.ReplicaId} as the host",
            PoolHostBounds.StatusView(rig.C.Services));

    private async Task RunAsync(string name, Func<PoolHostArrangement, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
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
