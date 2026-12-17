using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class RemoteOwnerFramesTests
{
    private static readonly Guid WorkloadInstance = new("33333333-3333-3333-3333-333333333333");

    private readonly IDeviceEventSink pipeline = Substitute.For<IDeviceEventSink>();
    private readonly RecordingLogger<DevicePipelineWorkloadSessionSink> logger = new();

    private (DevicePipelineWorkloadSessionSink Sink, RemotePluginRig Rig) At(params string[] contracts)
    {
        var rig = new RemotePluginRig(contracts);
        rig.Forward.PoolAnswers("{}");
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedPlugin(rig.Forward.InstanceId).Returns((IReevePlugin?)null);
        manager.GetLoadedOrRemotePlugin(rig.Forward.InstanceId).Returns(rig.Plugin);
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveTargetAsync(WorkloadInstance, Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadIngestionTarget?>(
            new WorkloadIngestionTarget(pipeline, rig.Forward.InstanceId, RemotePluginRig.TypeId, "wl-1")));
        var sink = new DevicePipelineWorkloadSessionSink(
            resolver, Substitute.For<IWorkloadDiscoveryCandidateSink>(), logger, new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never()), TimeProvider.System);
        return (sink, rig);
    }

    private static DeviceStateMessage State(string externalId) => new(externalId, new Dictionary<string, object> { ["on"] = true });

    private static DiscoveredDeviceMessage Discovered(string externalId) => new(externalId, "acme", FriendlyName: externalId);

    private static SessionEnvelope Data(JsonElement payload) => new("m1", SessionFrameType.Data, payload, "vendor.frame");

    private static string[] Targets(RemotePluginRig rig) =>
        [.. rig.Forward.PoolCalls().Select(call => (string)call.GetArguments()[0]!)];

    [Fact]
    public async Task A_snapshot_a_state_a_discovery_and_a_data_frame_for_a_remote_owner_reach_its_host_in_the_order_they_arrived()
    {
        var (sink, rig) = At(InstanceContracts.AdapterTelemetry, InstanceContracts.AdapterDataFrames);

        await sink.OnSnapshotAsync(WorkloadInstance, new SnapshotPayloadEnvelope([Discovered("a"), Discovered("b")], [State("a"), State("b")]));
        await sink.OnDeviceStateAsync(WorkloadInstance, State("c"));
        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, Discovered("d"));
        await sink.OnDataAsync(WorkloadInstance, Data(JsonSerializer.SerializeToElement("payload")));

        Targets(rig).Should().Equal(
            AdapterTargets.Discovered, AdapterTargets.Discovered, AdapterTargets.State, AdapterTargets.State,
            AdapterTargets.State, AdapterTargets.Discovered, AdapterTargets.DataFrame);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_frames_of_a_remote_owner_without_an_ingestor_are_written_through_this_backends_own_pipeline()
    {
        var (sink, rig) = At(InstanceContracts.Input);

        await sink.OnDeviceStateAsync(WorkloadInstance, State("a"));
        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, Discovered("b"));

        await pipeline.Received(1).DeviceStateChangedAsync("a", Arg.Any<string>(), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceDiscoveredAsync(Arg.Any<DiscoveredUnknownDevice>(), Arg.Any<CancellationToken>());
        Targets(rig).Should().BeEmpty();
    }

    [Theory]
    [InlineData("plugin_failed")]
    [InlineData("too_large")]
    public async Task A_forward_that_fails_drops_one_frame_logs_one_error_and_the_next_frame_is_dispatched(string outcome)
    {
        var (sink, rig) = At(InstanceContracts.AdapterTelemetry, InstanceContracts.AdapterDataFrames);
        var failing = JsonSerializer.SerializeToElement("payload");
        switch (outcome)
        {
            case "plugin_failed":
                rig.Forward.PoolFails(new PoolCallException("plugin_failed", "the plugin refused the frame"));
                break;
            default:
                failing = JsonSerializer.SerializeToElement(new string('x', 1_200_000));
                rig.Forward.SenderRouter.AskOwnerAsync(
                        Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
                    .Returns(async call => call.ArgAt<string>(2).Length > 1024 * 1024
                        ? new OwnerAnswer.NotRun(OwnerNotRunReason.TooLarge)
                        : (OwnerAnswer)new OwnerAnswer.Ran(await rig.Forward.Host.HandleAsync(call.ArgAt<string>(2), call.ArgAt<CancellationToken>(4))));
                break;
        }

        await sink.OnDataAsync(WorkloadInstance, Data(failing));
        await sink.OnDataAsync(WorkloadInstance, Data(failing));

        logger.Entries.Count(entry => entry.Level == LogLevel.Error).Should().Be(1);

        rig.Forward.Plugins.GetPluginIncarnation(rig.Forward.InstanceId).Returns(new PluginIncarnation(rig.Forward.Plugin, PoolForwardRig.Incarnation));
        rig.Forward.PoolAnswers("{}");
        var before = Targets(rig).Length;
        await sink.OnDataAsync(WorkloadInstance, Data(JsonSerializer.SerializeToElement("fits")));

        Targets(rig).Length.Should().Be(before + 1);
        Targets(rig).Last().Should().Be(AdapterTargets.DataFrame);
    }

    [Fact]
    public async Task A_forward_to_a_host_that_replaced_the_incarnation_drops_one_frame_logs_one_warning_and_the_next_frame_is_dispatched()
    {
        var (sink, rig) = At(InstanceContracts.AdapterTelemetry, InstanceContracts.AdapterDataFrames);
        rig.Forward.Plugins.GetPluginIncarnation(rig.Forward.InstanceId).Returns((PluginIncarnation?)null);

        await sink.OnDataAsync(WorkloadInstance, Data(JsonSerializer.SerializeToElement("payload")));
        await sink.OnDataAsync(WorkloadInstance, Data(JsonSerializer.SerializeToElement("payload")));

        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Error);
        logger.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("ingestor dispatch")).Should().Be(1);

        rig.Forward.Plugins.GetPluginIncarnation(rig.Forward.InstanceId).Returns(new PluginIncarnation(rig.Forward.Plugin, PoolForwardRig.Incarnation));
        rig.Forward.PoolAnswers("{}");
        var before = Targets(rig).Length;
        await sink.OnDataAsync(WorkloadInstance, Data(JsonSerializer.SerializeToElement("fits")));

        Targets(rig).Length.Should().Be(before + 1);
        Targets(rig).Last().Should().Be(AdapterTargets.DataFrame);
    }
}
