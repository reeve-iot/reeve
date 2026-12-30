using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class SnapshotIngestorParityTests
{
    private static readonly Guid WorkloadInstanceId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PluginInstanceId = new("22222222-2222-2222-2222-222222222222");
    private const string PluginTypeId = "acme/adapter";

    private const string SecretExternalId = "secret-external-id-DO-NOT-LOG";
    private const string SecretPayload = "secret-telemetry-value-DO-NOT-LOG";

    private static (DevicePipelineWorkloadSessionSink Sink, IDeviceEventSink Pipeline, IPluginDataFrameRouter Router,
        RecordingLogger Logger, IWorkloadDiscoveryCandidateSink Candidates) Build(
        IAdapterTelemetryIngestor? ingestor, bool mapped = true)
    {
        var pipeline = Substitute.For<IDeviceEventSink>();

        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveTargetAsync(WorkloadInstanceId, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadIngestionTarget?>(new WorkloadIngestionTarget(pipeline, PluginInstanceId, PluginTypeId, "wl-1")));
        resolver.ResolveAsync(WorkloadInstanceId, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IDeviceEventSink?>(pipeline));

        var router = Substitute.For<IPluginDataFrameRouter>();
        router.ResolveIngestor(PluginInstanceId).Returns(mapped ? ingestor : null);
        router.IsInstanceLoaded(PluginInstanceId).Returns(true);

        var candidates = Substitute.For<IWorkloadDiscoveryCandidateSink>();
        candidates.TryEnqueue(Arg.Any<DiscoveryCandidateEnvelope>()).Returns(true);

        var logger = new RecordingLogger();
        var sink = new DevicePipelineWorkloadSessionSink(resolver, candidates, logger, router, TimeProvider.System, new InProcessWorkloadCommandAwaiter());
        return (sink, pipeline, router, logger, candidates);
    }

    [Fact]
    public async Task Snapshot_routes_every_entry_to_the_ingestor_identically_to_live_frames()
    {
        var d1 = new DiscoveredDeviceMessage("dev-a", "acme", FriendlyName: "A");
        var d2 = new DiscoveredDeviceMessage("dev-b", "acme", FriendlyName: "B");
        var s1 = new DeviceStateMessage("dev-a", new Dictionary<string, object> { ["on"] = true });
        var s2 = new DeviceStateMessage("dev-b", new Dictionary<string, object> { ["on"] = false });

        var snapshotIngestor = new RecordingIngestor();
        var (snapshotSink, snapshotPipeline, _, _, _) = Build(snapshotIngestor);
        await snapshotSink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstanceId), new SnapshotPayloadEnvelope(
            Devices: new[] { d1, d2 }, States: new[] { s1, s2 }));

        var liveIngestor = new RecordingIngestor();
        var (liveSink, livePipeline, _, _, _) = Build(liveIngestor);
        await liveSink.OnDiscoveredDeviceAsync(WorkloadInstanceId, d1);
        await liveSink.OnDiscoveredDeviceAsync(WorkloadInstanceId, d2);
        await liveSink.OnDeviceStateAsync(await liveSink.AfterSnapshotAsync(WorkloadInstanceId), s1);
        await liveSink.OnDeviceStateAsync(await liveSink.AfterSnapshotAsync(WorkloadInstanceId), s2);

        snapshotIngestor.Received.Should().Equal(liveIngestor.Received);
        snapshotIngestor.Received.Should().Equal(new object[] { d1, d2, s1, s2 });

        await snapshotPipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
        await snapshotPipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
        await livePipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
        await livePipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
    }

    [Fact]
    public async Task One_throwing_snapshot_entry_is_dropped_alone_and_the_rest_are_still_applied()
    {
        var d1 = new DiscoveredDeviceMessage(SecretExternalId, Vendor: SecretPayload, FriendlyName: SecretPayload);
        var d2 = new DiscoveredDeviceMessage("dev-b", "acme", FriendlyName: "B");
        var d3 = new DiscoveredDeviceMessage("dev-c", "acme", FriendlyName: "C");
        var s1 = new DeviceStateMessage("dev-a", new Dictionary<string, object> { ["on"] = true });

        var ingestor = new RecordingIngestor { ThrowWhen = m => ReferenceEquals(m, d2) };
        var (sink, pipeline, _, logger, _) = Build(ingestor);

        var act = async () => await sink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstanceId), new SnapshotPayloadEnvelope(
            Devices: new[] { d1, d2, d3 }, States: new[] { s1 }));

        await act.Should().NotThrowAsync();

        ingestor.Received.Should().Equal(new object[] { d1, d3, s1 });
        ingestor.Received.Should().NotContain(d2);

        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);
        logger.Entries.Should().Contain(e => e.EventId.Name == "WorkloadIngestorDispatchError");
        logger.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(1, "exactly the one throwing entry is logged");
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains(WorkloadInstanceId.ToString()));
        logger.AllText.Should().NotContain(SecretExternalId).And.NotContain(SecretPayload);
    }

    [Fact]
    public async Task Unmapped_snapshot_falls_back_to_the_generic_pipeline_for_every_entry()
    {
        var ingestor = Substitute.For<IAdapterTelemetryIngestor>();
        var (sink, pipeline, _, _, _) = Build(ingestor, mapped: false);
        var t1 = new Dictionary<string, object> { ["on"] = true };
        var t2 = new Dictionary<string, object> { ["on"] = false };
        var snapshot = new SnapshotPayloadEnvelope(
            Devices: new[]
            {
                new DiscoveredDeviceMessage("dev-a", "acme", FriendlyName: "A"),
                new DiscoveredDeviceMessage("dev-b", "acme", FriendlyName: "B"),
            },
            States: new[]
            {
                new DeviceStateMessage("dev-a", t1),
                new DeviceStateMessage("dev-b", t2),
            });

        await sink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstanceId), snapshot);

        await pipeline.Received(1).DeviceDiscoveredAsync(Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-a"), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceDiscoveredAsync(Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-b"), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceStateChangedAsync("dev-a", JsonSerializer.Serialize(t1), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceStateChangedAsync("dev-b", JsonSerializer.Serialize(t2), Arg.Any<CancellationToken>());

        await ingestor.DidNotReceiveWithAnyArgs().IngestDiscoveredDeviceAsync(default!, default);
        await ingestor.DidNotReceiveWithAnyArgs().IngestDeviceStateAsync(default!, default);
    }

    [Fact]
    public async Task Snapshot_state_entry_preserves_double_underscore_keys_verbatim_to_the_ingestor()
    {
        var telemetry = new Dictionary<string, object>
        {
            ["__adapterPubKey"] = "BASE64-PUBKEY==",
            ["battery"] = 87,
        };
        var state = new DeviceStateMessage("sensor-1", telemetry);
        var ingestor = new RecordingIngestor();
        var (sink, _, _, _, _) = Build(ingestor);

        await sink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstanceId), new SnapshotPayloadEnvelope(
            Devices: Array.Empty<DiscoveredDeviceMessage>(), States: new[] { state }));

        ingestor.Received.Should().ContainSingle().Which.Should().BeSameAs(state);
        var received = ((DeviceStateMessage)ingestor.Received[0]).Telemetry;
        received.Should().ContainKey("__adapterPubKey");
        received["__adapterPubKey"].Should().Be("BASE64-PUBKEY==");
        received.Keys.Should().Contain(k => k.StartsWith("__", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Snapshot_candidate_entry_routes_to_the_candidate_pipeline_not_the_ingestor()
    {
        var candidate = new DiscoveredDeviceMessage("AA:BB:CC:DD:EE:01", "bt", Capabilities: new[] { "ble-candidate" });
        var real = new DiscoveredDeviceMessage("real-dev", "acme", FriendlyName: "Real");
        var ingestor = new RecordingIngestor();
        var (sink, pipeline, _, _, candidates) = Build(ingestor);

        await sink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstanceId), new SnapshotPayloadEnvelope(
            Devices: new[] { candidate, real }, States: Array.Empty<DeviceStateMessage>()));

        candidates.Received(1).TryEnqueue(Arg.Is<DiscoveryCandidateEnvelope>(e => e.Type == "ble" && e.Identifier == "AA:BB:CC:DD:EE:01"));
        ingestor.Received.Should().Equal(new object[] { real });
        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
    }

    [Fact]
    public async Task Unmapped_snapshot_generic_branch_throw_on_a_middle_entry_is_isolated_and_the_rest_apply()
    {
        var ingestor = Substitute.For<IAdapterTelemetryIngestor>();
        var (sink, pipeline, _, logger, _) = Build(ingestor, mapped: false);

        pipeline.When(p => p.DeviceDiscoveredAsync(
                Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-b"), Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("generic pipeline DB write blew up"));

        var t1 = new Dictionary<string, object> { ["on"] = true };
        var snapshot = new SnapshotPayloadEnvelope(
            Devices: new[]
            {
                new DiscoveredDeviceMessage("dev-a", "acme", FriendlyName: "A"),
                new DiscoveredDeviceMessage("dev-b", "acme", FriendlyName: "B"),
                new DiscoveredDeviceMessage("dev-c", "acme", FriendlyName: "C"),
            },
            States: new[] { new DeviceStateMessage("dev-a", t1) });

        var act = async () => await sink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstanceId), snapshot);
        await act.Should().NotThrowAsync();

        await pipeline.Received(1).DeviceDiscoveredAsync(Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-a"), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceDiscoveredAsync(Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-c"), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceStateChangedAsync("dev-a", JsonSerializer.Serialize(t1), Arg.Any<CancellationToken>());

        logger.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(1, "exactly the one throwing generic entry is logged");
        logger.Entries.Should().Contain(e => e.EventId.Name == "WorkloadIngestorDispatchError");
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains(WorkloadInstanceId.ToString()));

        await ingestor.DidNotReceiveWithAnyArgs().IngestDiscoveredDeviceAsync(default!, default);
        await ingestor.DidNotReceiveWithAnyArgs().IngestDeviceStateAsync(default!, default);
    }

    [Fact]
    public async Task Snapshot_aborts_when_a_genuine_cancellation_propagates_from_an_entry()
    {
        using var cts = new CancellationTokenSource();
        var d1 = new DiscoveredDeviceMessage("dev-a", "acme", FriendlyName: "A");
        var d2 = new DiscoveredDeviceMessage("dev-b", "acme", FriendlyName: "B");
        var d3 = new DiscoveredDeviceMessage("dev-c", "acme", FriendlyName: "C");

        var cancelling = new CancellingIngestor(cts, cancelOn: m => ReferenceEquals(m, d2));
        var (sink, _, _, logger, _) = Build(cancelling);

        var act = async () => await sink.OnSnapshotAsync(
            new AdapterSessionStates(WorkloadInstanceId),
            new SnapshotPayloadEnvelope(Devices: new[] { d1, d2, d3 }, States: Array.Empty<DeviceStateMessage>()),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();

        cancelling.Received.Should().Equal(new object[] { d1 });
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task Candidate_trace_log_does_not_leak_the_adapter_influenceable_externalId()
    {
        var candidate = new DiscoveredDeviceMessage(SecretExternalId, "bt", Capabilities: new[] { "ble-candidate" });
        var ingestor = new RecordingIngestor();
        var (sink, _, _, logger, candidates) = Build(ingestor);

        await sink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstanceId), new SnapshotPayloadEnvelope(
            Devices: new[] { candidate }, States: Array.Empty<DeviceStateMessage>()));

        candidates.Received(1).TryEnqueue(Arg.Is<DiscoveryCandidateEnvelope>(e => e.Type == "ble" && e.Identifier == SecretExternalId));
        logger.AllText.Should().NotContain(SecretExternalId);
        logger.Entries.Should().Contain(e => e.Message.Contains("ble") && e.Message.Contains(WorkloadInstanceId.ToString()));
    }

    private sealed class RecordingIngestor : IAdapterTelemetryIngestor
    {
        public List<object> Received { get; } = new();
        public Func<object, bool>? ThrowWhen { get; init; }

        public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
        {
            if (ThrowWhen?.Invoke(message) == true)
            {
                throw new InvalidOperationException("ingestor discovery parse blew up");
            }

            Received.Add(message);
            return Task.CompletedTask;
        }

        public Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
        {
            if (ThrowWhen?.Invoke(message) == true)
            {
                throw new InvalidOperationException("ingestor state parse blew up");
            }

            Received.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class CancellingIngestor(CancellationTokenSource cts, Func<object, bool> cancelOn) : IAdapterTelemetryIngestor
    {
        public List<object> Received { get; } = new();

        public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
            => CancelOrRecord(message);

        public Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
            => CancelOrRecord(message);

        private Task CancelOrRecord(object message)
        {
            if (cancelOn(message))
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }

            Received.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingLogger : ILogger<DevicePipelineWorkloadSessionSink>
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = new();
        public string AllText => string.Join("\n", Entries.Select(e => e.Message));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, eventId, formatter(state, exception)));
            }
        }
    }
}
