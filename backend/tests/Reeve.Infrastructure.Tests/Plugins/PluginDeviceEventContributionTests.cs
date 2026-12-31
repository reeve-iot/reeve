using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDeviceEventContributionTests
{
    private static readonly Guid Me = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid OwnedSwitchId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid OtherCameraId = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
    private static readonly Guid OtherLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d3");
    private static readonly Guid UnknownId = Guid.Parse("00000000-0000-0000-0000-0000000000d9");

    private static (PluginDeviceEventContribution Facade, IContributedDeviceEventSink Sink, List<Guid> Loads) Build(
        PluginDeviceTypeScope scope, IContributedDeviceEventSink? sink = null)
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("0xownedswitch", new OwnedDevice(Me, OwnedSwitchId, "switch"));
        owned.Own("0xothercamera", new OwnedDevice(Other, OtherCameraId, "camera"));
        owned.Own("0xotherlock", new OwnedDevice(Other, OtherLockId, "lock"));

        var types = new Dictionary<Guid, string>
        {
            [OtherCameraId] = "camera",
            [OtherLockId] = "lock",
            [OwnedSwitchId] = "switch",
        };
        var loads = new List<Guid>();
        sink ??= Substitute.For<IContributedDeviceEventSink>();
        var facade = new PluginDeviceEventContribution(
            Me, scope, index, Views(types, loads), sink, NullLogger.Instance);
        return (facade, sink, loads);
    }

    private static DeviceIngestViewCache Views(IReadOnlyDictionary<Guid, string> types, List<Guid> loads) =>
        new(
            (id, _) =>
            {
                loads.Add(id);
                return Task.FromResult(types.TryGetValue(id, out var type)
                    ? new DeviceIngestView
                    {
                        Id = id,
                        DeviceType = type,
                        RetiredAtUtc = null,
                        FreshnessTtlSecondsOverride = null,
                        Sources = [],
                        ActiveSource = null,
                        OutboundActiveDescriptor = null,
                    }
                    : null);
            },
            new TestClock(DateTimeOffset.UtcNow),
            new FakeClusterBus(),
            new DeviceIngestViewPending(),
            new FakeDeviceView());

    private static DeviceEventOccurredEvent Detection(string type = DeviceEventTypeTokens.CameraObjectDetected) =>
        new(Guid.Empty, type, new DeviceEventPayload(ObjectClass: "person"), DateTimeOffset.UtcNow);

    [Fact]
    public async Task Contributes_onto_another_plugins_device_of_an_allowed_type()
    {
        var (facade, sink, _) = Build(PluginDeviceTypeScope.FromNames(["Camera"]));

        var accepted = await facade.ContributeEventAsync(OtherCameraId, Detection(), null, CancellationToken.None);

        accepted.Should().BeTrue();
        await sink.Received(1).ContributeEventOntoDeviceAsync(
            OtherCameraId, Arg.Any<DeviceEventOccurredEvent>(), null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraMotionStarted)]
    [InlineData(DeviceEventTypeTokens.CameraMotionStopped)]
    public async Task Refuses_the_motion_edges_the_host_alone_publishes(string edge)
    {
        var (facade, sink, _) = Build(PluginDeviceTypeScope.FromNames(["Camera"]));

        var accepted = await facade.ContributeEventAsync(OtherCameraId, Detection(edge), null, CancellationToken.None);

        accepted.Should().BeFalse();
        await sink.DidNotReceive().ContributeEventOntoDeviceAsync(
            Arg.Any<Guid>(), Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraMotionDetected)]
    [InlineData(DeviceEventTypeTokens.CameraListening)]
    public async Task Accepts_a_camera_heartbeat_onto_a_camera(string heartbeat)
    {
        var (facade, sink, _) = Build(PluginDeviceTypeScope.FromNames(["Camera"]));

        var accepted = await facade.ContributeEventAsync(
            OtherCameraId, Detection(heartbeat), null, CancellationToken.None);

        accepted.Should().BeTrue();
        await sink.Received(1).ContributeEventOntoDeviceAsync(
            OtherCameraId, Arg.Any<DeviceEventOccurredEvent>(), null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraMotionDetected)]
    [InlineData(DeviceEventTypeTokens.CameraListening)]
    public async Task Refuses_a_camera_heartbeat_onto_a_device_that_is_not_a_camera(string heartbeat)
    {
        var (facade, sink, _) = Build(PluginDeviceTypeScope.FromNames(["Camera", "Lock"]));

        var accepted = await facade.ContributeEventAsync(
            OtherLockId, Detection(heartbeat), null, CancellationToken.None);

        accepted.Should().BeFalse();
        await sink.DidNotReceive().ContributeEventOntoDeviceAsync(
            Arg.Any<Guid>(), Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refuses_another_plugins_device_outside_the_granted_type_scope()
    {
        var (facade, sink, _) = Build(PluginDeviceTypeScope.FromNames(["Camera"]));

        var accepted = await facade.ContributeEventAsync(OtherLockId, Detection(), null, CancellationToken.None);

        accepted.Should().BeFalse();
        await sink.DidNotReceive().ContributeEventOntoDeviceAsync(
            Arg.Any<Guid>(), Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refuses_a_device_the_ownership_index_has_never_seen()
    {
        var (facade, sink, loads) = Build(PluginDeviceTypeScope.AllTypes);

        var accepted = await facade.ContributeEventAsync(UnknownId, Detection(), null, CancellationToken.None);

        accepted.Should().BeFalse();
        loads.Should().BeEmpty();
        await sink.DidNotReceive().ContributeEventOntoDeviceAsync(
            Arg.Any<Guid>(), Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Contributes_onto_its_own_device_of_a_disallowed_type()
    {
        var (facade, sink, _) = Build(PluginDeviceTypeScope.FromNames(["Camera"]));

        var accepted = await facade.ContributeEventAsync(OwnedSwitchId, Detection(), null, CancellationToken.None);

        accepted.Should().BeTrue();
        await sink.Received(1).ContributeEventOntoDeviceAsync(
            OwnedSwitchId, Arg.Any<DeviceEventOccurredEvent>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refuses_an_event_type_outside_the_known_vocabulary()
    {
        var (facade, sink, _) = Build(PluginDeviceTypeScope.FromNames(["Camera"]));

        var accepted = await facade.ContributeEventAsync(
            OtherCameraId, Detection("camera.somethingInvented"), null, CancellationToken.None);

        accepted.Should().BeFalse();
        await sink.DidNotReceive().ContributeEventOntoDeviceAsync(
            Arg.Any<Guid>(), Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refuses_when_the_flow_has_no_sink_to_report_to()
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("0xothercamera", new OwnedDevice(Other, OtherCameraId, "camera"));
        var facade = new PluginDeviceEventContribution(
            Me, PluginDeviceTypeScope.AllTypes, index, Views(new Dictionary<Guid, string>(), []),
            sink: null, NullLogger.Instance);

        var accepted = await facade.ContributeEventAsync(OtherCameraId, Detection(), null, CancellationToken.None);

        accepted.Should().BeFalse();
    }

    [Fact]
    public async Task Carries_the_observed_time_through_to_the_sink()
    {
        var observed = new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero);
        var (facade, sink, _) = Build(PluginDeviceTypeScope.FromNames(["Camera"]));

        await facade.ContributeEventAsync(OtherCameraId, Detection(), observed, CancellationToken.None);

        await sink.Received(1).ContributeEventOntoDeviceAsync(
            OtherCameraId, Arg.Any<DeviceEventOccurredEvent>(), observed, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Repeated_heartbeats_onto_one_camera_read_its_type_once()
    {
        var (facade, sink, loads) = Build(PluginDeviceTypeScope.FromNames(["Camera"]));

        for (var i = 0; i < 5; i++)
            await facade.ContributeEventAsync(
                OtherCameraId, Detection(DeviceEventTypeTokens.CameraMotionDetected), null, CancellationToken.None);

        loads.Should().ContainSingle();
        await sink.Received(5).ContributeEventOntoDeviceAsync(
            OtherCameraId, Arg.Any<DeviceEventOccurredEvent>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refuses_a_device_the_index_still_holds_but_that_no_longer_exists()
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("0xothercamera", new OwnedDevice(Other, OtherCameraId, "camera"));
        var sink = Substitute.For<IContributedDeviceEventSink>();
        var facade = new PluginDeviceEventContribution(
            Me, PluginDeviceTypeScope.AllTypes, index, Views(new Dictionary<Guid, string>(), []), sink, NullLogger.Instance);

        var accepted = await facade.ContributeEventAsync(OtherCameraId, Detection(), null, CancellationToken.None);

        accepted.Should().BeFalse();
        await sink.DidNotReceive().ContributeEventOntoDeviceAsync(
            Arg.Any<Guid>(), Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }
}
