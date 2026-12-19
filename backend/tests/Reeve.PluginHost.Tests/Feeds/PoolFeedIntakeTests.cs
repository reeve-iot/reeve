using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Tests.Feeds;

public sealed class PoolFeedIntakeTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static CreateInstanceRequest Subscribing(PoolRig rig, Guid instanceId, Reeve.Tests.Shared.ProbeFile probe, string feed, bool allTypes = false, params string[] types)
    {
        var request = rig.CreateRequest(instanceId, probe, ("feed", feed));
        return request with { Grant = rig.Files.Prepared(request.Grant with { Facades = [HostFacades.DevicesRead], AllDeviceTypesGranted = allTypes, GrantedDeviceTypes = types }) };
    }

    private static readonly Guid Sender = Guid.NewGuid();
    private static long sequence;

    private static FeedDelivery State(string source, string json) =>
        new(FeedChannel.State, JsonSerializer.SerializeToUtf8Bytes(
            new StateSnapshotWire(Guid.NewGuid(), source, json, DateTimeOffset.UnixEpoch, null, null), PoolFeedJson.Default.StateSnapshotWire), Sender, Interlocked.Increment(ref sequence));

    [Fact]
    public async Task A_delivery_reaches_the_plugins_handler_in_the_pool()
    {
        await using var rig = await PoolRig.StartAsync();
        var runtime = new PoolInstanceRuntime(rig.Host);
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        await runtime.CreateAsync(Subscribing(rig, instanceId, probe, "state", allTypes: true), CancellationToken.None).WaitAsync(HangGuard);
        await runtime.StartAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);

        runtime.Feed(instanceId, State("source-1", """{"on":true}"""));

        await probe.WaitForLineAsync("""feed:source-1:{"on":true}""");
    }

    [Fact]
    public async Task A_delivery_for_an_unknown_instance_an_instance_without_feeds_and_a_disposed_instance_is_dropped_without_a_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var runtime = new PoolInstanceRuntime(rig.Host);
        var silent = Guid.NewGuid();
        var disposed = Guid.NewGuid();
        await runtime.CreateAsync(Prepared(rig, rig.CreateRequest(silent)), CancellationToken.None).WaitAsync(HangGuard);
        await runtime.CreateAsync(Subscribing(rig, disposed, rig.NewProbe(), "state", allTypes: true), CancellationToken.None).WaitAsync(HangGuard);
        await runtime.StartAsync(disposed, CancellationToken.None).WaitAsync(HangGuard);
        await runtime.DisposeAsync(disposed, CancellationToken.None).WaitAsync(HangGuard);

        var feed = () =>
        {
            runtime.Feed(Guid.NewGuid(), State("s", "{}"));
            runtime.Feed(silent, State("s", "{}"));
            runtime.Feed(disposed, State("s", "{}"));
        };

        feed.Should().NotThrow();
    }

    [Fact]
    public async Task An_instance_started_again_subscribes_again_and_gets_the_next_delivery()
    {
        await using var rig = await PoolRig.StartAsync();
        var runtime = new PoolInstanceRuntime(rig.Host);
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        await runtime.CreateAsync(Subscribing(rig, instanceId, probe, "state", allTypes: true), CancellationToken.None).WaitAsync(HangGuard);
        await runtime.StartAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);
        await runtime.DisposeAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);
        runtime.Feed(instanceId, State("source-1", """{"n":1}"""));

        await runtime.CreateAsync(Subscribing(rig, instanceId, probe, "state", allTypes: true), CancellationToken.None).WaitAsync(HangGuard);
        await runtime.StartAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard);
        runtime.Feed(instanceId, State("source-1", """{"n":2}"""));

        await probe.WaitForLineAsync("""feed:source-1:{"n":2}""");
        probe.Lines().Should().NotContain("""feed:source-1:{"n":1}""");
    }

    private static CreateInstanceRequest Prepared(PoolRig rig, CreateInstanceRequest request) =>
        request with { Grant = rig.Files.Prepared(request.Grant) };
}
