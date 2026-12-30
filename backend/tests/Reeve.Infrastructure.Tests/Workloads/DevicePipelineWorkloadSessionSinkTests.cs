using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class DevicePipelineWorkloadSessionSinkTests
{
    private static readonly Guid WorkloadInstance = new("11111111-1111-1111-1111-111111111111");

    private static (DevicePipelineWorkloadSessionSink Sink, IDeviceEventSink Pipeline, IWorkloadDeviceIngestionResolver Resolver) Build(bool resolves = true)
    {
        var pipeline = Substitute.For<IDeviceEventSink>();
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IDeviceEventSink?>(resolves ? pipeline : null));
        var candidates = Substitute.For<IWorkloadDiscoveryCandidateSink>();

        var sink = new DevicePipelineWorkloadSessionSink(resolver, candidates, NullLogger<DevicePipelineWorkloadSessionSink>.Instance, new NoPluginDataFrameRouter(), TimeProvider.System, new InProcessWorkloadCommandAwaiter());
        return (sink, pipeline, resolver);
    }

    [Fact]
    public async Task OnDeviceStateAsync_routes_to_the_raw_state_path_with_serialized_telemetry()
    {
        var (sink, pipeline, _) = Build();
        var telemetry = new Dictionary<string, object> { ["power"] = "ON", ["battery"] = 87 };
        var state = new DeviceStateMessage("dev-1", telemetry);

        await sink.OnDeviceStateAsync(new AdapterSessionStates(WorkloadInstance), state);

        var expectedJson = JsonSerializer.Serialize(telemetry);
        await pipeline.Received(1).DeviceStateChangedAsync("dev-1", expectedJson, Arg.Any<CancellationToken>());
        await pipeline.DidNotReceive().DeviceStateChangedAsync(
            Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnDeviceStateAsync_hands_the_frame_timestamp_to_a_sink_that_records_source_time()
    {
        var pipeline = Substitute.For<IDeviceEventSink, ISourceTimedDeviceStateSink>();
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IDeviceEventSink?>(pipeline));
        var sink = new DevicePipelineWorkloadSessionSink(
            resolver, Substitute.For<IWorkloadDiscoveryCandidateSink>(),
            NullLogger<DevicePipelineWorkloadSessionSink>.Instance, new NoPluginDataFrameRouter(), TimeProvider.System, new InProcessWorkloadCommandAwaiter());
        var telemetry = new Dictionary<string, object> { ["power"] = 12.5 };
        var observed = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);

        await sink.OnDeviceStateAsync(new AdapterSessionStates(WorkloadInstance), new DeviceStateMessage("dev-1", telemetry, Timestamp: observed));

        await ((ISourceTimedDeviceStateSink)pipeline).Received(1).DeviceStateChangedAsync(
            "dev-1", JsonSerializer.Serialize(telemetry), observed, Arg.Any<CancellationToken>());
        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
    }

    [Fact]
    public async Task OnDiscoveredDeviceAsync_registers_an_unknown_device_with_external_id_and_friendly_name()
    {
        var (sink, pipeline, _) = Build();
        var discovered = new DiscoveredDeviceMessage("dev-2", Vendor: "acme", FriendlyName: "Kitchen Sensor");

        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, discovered);

        await pipeline.Received(1).DeviceDiscoveredAsync(
            Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-2" && d.FriendlyName == "Kitchen Sensor" && d.SourceTopic == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnDiscoveredDeviceAsync_falls_back_to_external_id_when_friendly_name_missing()
    {
        var (sink, pipeline, _) = Build();
        var discovered = new DiscoveredDeviceMessage("dev-3", Vendor: "acme", FriendlyName: null);

        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, discovered);

        await pipeline.Received(1).DeviceDiscoveredAsync(
            Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-3" && d.FriendlyName == "dev-3"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnSnapshotAsync_applies_discovery_before_state_for_the_whole_bundle()
    {
        var (sink, pipeline, resolver) = Build();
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

        await sink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstance), snapshot);

        await pipeline.Received(1).DeviceDiscoveredAsync(Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-a"), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceDiscoveredAsync(Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-b"), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceStateChangedAsync("dev-a", JsonSerializer.Serialize(t1), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceStateChangedAsync("dev-b", JsonSerializer.Serialize(t2), Arg.Any<CancellationToken>());
        await resolver.Received(1).ResolveAsync(WorkloadInstance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnHealthAsync_writes_no_device_frame_presence_is_server_owned()
    {
        var (sink, pipeline, resolver) = Build();
        var health = new AdapterHealthMessage("echo", "adapter-1", AdapterStatus.Online, "1", ["echo"]);

        await sink.OnHealthAsync(WorkloadInstance, health);

        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceAvailabilityChangedAsync(default!, default, default);
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default, default);
    }

    [Fact]
    public async Task A_command_response_ends_the_wait_for_its_correlation_and_no_other()
    {
        var awaiter = new InProcessWorkloadCommandAwaiter();
        var sink = new DevicePipelineWorkloadSessionSink(
            Substitute.For<IWorkloadDeviceIngestionResolver>(), Substitute.For<IWorkloadDiscoveryCandidateSink>(),
            NullLogger<DevicePipelineWorkloadSessionSink>.Instance, new NoPluginDataFrameRouter(), TimeProvider.System, awaiter);
        var response = new AdapterCommandResponse(Guid.NewGuid(), Success: true, PayloadJson: "{}");
        using var waiter = awaiter.RegisterWaiter(WorkloadInstance, response.CorrelationId);

        await sink.OnCommandResponseAsync(WorkloadInstance, new AdapterCommandResponse(Guid.NewGuid(), Success: true));
        waiter.Completion.IsCompleted.Should().BeFalse();
        await sink.OnCommandResponseAsync(WorkloadInstance, response);

        (await waiter.Completion).Should().BeSameAs(response);
    }

    [Fact]
    public async Task An_unresolvable_session_drops_the_frame_without_throwing()
    {
        var (sink, pipeline, _) = Build(resolves: false);
        var state = new DeviceStateMessage("dev-x", new Dictionary<string, object> { ["on"] = true });

        await sink.OnDeviceStateAsync(new AdapterSessionStates(WorkloadInstance), state);
        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, new DiscoveredDeviceMessage("dev-x", "acme"));
        await sink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstance), new SnapshotPayloadEnvelope(
            new[] { new DiscoveredDeviceMessage("dev-x", "acme") },
            new[] { state }));

        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
    }

    [Fact]
    public async Task An_unresolvable_session_drop_logs_a_WARNING_once_per_instance_not_silently()
    {
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IDeviceEventSink?>((IDeviceEventSink?)null));
        var logger = new RecordingLogger<DevicePipelineWorkloadSessionSink>();
        var candidates = Substitute.For<IWorkloadDiscoveryCandidateSink>();
        var sink = new DevicePipelineWorkloadSessionSink(resolver, candidates, logger, new NoPluginDataFrameRouter(), TimeProvider.System, new InProcessWorkloadCommandAwaiter());

        var state = new DeviceStateMessage("dev-x", new Dictionary<string, object> { ["on"] = true });
        await sink.OnDeviceStateAsync(new AdapterSessionStates(WorkloadInstance), state);
        await sink.OnDeviceStateAsync(new AdapterSessionStates(WorkloadInstance), state);
        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, new DiscoveredDeviceMessage("dev-x", "acme"));

        logger.Entries.Should().NotBeEmpty().And.OnlyContain(e => e.Level == LogLevel.Warning);
        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(1);
        logger.Entries.Should().Contain(e => e.Message.Contains(WorkloadInstance.ToString()));
    }

    [Fact]
    public async Task A_drop_whose_owner_is_stopped_warns_once_naming_that_owner()
    {
        var owner = Guid.NewGuid();
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveTargetAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadIngestionTarget?>((WorkloadIngestionTarget?)null));
        resolver.ResolveAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IDeviceEventSink?>((IDeviceEventSink?)null));
        resolver.FindStoppedOwnerAsync(WorkloadInstance, Arg.Any<CancellationToken>()).Returns(new ValueTask<Guid?>(owner));
        var logger = new RecordingLogger<DevicePipelineWorkloadSessionSink>();
        var sink = new DevicePipelineWorkloadSessionSink(
            resolver, Substitute.For<IWorkloadDiscoveryCandidateSink>(), logger, new NoPluginDataFrameRouter(), TimeProvider.System, new InProcessWorkloadCommandAwaiter());

        var state = new DeviceStateMessage("dev-x", new Dictionary<string, object> { ["on"] = true });
        await sink.OnDeviceStateAsync(new AdapterSessionStates(WorkloadInstance), state);
        await sink.OnDeviceStateAsync(new AdapterSessionStates(WorkloadInstance), state);

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain(owner.ToString(), "the drop is the stopped owner's, not a lost ownership row");
        await resolver.Received(1).FindStoppedOwnerAsync(WorkloadInstance, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_drop_whose_owner_lookup_faults_still_warns_and_does_not_throw()
    {
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveTargetAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadIngestionTarget?>((WorkloadIngestionTarget?)null));
        resolver.ResolveAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IDeviceEventSink?>((IDeviceEventSink?)null));
        resolver.FindStoppedOwnerAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns<ValueTask<Guid?>>(_ => throw new InvalidOperationException("database unreachable"));
        var logger = new RecordingLogger<DevicePipelineWorkloadSessionSink>();
        var sink = new DevicePipelineWorkloadSessionSink(
            resolver, Substitute.For<IWorkloadDiscoveryCandidateSink>(), logger, new NoPluginDataFrameRouter(), TimeProvider.System, new InProcessWorkloadCommandAwaiter());

        var act = async () => await sink.OnDeviceStateAsync(
            new AdapterSessionStates(WorkloadInstance), new DeviceStateMessage("dev-x", new Dictionary<string, object> { ["on"] = true }));

        await act.Should().NotThrowAsync();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain(WorkloadInstance.ToString());
    }

    [Fact]
    public async Task Unclaimed_data_kinds_are_capped_per_instance_with_one_suppression_warning()
    {
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IDeviceEventSink?>(Substitute.For<IDeviceEventSink>()));
        var logger = new RecordingLogger<DevicePipelineWorkloadSessionSink>();
        var sink = new DevicePipelineWorkloadSessionSink(resolver, Substitute.For<IWorkloadDiscoveryCandidateSink>(), logger, new NoPluginDataFrameRouter(), TimeProvider.System, new InProcessWorkloadCommandAwaiter());
        using var payload = JsonDocument.Parse("{}");

        for (var i = 0; i < DevicePipelineWorkloadSessionSink.MaxUnclaimedDataKindWarnings + 20; i++)
            await sink.OnDataAsync(WorkloadInstance, new SessionEnvelope("m1", SessionFrameType.Data, payload.RootElement, $"kind-{i}"));

        sink.UnclaimedDataKindWarningCount.Should().Be(DevicePipelineWorkloadSessionSink.MaxUnclaimedDataKindWarnings);
        logger.Entries.Count(entry => entry.Level == LogLevel.Warning).Should()
            .Be(DevicePipelineWorkloadSessionSink.MaxUnclaimedDataKindWarnings + 1);
        logger.Entries.Count(entry => entry.Message.Contains("suppressing further warnings", StringComparison.Ordinal)).Should().Be(1);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, string? ExceptionMessage)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception), exception?.ToString()));
            }
        }
    }
}
