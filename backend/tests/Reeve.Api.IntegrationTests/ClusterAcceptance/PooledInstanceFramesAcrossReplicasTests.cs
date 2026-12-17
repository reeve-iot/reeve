using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Adapters.Protocol;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PooledInstanceFramesAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string WorkloadId = "fixture-workload";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    private static DiscoveredDeviceMessage Discovered(string externalId) => new(externalId, "Acme");

    private static DeviceStateMessage State(string externalId) => new(externalId, new Dictionary<string, object>());

    private static string DiscoveredLine(string externalId) => $"ingest:discovered:{externalId}|Acme|||||none";

    private static string StateLine(string externalId) => $"ingest:state:{externalId}||||";

    [Theory]
    [InlineData("B")]
    [InlineData("C")]
    public async Task A_snapshot_a_state_and_a_discovery_sent_to_either_replica_reach_the_plugin_in_the_silo(string replicaName)
    {
        await RunAsync("pooled-frames-" + replicaName, async (rig, workload) =>
        {
            using var session = await PoolHostArrangement.ConnectGatewayAsync(replicaName == "B" ? rig.B : rig.C, workload);

            await session.SendSnapshotAsync([Discovered("dev-a")], [State("dev-a")], PoolHostBounds.Rest);
            await session.SendStateAsync(State("dev-b"), PoolHostBounds.Rest);
            await session.SendDiscoveredAsync(Discovered("dev-c"), PoolHostBounds.Rest);

            foreach (var line in new[] { DiscoveredLine("dev-a"), StateLine("dev-a"), StateLine("dev-b"), DiscoveredLine("dev-c") })
            {
                await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync(line), PoolHostBounds.Settled, $"the plugin in the silo receives {line}");
            }

            rig.Probe.Lines().Where(line => line.StartsWith("ingest:", StringComparison.Ordinal))
                .Should().Equal(DiscoveredLine("dev-a"), StateLine("dev-a"), StateLine("dev-b"), DiscoveredLine("dev-c"));
        });
    }

    [Theory]
    [InlineData("B")]
    [InlineData("C")]
    public async Task A_data_frame_sent_to_either_replica_reaches_the_plugin_in_the_silo(string replicaName)
    {
        await RunAsync("pooled-data-frame-" + replicaName, async (rig, workload) =>
        {
            using var session = await PoolHostArrangement.ConnectGatewayAsync(replicaName == "B" ? rig.B : rig.C, workload);

            await session.SendDataAsync("vendor.frame", "{\"nodeId\":42}", PoolHostBounds.Rest);

            await PoolHostArrangement.Within(
                rig.Probe.WaitForLineAsync("ingest:data:vendor.frame|{\"nodeId\":42}"), PoolHostBounds.Settled, "the data frame reaches the plugin in the silo");
        });
    }

    private async Task RunAsync(string name, Func<PoolHostArrangement, Guid, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);
            var workload = await rig.SeedWorkloadAsync(rig.C, instanceId, PoolHostArrangement.PluginTypeId, WorkloadId);
            await rig.B.Services.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.KnownWorkloadInstanceIds>().ReadAsync(CancellationToken.None);
            await history(rig, workload);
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
