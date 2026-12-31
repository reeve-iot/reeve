using System.Collections.Frozen;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeRemotePublisherTests : IAsyncLifetime
{
    private static readonly IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> On =
        new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true) };

    private readonly BridgeSessions sessions = new() { Location = new AdapterSessionLocation.At("reeve-backend-1") };
    private readonly InfrastructureTypedDeviceStateFeed states = new(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
    private readonly InfrastructureDeviceEventFeed events = new(NullLogger<InfrastructureDeviceEventFeed>.Instance);
    private readonly FakeClusterBus bus = new();
    private readonly FakeConfigView<MatterBridgeState> view = new();
    private readonly PressMetricsProbe metrics = new();
    private readonly ReplicaProcessIdentity replica;
    private readonly MatterBridgeRemotePublisher publisher;

    public MatterBridgeRemotePublisherTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("reeve-backend-0");
        replica = new ReplicaProcessIdentity(identity);
        publisher = new MatterBridgeRemotePublisher(states, events, sessions.Registry, sessions.Workloads, view, bus, replica, metrics.Metrics);
    }

    public async ValueTask InitializeAsync() => await publisher.StartAsync(CancellationToken.None);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task A_state_is_published_while_the_bridge_is_connected_to_another_replica()
    {
        var device = Guid.NewGuid();
        var source = Guid.NewGuid();

        await ReportAsync(device, source, version: 4);

        bus.Published.Should().ContainSingle().Which.Should().BeEquivalentTo(
            (ClusterChannels.MatterBridgeLiveState,
                (object?)new MatterBridgeLiveState(device, source, 4, true, DateTimeOffset.UnixEpoch, On)));
    }

    [Fact]
    public async Task A_press_is_published_with_the_name_the_other_copies_of_it_carry()
    {
        var press = Press(button: 2);

        await events.PublishAsync(press, CancellationToken.None);

        bus.Published.Should().Equal((ClusterChannels.MatterBridgeButtonPress, new MatterBridgeButtonPress(
            press.LogicalDeviceId, 2, press.OccurredAtUtc, DeviceEventKey.OfPress(press), replica.Local.ProcessId)));
        metrics.Outcomes.Should().Equal("forwarded");
    }

    [Fact]
    public async Task An_event_without_a_button_is_not_published()
    {
        await events.PublishAsync(Press(button: null), CancellationToken.None);

        bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dial_rotation_is_not_published_as_a_press()
    {
        await events.PublishAsync(
            Press(button: 2) with
            {
                EventType = DeviceEventTypeTokens.DialRotated,
                Payload = new DeviceEventPayload(ButtonIndex: 2) { Steps = 1 },
            },
            CancellationToken.None);

        bus.Published.Should().BeEmpty();
    }

    public static TheoryData<AdapterSessionLocation> NotRemote() =>
        [new AdapterSessionLocation.Here(), new AdapterSessionLocation.Nowhere(), new AdapterSessionLocation.NotKnownYet()];

    [Theory]
    [MemberData(nameof(NotRemote))]
    public async Task Nothing_is_published_unless_the_bridge_is_connected_to_another_replica(AdapterSessionLocation location)
    {
        sessions.Location = location;

        await ReportAsync(Guid.NewGuid(), Guid.NewGuid(), version: 1);
        await events.PublishAsync(Press(button: 1), CancellationToken.None);

        bus.Published.Should().BeEmpty();
        metrics.Outcomes.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_a_bridge_nothing_is_published_and_no_location_is_asked_for()
    {
        sessions.Workloads.Known(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId).Returns((Guid?)null);

        await ReportAsync(Guid.NewGuid(), Guid.NewGuid(), version: 1);

        bus.Published.Should().BeEmpty();
        sessions.Locates.Should().Be(0);
    }

    [Fact]
    public async Task A_stopped_publisher_publishes_nothing()
    {
        await publisher.StopAsync(CancellationToken.None);

        await ReportAsync(Guid.NewGuid(), Guid.NewGuid(), version: 1);
        await events.PublishAsync(Press(button: 1), CancellationToken.None);

        bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_and_a_press_of_a_device_that_is_not_exposed_are_not_published_and_no_location_is_asked_for()
    {
        Expose(Guid.NewGuid());

        await ReportAsync(Guid.NewGuid(), Guid.NewGuid(), version: 1);
        await events.PublishAsync(Press(button: 1), CancellationToken.None);

        bus.Published.Should().BeEmpty();
        metrics.Outcomes.Should().BeEmpty();
        sessions.Locates.Should().Be(0);
    }

    [Fact]
    public async Task A_state_and_a_press_of_an_exposed_device_are_published()
    {
        var press = Press(button: 1);
        Expose(press.LogicalDeviceId);

        await ReportAsync(press.LogicalDeviceId, Guid.NewGuid(), version: 1);
        await events.PublishAsync(press, CancellationToken.None);

        bus.Published.Select(published => published.Channel).Should().Equal(
            ClusterChannels.MatterBridgeLiveState, ClusterChannels.MatterBridgeButtonPress);
    }

    [Fact]
    public async Task A_device_exposed_later_is_published_from_then_on()
    {
        var device = Guid.NewGuid();
        var source = Guid.NewGuid();
        Expose();
        await ReportAsync(device, source, version: 1);

        Expose(device);
        await ReportAsync(device, source, version: 2);

        bus.Published.Should().ContainSingle().Which.Payload.Should().BeOfType<MatterBridgeLiveState>().Which.StateVersion.Should().Be(2);
    }

    private void Expose(params Guid[] devices) => view.Publish(new MatterBridgeState(
        new MatterBridgeOptions(Enabled: true, BridgeIdentityId: Guid.NewGuid()),
        devices.ToFrozenDictionary(id => id, _ => new MatterDeviceExposure(null, null, null)),
        FrozenDictionary<Guid, MatterSceneExposure>.Empty));

    private Task ReportAsync(Guid device, Guid source, long version) => states.PublishAsync(
        new TypedDeviceSnapshot(device, "source", "Light", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch),
        On, new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(source, version, []), CancellationToken.None);

    private static DeviceEventSnapshot Press(int? button) => new(
        Guid.NewGuid(), DeviceEventTypeTokens.ButtonSingleClick, new DeviceEventPayload(ButtonIndex: button), DateTimeOffset.UnixEpoch, null);
}
