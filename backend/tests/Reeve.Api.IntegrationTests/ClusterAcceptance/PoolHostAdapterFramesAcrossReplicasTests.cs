using System.Net;
using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Api.IntegrationTests.ClusterHost;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostAdapterFramesAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string WorkloadId = "fixture-workload";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    private static DiscoveredDeviceMessage Discovered(string externalId) => new(externalId, "Acme");

    private static DeviceStateMessage State(string externalId) => new(externalId, new Dictionary<string, object>());

    private static string DiscoveredLine(string externalId) => $"ingest:discovered:{externalId}|Acme|||||none";

    private static string StateLine(string externalId) => $"ingest:state:{externalId}||||";

    private static async Task<(PoolHostArrangement.HostedPool Pool, ConnectedPoolProcess Process, Guid Instance, Guid Workload)> ArrangeAsync(
        PoolHostArrangement rig, string typeId, IReadOnlyDictionary<string, string>? settings = null)
    {
        var pool = await rig.CreatePoolAsync();
        var process = rig.StartProcess(rig.BridgeB, pool);
        await Task.WhenAll(rig.InstallAsync(typeId), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
        await rig.AssignAsync(rig.B, pool, typeId);
        await rig.WaitAssignedEverywhereAsync(pool, typeId);
        var instanceId = await rig.CreateInstanceAsync(enabled: true, typeId, settings);
        await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {process.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the host");
        await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
        await PoolHostArrangement.WaitRemoteAsync(rig.C.Services, instanceId);
        var workload = await rig.SeedWorkloadAsync(rig.C, instanceId, typeId, WorkloadId);
        return (pool, process, instanceId, workload);
    }

    [Fact]
    public async Task A_snapshot_a_state_and_a_discovery_sent_to_the_other_replica_reach_the_plugin_at_the_host()
    {
        await RunAsync("pool-host-frames", async rig =>
        {
            var (_, _, _, workload) = await ArrangeAsync(rig, PoolHostArrangement.PluginTypeId);
            using var session = await PoolHostArrangement.ConnectGatewayAsync(rig.C, workload);

            await session.SendSnapshotAsync([Discovered("dev-a")], [State("dev-a")], PoolHostBounds.Rest);
            await session.SendStateAsync(State("dev-b"), PoolHostBounds.Rest);
            await session.SendDiscoveredAsync(Discovered("dev-c"), PoolHostBounds.Rest);

            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync(DiscoveredLine("dev-a")), PoolHostBounds.Settled, "the snapshot discovery entry reaches the plugin at the host");
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync(StateLine("dev-a")), PoolHostBounds.Settled, "the snapshot state entry reaches the plugin at the host");
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync(StateLine("dev-b")), PoolHostBounds.Settled, "the state reaches the plugin at the host");
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync(DiscoveredLine("dev-c")), PoolHostBounds.Settled, "the discovery reaches the plugin at the host");
            var ingested = rig.Probe.Lines().Where(line => line.StartsWith("ingest:", StringComparison.Ordinal)).ToList();
            ingested.Should().Equal(DiscoveredLine("dev-a"), StateLine("dev-a"), StateLine("dev-b"), DiscoveredLine("dev-c"));
        });
    }

    [Fact]
    public async Task A_data_frame_sent_to_the_other_replica_reaches_the_plugin_at_the_host()
    {
        await RunAsync("pool-host-data-frame", async rig =>
        {
            var (_, _, _, workload) = await ArrangeAsync(rig, PoolHostArrangement.PluginTypeId);
            using var session = await PoolHostArrangement.ConnectGatewayAsync(rig.C, workload);

            await session.SendDataAsync("vendor.frame", "{\"nodeId\":42}", PoolHostBounds.Rest);

            await PoolHostArrangement.Within(
                rig.Probe.WaitForLineAsync("ingest:data:vendor.frame|{\"nodeId\":42}"), PoolHostBounds.Settled, "the data frame reaches the plugin at the host");
        });
    }

    [Fact]
    public async Task The_plugin_at_the_host_is_told_a_session_held_by_the_other_replica_is_local()
    {
        await RunAsync("pool-host-ownership", async rig =>
        {
            var settings = new Dictionary<string, string>
            {
                ["facade"] = "workloads.ownership",
                ["facade-arg"] = JsonSerializer.Serialize(
                    new { workloadId = WorkloadId, kind = "scan", correlation = Guid.NewGuid(), payload = "{}", oversize = false, timeoutMs = 0, instance = Guid.Empty, background = false },
                    JsonSerializerOptions.Web),
            };
            var (_, process, instanceId, workload) = await ArrangeAsync(rig, PoolHostArrangement.RemoteTypeId, settings);
            using var session = await PoolHostArrangement.ConnectGatewayAsync(rig.C, workload);

            using var reload = await rig.ReloadAsync(rig.C, instanceId);
            reload.StatusCode.Should().Be(HttpStatusCode.OK, await reload.Content.ReadAsStringAsync());

            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {process.ProcessId}", count: 2), PoolHostBounds.PoolStart, "the instance starts again and asks who holds the session");
            var asked = rig.Probe.Lines().Where(line => line.StartsWith("facade-result:", StringComparison.Ordinal)).ToList();
            asked.Should().HaveCount(2);
            asked[^1].Should().Be("facade-result:" + JsonSerializer.Serialize(WorkloadSessionOwnership.Local, JsonSerializerOptions.Web));
        });
    }

    [Fact]
    public async Task After_the_pool_process_is_replaced_the_other_replica_closes_its_session_and_the_plugin_receives_the_snapshot_again()
    {
        await RunAsync("pool-host-resync", async rig =>
        {
            var (pool, first, _, workload) = await ArrangeAsync(rig, PoolHostArrangement.PluginTypeId);
            using var session = await PoolHostArrangement.ConnectGatewayAsync(rig.C, workload);
            await session.SendSnapshotAsync([Discovered("dev-a")], [State("dev-a")], PoolHostBounds.Rest);
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync(StateLine("dev-a")), PoolHostBounds.Settled, "the snapshot reaches the plugin before the replacement");

            await first.DisposeAsync();
            var second = rig.StartProcess(rig.BridgeB, pool);
            await rig.WaitAdmittedAsync(rig.B, second, pool, PoolHostBounds.AdmissionAfterLoss(rig.B.Services));
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {second.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the new pool process");
            await session.WaitForCloseFrameAsync("reconnect for a fresh snapshot", PoolHostBounds.StatusView(rig.C.Services) + PoolHostBounds.PoolStart);
            using var reconnected = await PoolHostArrangement.ConnectGatewayAsync(rig.C, workload);
            await reconnected.SendSnapshotAsync([Discovered("dev-b")], [State("dev-b")], PoolHostBounds.Rest);

            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync(StateLine("dev-b")), PoolHostBounds.Settled, "the snapshot of the new session reaches the new copy");
            var lines = rig.Probe.Lines();
            lines.ToList().IndexOf(StateLine("dev-b")).Should().BeGreaterThan(lines.ToList().IndexOf($"started {second.ProcessId}"));
        });
    }

    [Fact]
    public async Task After_the_pool_moves_to_the_other_replica_a_session_held_by_the_former_host_reconnects_and_its_frames_reach_the_plugin()
    {
        await RunAsync("pool-host-move-former-host-session", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var first = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, first, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true, settings: new Dictionary<string, string> { ["ingested-state"] = "report" });
            var deviceId = await rig.SeedDeviceAsync(instanceId);
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {first.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the first host");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            var workload = await rig.SeedWorkloadAsync(rig.B, instanceId, PoolHostArrangement.PluginTypeId, WorkloadId);
            using var session = await PoolHostArrangement.ConnectGatewayAsync(rig.B, workload);

            await first.DisposeAsync();
            var second = rig.StartProcess(rig.BridgeC, pool);
            await rig.WaitAdmittedAsync(rig.C, second, pool, PoolHostBounds.AdmissionAfterLoss(rig.C.Services));
            await PoolHostArrangement.Within(rig.Probe.WaitForLineAsync($"started {second.ProcessId}"), PoolHostBounds.PoolStart, "the instance starts in the pool process at the new host");
            var closeFrames = await session.WaitUntilClosedAsync(PoolHostBounds.StatusView(rig.B.Services) + PoolHostBounds.PoolStart);
            closeFrames.Should().Contain(frame => frame.Contains("reconnect", StringComparison.Ordinal), "the former host asks its session to reconnect");
            await PoolHostArrangement.WaitRemoteAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitUnfencedAsync(rig.B, workload);

            await ReconnectingUntilAsync(rig.B, workload, async () =>
            {
                await PoolHostArrangement.Within(
                    rig.Probe.WaitForLineAsync(StateLine(PoolHostArrangement.DeviceSourceId)), PoolHostBounds.Settled, "the snapshot sent to the former host reaches the plugin at the new host");
                await Waits.UntilAsync(
                    async () => await rig.SourceOfAsync(deviceId) is { Health: SourceHealth.Online, OfflineByHost: false, Availability: DeviceAvailability.Online },
                    "the device of the session at the former host is online",
                    PoolHostBounds.Settled);
            });
        });
    }

    private const int SessionsAskedToReconnectAtMost = 3;

    private static async Task ReconnectingUntilAsync(FencedReplica at, Guid workload, Func<Task> settle)
    {
        var settled = settle();
        var asked = new List<string>();
        for (var connection = 1; connection <= SessionsAskedToReconnectAtMost; connection++)
        {
            using var session = await PoolHostArrangement.ConnectGatewayAsync(at, workload);
            await session.SendSnapshotAsync([Discovered(PoolHostArrangement.DeviceSourceId)], [State(PoolHostArrangement.DeviceSourceId)], PoolHostBounds.Rest);
            using var stop = new CancellationTokenSource();
            var closed = session.WaitUntilClosedAsync(2 * PoolHostBounds.Settled, stop.Token);
            try
            {
                if (await Task.WhenAny(settled, closed) == settled)
                {
                    await settled;
                    return;
                }

                asked.AddRange(await closed);
            }
            finally
            {
                await stop.CancelAsync();
                await closed.ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }

        throw new InvalidOperationException(
            $"The former host closed the session {SessionsAskedToReconnectAtMost} times before its frames reached the plugin; the close frames: [{string.Join(" | ", asked)}].");
    }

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
