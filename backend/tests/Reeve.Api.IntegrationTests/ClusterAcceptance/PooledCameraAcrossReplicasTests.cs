using AwesomeAssertions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PooledCameraAcrossReplicasTests(ClusterAcceptanceFactory factory)
{
    [Fact]
    public async Task A_viewer_on_the_replica_that_did_not_issue_the_binding_of_the_camera_instance_gets_the_relay_and_the_signals_of_the_plugin_reach_that_replica()
    {
        await RunAsync("pooled-camera-other-replica", async (rig, instanceId, deviceId) =>
        {
            await rig.HomeOnAsync(rig.C, instanceId);
            var bound = PoolHostBounds.Rest;

            using var socket = await PoolHostArrangement.Within(PoolHostViewerSocket.ConnectAsync(rig.B, deviceId, bound), bound, "the signalling socket at the replica that did not issue the binding opens");
            var announced = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the socket announces the ice servers");
            var fromPlugin = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the signal the plugin raised while it opened reaches the socket at the viewer's replica");
            await socket.SendAsync("""{"type":"offer","sdp":"v=0 from the viewer"}""", bound);
            var answer = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the answer of the plugin to the viewer message reaches the socket");

            announced.GetProperty("type").GetString().Should().Be("ice-servers");
            fromPlugin.GetProperty("type").GetString().Should().Be("candidate");
            answer.GetProperty("type").GetString().Should().Be("answer");
            answer.GetProperty("sdp").GetString().Should().Be("fixture-answer");
            rig.Probe.Lines().Should().Contain(line => line.StartsWith("webrtc-signal:inside:Offer|", StringComparison.Ordinal), "the viewer message reached the plugin");
        });
    }

    [Fact]
    public async Task A_viewer_on_the_replica_that_issued_the_binding_of_the_camera_instance_still_gets_the_relay()
    {
        await RunAsync("pooled-camera-issuing-replica", async (rig, instanceId, deviceId) =>
        {
            await rig.HomeOnAsync(rig.C, instanceId);
            var bound = PoolHostBounds.Rest;

            using var socket = await PoolHostArrangement.Within(PoolHostViewerSocket.ConnectAsync(rig.C, deviceId, bound), bound, "the signalling socket at the issuing replica opens");
            await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the socket announces the ice servers");
            var fromPlugin = await PoolHostArrangement.Within(socket.ReadAsync(bound), bound, "the signal the plugin raised while it opened reaches the socket");

            fromPlugin.GetProperty("type").GetString().Should().Be("candidate");
        });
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
