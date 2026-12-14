using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Tests.Plugins.Workloads;
using Reeve.MatterBridge.Protocol;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeSessionPlaneTests
{
    private static readonly Guid BridgeInstanceId = Guid.Parse("5b0e4f3a-1c2d-4e6f-8a9b-0c1d2e3f4a5b");

    [Fact]
    public async Task A_second_bridge_session_for_the_same_instance_is_REFUSED_by_the_gateway_single_session_rule()
    {
        var registry = NewRegistry();

        var first = new FakeBridgeHandle(BridgeInstanceId, Guid.NewGuid());
        var second = new FakeBridgeHandle(BridgeInstanceId, Guid.NewGuid());

        await registry.RegisterAsync(first);
        await registry.RegisterAsync(second);

        first.Closed.Should().BeTrue("the prior bridge session is force-closed by the single-session rule");
        first.CloseReason.Should().Contain("superseded");
        second.Closed.Should().BeFalse("the newest bridge session survives");

        var session = await registry.GetSessionAsync(BridgeInstanceId);
        session!.SessionId.Should().Be(second.SessionId);
    }

    [Fact]
    public async Task The_session_channel_routes_a_backend_to_bridge_COMMAND_to_the_registry_session()
    {
        var registry = NewRegistry();
        var handle = new FakeBridgeHandle(BridgeInstanceId, Guid.NewGuid());
        await registry.RegisterAsync(handle);

        var channel = new WorkloadRegistryMatterBridgeSessionChannel(registry, BridgeLocator());
        (await channel.GetBridgeSessionIdAsync()).Should().Be(handle.SessionId);

        var snapshot = new MatterBridgeExposeSnapshot([], Revision: 7);
        var command = MatterBridgeSessionFrames.CreateExposeSnapshotCommand(snapshot);
        var delivered = await channel.SendCommandAsync(command);

        delivered.Should().BeTrue();
        handle.LastFrame.Should().NotBeNull();
        handle.LastFrame!.Type.Should().Be(SessionFrameType.Command);
    }

    [Fact]
    public async Task The_session_channel_reports_offline_and_drops_when_no_bridge_session_is_registered()
    {
        var registry = NewRegistry();
        var channel = new WorkloadRegistryMatterBridgeSessionChannel(registry, BridgeLocator());

        (await channel.GetBridgeSessionIdAsync()).Should().BeNull();
        var sent = await channel.SendCommandAsync(SessionProtocol.CreateCommand(new AdapterCommand("k", Guid.NewGuid())));
        sent.Should().BeFalse("with no live bridge session the send is a no-op — the reconnect snapshot re-syncs");
    }

    [Fact]
    public async Task The_session_channel_drops_a_command_while_no_bridge_application_is_deployed()
    {
        var registry = NewRegistry();
        var handle = new FakeBridgeHandle(BridgeInstanceId, Guid.NewGuid());
        await registry.RegisterAsync(handle);
        var channel = new WorkloadRegistryMatterBridgeSessionChannel(registry, Substitute.For<IApplicationWorkloadLocator>());

        (await channel.GetBridgeSessionIdAsync()).Should().BeNull();
        (await channel.SendCommandAsync(SessionProtocol.CreateCommand(new AdapterCommand("k", Guid.NewGuid())))).Should().BeFalse();
        handle.LastFrame.Should().BeNull();
    }

    [Fact]
    public async Task The_session_channel_looks_the_bridge_up_again_when_the_row_it_remembers_has_no_session()
    {
        var registry = NewRegistry();
        var handle = new FakeBridgeHandle(BridgeInstanceId, Guid.NewGuid());
        await registry.RegisterAsync(handle);
        var locator = BridgeLocator();
        locator.Known(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId).Returns(Guid.NewGuid());
        var channel = new WorkloadRegistryMatterBridgeSessionChannel(registry, locator);

        (await channel.GetBridgeSessionIdAsync()).Should().Be(handle.SessionId);
        (await channel.SendCommandAsync(SessionProtocol.CreateCommand(new AdapterCommand("k", Guid.NewGuid())))).Should().BeTrue();
        handle.LastFrame.Should().NotBeNull();
    }

    private static IApplicationWorkloadLocator BridgeLocator()
    {
        var locator = Substitute.For<IApplicationWorkloadLocator>();
        locator.FindAsync(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, Arg.Any<CancellationToken>())
            .Returns((Guid?)BridgeInstanceId);
        locator.IsCurrentAsync(
                BridgeInstanceId, MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, Arg.Any<CancellationToken>())
            .Returns(true);
        return locator;
    }

    private static RedisWorkloadSessionRegistry NewRegistry()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-test");
        var clock = Substitute.For<IWorkloadClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var services = new ServiceCollection().BuildServiceProvider();
        return new RedisWorkloadSessionRegistry(
            new WorkloadPresenceStoreFake(), replica,
            Substitute.For<IWorkloadClusterBus>(),
            Substitute.For<IWorkloadPresenceNotifier>(),
            services.GetRequiredService<IServiceScopeFactory>(), clock,
            new InProcessWorkloadCommandAwaiter(), Options.Create(new WorkloadGatewayOptions()),
            NullLogger<RedisWorkloadSessionRegistry>.Instance);
    }

    [Fact]
    public async Task The_sink_routes_the_bridge_instances_matterBridge_DATA_to_the_host_inbound()
    {
        var inner = Substitute.For<IWorkloadSessionSink>();
        var inbound = Substitute.For<IMatterBridgeSessionInbound>();
        var sink = new MatterBridgeSessionSink(inner, inbound, BridgeLocator(), NullLogger<MatterBridgeSessionSink>.Instance);

        var canonicalCommand = new MatterBridgeCanonicalCommand("c1", Guid.NewGuid().ToString(), 1,
            new CanonicalDeviceCommandRequest(DeviceType.Light, []));
        var frame = MatterBridgeSessionFrames.CreateCanonicalCommandData(canonicalCommand);

        await sink.OnDataAsync(BridgeInstanceId, frame);

        await inbound.Received(1).IngestDataAsync(
            Arg.Is<SessionEnvelope>(e => e.DataKind == MatterBridgeDataKinds.CanonicalCommand), Arg.Any<CancellationToken>());
        await inner.DidNotReceiveWithAnyArgs().OnDataAsync(default, default!, default);
    }

    [Fact]
    public async Task The_sink_routes_the_media_ticket_request_to_the_host_rather_than_the_device_pipeline()
    {
        var inner = Substitute.For<IWorkloadSessionSink>();
        var inbound = Substitute.For<IMatterBridgeSessionInbound>();
        var sink = new MatterBridgeSessionSink(inner, inbound, BridgeLocator(), NullLogger<MatterBridgeSessionSink>.Instance);

        var request = new MatterBridgeMediaTicketRequest("c9", Guid.NewGuid().ToString(), 2);
        var frame = SessionProtocol.CreateData(request, MatterBridgeDataKinds.MediaTicketRequest);

        await sink.OnDataAsync(BridgeInstanceId, frame);

        await inbound.Received(1).IngestDataAsync(
            Arg.Is<SessionEnvelope>(e => e.DataKind == MatterBridgeDataKinds.MediaTicketRequest), Arg.Any<CancellationToken>());
        await inner.DidNotReceiveWithAnyArgs().OnDataAsync(default, default!, default);
    }

    [Fact]
    public async Task The_sink_delegates_a_DIFFERENT_instances_DATA_frame_to_the_inner_sink()
    {
        var inner = Substitute.For<IWorkloadSessionSink>();
        var inbound = Substitute.For<IMatterBridgeSessionInbound>();
        var sink = new MatterBridgeSessionSink(inner, inbound, BridgeLocator(), NullLogger<MatterBridgeSessionSink>.Instance);

        var otherInstance = Guid.NewGuid();
        var frame = SessionProtocol.CreateData(new { externalId = "x" }, "someOtherDownstreamKind");

        await sink.OnDataAsync(otherInstance, frame);

        await inbound.DidNotReceiveWithAnyArgs().IngestDataAsync(default!, default);
        await inner.Received(1).OnDataAsync(otherInstance, Arg.Any<SessionEnvelope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_sink_drops_the_bridges_empty_generic_snapshot_instead_of_routing_it_to_the_device_pipeline()
    {
        var inner = Substitute.For<IWorkloadSessionSink>();
        var inbound = Substitute.For<IMatterBridgeSessionInbound>();
        var sink = new MatterBridgeSessionSink(inner, inbound, BridgeLocator(), NullLogger<MatterBridgeSessionSink>.Instance);

        await sink.OnSnapshotAsync(BridgeInstanceId, new SnapshotPayloadEnvelope([], []));

        await inner.DidNotReceiveWithAnyArgs().OnSnapshotAsync(default, default!, default);
    }

    [Fact]
    public async Task The_bridges_snapshot_tells_the_host_its_session_opened_and_another_instances_does_not()
    {
        var inner = Substitute.For<IWorkloadSessionSink>();
        var inbound = Substitute.For<IMatterBridgeSessionInbound>();
        var sink = new MatterBridgeSessionSink(inner, inbound, BridgeLocator(), NullLogger<MatterBridgeSessionSink>.Instance);

        await sink.OnSnapshotAsync(Guid.NewGuid(), new SnapshotPayloadEnvelope([], []));
        inbound.DidNotReceive().OnBridgeSessionOpened();

        await sink.OnSnapshotAsync(BridgeInstanceId, new SnapshotPayloadEnvelope([], []));
        inbound.Received(1).OnBridgeSessionOpened();
    }

    private sealed class FakeBridgeHandle(Guid instanceId, Guid sessionId) : IWorkloadSessionHandle
    {
        public CancellationToken ClosingToken => CancellationToken.None;

        public Guid InstanceId { get; } = instanceId;
        public Guid SessionId { get; } = sessionId;
        public WorkloadSessionInfo Info { get; } = new(
            instanceId, sessionId, "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        public bool Closed { get; private set; }
        public string? CloseReason { get; private set; }
        public SessionEnvelope? LastFrame { get; private set; }

        public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default) =>
            SendAsync(SessionProtocol.CreateCommand(command), cancellationToken);

        public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
        {
            LastFrame = envelope;
            return ValueTask.FromResult(true);
        }

        public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default)
        {
            Closed = true;
            CloseReason = reason;
            return ValueTask.CompletedTask;
        }
    }
}
