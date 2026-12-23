using AwesomeAssertions;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PooledCameraAcrossReplicasTests(ClusterAcceptanceFactory factory)
{
    [Fact]
    public async Task A_viewer_on_either_replica_gets_the_relay_and_the_signals_of_the_plugin_reach_the_replica_of_the_viewer()
    {
        await RunAsync("pooled-camera", async (rig, _, deviceId) =>
        {
            foreach (var replica in new[] { rig.B, rig.C })
            {
                await ExchangeSignalsAsync(replica, deviceId);
            }

            rig.Probe.Lines().Count(line => line.StartsWith("webrtc-signal:inside:Offer|", StringComparison.Ordinal))
                .Should().Be(2, "the message of each viewer reached the plugin");
        });
    }

    private static async Task ExchangeSignalsAsync(FencedReplica replica, Guid deviceId)
    {
        var bound = PoolHostBounds.Rest;
        using var socket = await PoolHostArrangement.Within(PoolHostViewerSocket.ConnectAsync(replica, deviceId, bound), bound, "the signalling socket opens");
        var announced = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the socket announces the ice servers");
        var fromPlugin = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the signal the plugin raised while it opened reaches the socket at the viewer's replica");
        await socket.SendAsync("""{"type":"offer","sdp":"v=0 from the viewer"}""", bound);
        var answer = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the answer of the plugin to the viewer message reaches the socket");

        announced.GetProperty("type").GetString().Should().Be("ice-servers");
        fromPlugin.GetProperty("type").GetString().Should().Be("candidate");
        answer.GetProperty("type").GetString().Should().Be("answer");
        answer.GetProperty("sdp").GetString().Should().Be("fixture-answer");
    }

    private async Task RunAsync(string name, Func<PoolHostArrangement, Guid, Guid, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true, PoolHostArrangement.PluginTypeId, new Dictionary<string, string> { ["webrtc"] = "open", ["webrtc-can"] = "true" });
            var deviceId = await rig.SeedCameraAsync(instanceId, "inside");
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);
            await history(rig, instanceId, deviceId);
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
