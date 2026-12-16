using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.Workloads;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadGatewaySessionIngestionTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private static HelloFrame Hello() => new(Instance.ToString(), "1.0.0", "spec-hash", new ProtocolRange("1", "1"));

    private static WorkloadGatewayConnection NewConnection(FakeWebSocket socket, IWorkloadSessionSink sink)
        => new(socket, Instance, Guid.NewGuid(), Hello(), Now, null, sink, NoObservationSession.Instance, new FakeConfigActionRunner(), TimeProvider.System, NullLogger.Instance);

    private static async Task DrainAsync(WorkloadGatewayConnection connection)
        => await connection.ReceiveLoopAsync(() => Now, _ => Task.CompletedTask, CancellationToken.None);

    [Fact]
    public async Task An_inbound_device_state_frame_reaches_the_device_pipeline_for_the_attributed_instance()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var sink = NewSink(pipeline);
        var connection = NewConnection(socket, sink);

        var telemetry = new Dictionary<string, object> { ["power"] = "ON", ["battery"] = 90 };
        var state = new DeviceStateMessage("loopback-1", telemetry);
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateData(state)));
        socket.CompleteInbound();

        await DrainAsync(connection);

        socket.SentFrames.Should().Contain(f => f.Type == SessionFrameType.Ack);
        pipeline.StateChanges.Should().ContainSingle()
            .Which.Should().Be(("loopback-1", JsonSerializer.Serialize(telemetry)));
    }

    [Fact]
    public async Task An_inbound_discovery_frame_registers_the_device_in_the_pipeline()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var sink = NewSink(pipeline);
        var connection = NewConnection(socket, sink);

        var discovered = new DiscoveredDeviceMessage("loopback-1", Vendor: "echo", FriendlyName: "Loopback");
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateData(discovered)));
        socket.CompleteInbound();

        await DrainAsync(connection);

        pipeline.Discovered.Should().ContainSingle().Which.Should().Be(("loopback-1", "Loopback"));
    }

    [Fact]
    public async Task A_discovered_frame_with_NO_vendor_routes_to_discovery_via_the_discriminator_not_dropped()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var sink = NewSink(pipeline);
        var connection = NewConnection(socket, sink);

        var discovered = new DiscoveredDeviceMessage("no-vendor-dev", Vendor: "", FriendlyName: null);
        var frame = SessionProtocol.CreateData(discovered);
        frame.DataKind.Should().Be(SessionDataKinds.Discovered);
        socket.EnqueueInbound(SessionProtocol.Serialize(frame));
        socket.CompleteInbound();

        await DrainAsync(connection);

        pipeline.Discovered.Should().ContainSingle().Which.SourceId.Should().Be("no-vendor-dev");
        pipeline.StateChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_frame_with_EMPTY_telemetry_routes_to_state_via_the_discriminator_not_dropped()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var sink = NewSink(pipeline);
        var connection = NewConnection(socket, sink);

        var emptyTelemetry = new Dictionary<string, object>();
        var state = new DeviceStateMessage("empty-state-dev", emptyTelemetry);
        var frame = SessionProtocol.CreateData(state);
        frame.DataKind.Should().Be(SessionDataKinds.State);
        socket.EnqueueInbound(SessionProtocol.Serialize(frame));
        socket.CompleteInbound();

        await DrainAsync(connection);

        pipeline.StateChanges.Should().ContainSingle()
            .Which.Should().Be(("empty-state-dev", JsonSerializer.Serialize(emptyTelemetry)));
        pipeline.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_data_frame_with_no_discriminator_falls_back_to_the_shape_heuristic()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var sink = NewSink(pipeline);
        var connection = NewConnection(socket, sink);

        const string untypedFrame =
            """{"messageId":"22222222-2222-2222-2222-222222222222","type":"data","payload":{"externalId":"untyped-dev","telemetry":{"power":"ON"}}}""";
        socket.EnqueueInbound(untypedFrame);
        socket.CompleteInbound();

        await DrainAsync(connection);

        pipeline.StateChanges.Should().ContainSingle().Which.SourceId.Should().Be("untyped-dev");
    }

    [Fact]
    public async Task A_discriminated_frame_whose_payload_does_not_parse_is_dropped_with_a_warning_never_bound_to_health()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var recordingLogger = new RecordingLogger();
        var sink = NewSink(pipeline);
        var connection = new WorkloadGatewayConnection(socket, Instance, Guid.NewGuid(), Hello(), Now, null, sink, NoObservationSession.Instance, new FakeConfigActionRunner(), TimeProvider.System, recordingLogger);

        const string mismatched =
            """{"messageId":"33333333-3333-3333-3333-333333333333","type":"data","dataKind":"state","payload":[1,2,3]}""";
        socket.EnqueueInbound(mismatched);
        socket.CompleteInbound();

        await DrainAsync(connection);

        pipeline.StateChanges.Should().BeEmpty();
        pipeline.Discovered.Should().BeEmpty();
        socket.SentFrames.Should().Contain(f => f.Type == SessionFrameType.Ack);
        recordingLogger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("State", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Repeated_undeliverable_frames_warn_once_per_kind_and_drop_the_rest_at_debug()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var recordingLogger = new RecordingLogger();
        var connection = new WorkloadGatewayConnection(socket, Instance, Guid.NewGuid(), Hello(), Now, null, NewSink(pipeline), NoObservationSession.Instance, new FakeConfigActionRunner(), TimeProvider.System, recordingLogger);

        for (var i = 0; i < 5; i++)
        {
            socket.EnqueueInbound(
                $$"""{"messageId":"{{Guid.NewGuid()}}","type":"data","dataKind":"state","payload":[1,2,3]}""");
            socket.EnqueueInbound($$"""{"messageId":"{{Guid.NewGuid()}}","type":"data","payload":[1]}""");
        }
        socket.CompleteInbound();

        await DrainAsync(connection);

        recordingLogger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(2,
            "each drop reason warns once per session, however many frames hit it");
        recordingLogger.Entries.Count(e => e.Level == LogLevel.Debug && e.Message.Contains("dropping", StringComparison.Ordinal))
            .Should().Be(8);
    }

    [Fact]
    public async Task A_state_frame_without_an_external_id_is_dropped_without_reaching_the_pipeline()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var recordingLogger = new RecordingLogger();
        var connection = new WorkloadGatewayConnection(socket, Instance, Guid.NewGuid(), Hello(), Now, null, NewSink(pipeline), NoObservationSession.Instance, new FakeConfigActionRunner(), TimeProvider.System, recordingLogger);

        socket.EnqueueInbound(
            """{"messageId":"44444444-4444-4444-4444-444444444444","type":"data","dataKind":"state","payload":{"telemetry":{"on":true}}}""");
        socket.CompleteInbound();

        await DrainAsync(connection);

        pipeline.StateChanges.Should().BeEmpty();
        recordingLogger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("did not parse");
    }

    [Theory]
    [InlineData("""{"states":[{"externalId":"loopback-1","telemetry":{"on":true}}]}""")]
    [InlineData("""{"devices":[{"externalId":"loopback-1","vendor":"echo"}]}""")]
    public async Task A_snapshot_that_omits_an_empty_section_still_applies_the_other(string payload)
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var connection = NewConnection(socket, NewSink(pipeline));

        socket.EnqueueInbound(
            $$"""{"messageId":"55555555-5555-5555-5555-555555555555","type":"snapshot","payload":{{payload}}}""");
        socket.CompleteInbound();

        await DrainAsync(connection);

        (pipeline.StateChanges.Count + pipeline.Discovered.Count).Should().Be(1,
            "a client that omits an empty array (omitempty, a null list) must not lose the whole snapshot");
    }

    [Fact]
    public async Task An_inbound_health_frame_routes_to_health_via_the_discriminator()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var sink = NewSink(pipeline);
        var connection = NewConnection(socket, sink);

        var health = new AdapterHealthMessage("echo", "adapter-1", AdapterStatus.Online, "1", ["echo"]);
        var frame = SessionProtocol.CreateData(health);
        frame.DataKind.Should().Be(SessionDataKinds.Health);
        socket.EnqueueInbound(SessionProtocol.Serialize(frame));
        socket.CompleteInbound();

        await DrainAsync(connection);

        pipeline.StateChanges.Should().BeEmpty();
        pipeline.Discovered.Should().BeEmpty();
        socket.SentFrames.Should().Contain(f => f.Type == SessionFrameType.Ack);
    }

    [Fact]
    public async Task An_inbound_snapshot_frame_resyncs_devices_and_states()
    {
        using var socket = new FakeWebSocket();
        var pipeline = new RecordingDeviceEventSink();
        var sink = NewSink(pipeline);
        var connection = NewConnection(socket, sink);

        var telemetry = new Dictionary<string, object> { ["on"] = true };
        var snapshot = new SnapshotPayload(
            new[] { new DiscoveredDeviceMessage("loopback-1", "echo", FriendlyName: "Loopback") },
            new[] { new DeviceStateMessage("loopback-1", telemetry) });
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateSnapshot(snapshot)));
        socket.CompleteInbound();

        await DrainAsync(connection);

        pipeline.Discovered.Should().ContainSingle().Which.SourceId.Should().Be("loopback-1");
        pipeline.StateChanges.Should().ContainSingle()
            .Which.Should().Be(("loopback-1", JsonSerializer.Serialize(telemetry)));
    }

    private sealed class StubResolver(Guid expected, IDeviceEventSink pipeline) : IWorkloadDeviceIngestionResolver
    {
        public long LifecycleGenerationOf(Guid moduleInstanceId) => 0;

        public ValueTask<IDeviceEventSink?> ResolveAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default)
            => new(workloadInstanceId == expected ? pipeline : null);
    }

    private sealed class NoCandidateSink : IWorkloadDiscoveryCandidateSink
    {
        public bool TryEnqueue(Reeve.Discovery.Contracts.DiscoveryCandidateEnvelope envelope) => true;
    }

    private static DevicePipelineWorkloadSessionSink NewSink(IDeviceEventSink pipeline)
        => new(new StubResolver(Instance, pipeline), new NoCandidateSink(),
            NullLogger<DevicePipelineWorkloadSessionSink>.Instance, new NoPluginDataFrameRouter(), TimeProvider.System);

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private sealed class RecordingDeviceEventSink : IDeviceEventSink
    {
        public List<(string SourceId, string FriendlyName)> Discovered { get; } = new();
        public List<(string SourceId, string StateJson)> StateChanges { get; } = new();

        public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken)
        {
            Discovered.Add((device.SourceId, device.FriendlyName));
            return Task.CompletedTask;
        }

        public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken)
        {
            StateChanges.Add((deviceSourceId, stateJson));
            return Task.CompletedTask;
        }

        public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeWebSocket : WebSocket
    {
        private readonly Channel<byte[]?> _inbound = Channel.CreateUnbounded<byte[]?>();
        public List<SessionEnvelope> SentFrames { get; } = new();

        public void EnqueueInbound(string frameJson) => _inbound.Writer.TryWrite(Encoding.UTF8.GetBytes(frameJson));
        public void CompleteInbound() => _inbound.Writer.TryWrite(null);

        public override WebSocketCloseStatus? CloseStatus { get; }
        public override string? CloseStatusDescription { get; }
        public override WebSocketState State { get; } = WebSocketState.Open;
        public override string? SubProtocol { get; }
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var frame = await _inbound.Reader.ReadAsync(cancellationToken);
            if (frame is null)
            {
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            var count = Math.Min(frame.Length, buffer.Count);
            Array.Copy(frame, 0, buffer.Array!, buffer.Offset, count);
            return new WebSocketReceiveResult(count, WebSocketMessageType.Text, endOfMessage: true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var json = Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count);
            var parsed = SessionProtocol.Parse(json);
            if (parsed is { IsSuccess: true, Envelope: { } envelope })
            {
                lock (SentFrames)
                {
                    SentFrames.Add(envelope);
                }
            }

            return Task.CompletedTask;
        }
    }
}
