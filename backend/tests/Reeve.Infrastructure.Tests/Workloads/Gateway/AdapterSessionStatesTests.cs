using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class AdapterSessionStatesTests
{
    private static readonly Guid Workload = Guid.NewGuid();
    private static readonly Guid Plugin = Guid.NewGuid();

    private readonly Incarnation first = new();
    private readonly Incarnation second = new();
    private readonly RecordingLogger<DevicePipelineWorkloadSessionSink> logger = new();
    private readonly IPluginDataFrameRouter router = Substitute.For<IPluginDataFrameRouter>();
    private readonly IWorkloadDeviceIngestionResolver resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
    private readonly AdapterSessionStates session = new(Workload);
    private readonly DevicePipelineWorkloadSessionSink sink;

    public AdapterSessionStatesTests()
    {
        Resolves(true);
        Runs(first);
        sink = new DevicePipelineWorkloadSessionSink(
            resolver, Substitute.For<IWorkloadDiscoveryCandidateSink>(), logger, router, TimeProvider.System, new InProcessWorkloadCommandAwaiter());
    }

    [Fact]
    public async Task States_after_the_snapshot_go_to_the_incarnation_the_snapshot_went_to()
    {
        await sink.OnSnapshotAsync(session, Snapshot("lamp"));
        await sink.OnDeviceStateAsync(session, State("lamp"));

        first.States.Should().Equal("lamp", "lamp");
    }

    [Fact]
    public async Task A_state_of_a_session_whose_snapshot_went_to_the_ended_incarnation_never_reaches_the_next_one()
    {
        await sink.OnSnapshotAsync(session, Snapshot("lamp"));
        first.Ended = true;
        Runs(second);

        await sink.OnDeviceStateAsync(session, State("lamp"));

        second.States.Should().BeEmpty();
        second.Devices.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_part_of_a_snapshot_keeps_the_session_with_the_incarnation_of_the_first_part()
    {
        await sink.OnSnapshotAsync(session, Snapshot("lamp"));
        first.Ended = true;
        Runs(second);

        await sink.OnSnapshotAsync(session, Snapshot("plug"));

        second.States.Should().BeEmpty();
    }

    [Fact]
    public async Task The_session_the_adapter_opens_after_the_start_brings_its_states_to_the_new_incarnation()
    {
        await sink.OnSnapshotAsync(session, Snapshot("lamp"));
        first.Ended = true;
        Runs(second);
        var next = new AdapterSessionStates(Workload);

        await sink.OnSnapshotAsync(next, Snapshot("lamp"));
        await sink.OnDeviceStateAsync(next, State("lamp"));

        second.Devices.Should().Equal("lamp");
        second.States.Should().Equal("lamp", "lamp");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task States_of_a_session_whose_snapshot_met_no_running_instance_are_dropped_once_one_runs(bool resolved)
    {
        Resolves(resolved);
        router.IsInstanceLoaded(Plugin).Returns(false);
        await sink.OnSnapshotAsync(session, Snapshot("lamp"));
        Resolves(true);
        Runs(second);

        await sink.OnDeviceStateAsync(session, State("lamp"));

        second.States.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_before_any_snapshot_is_dropped_with_a_warning_that_says_what_the_adapter_has_to_do()
    {
        await sink.OnDeviceStateAsync(session, State("lamp"));
        await sink.OnDeviceStateAsync(session, State("lamp"));

        first.States.Should().BeEmpty();
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("An adapter sends its snapshot first in every session");
    }

    [Fact]
    public async Task The_refusal_of_another_incarnation_is_noted_once_for_the_session_and_is_no_error()
    {
        await sink.OnSnapshotAsync(session, Snapshot());
        first.Ended = true;

        await sink.OnDeviceStateAsync(session, State("lamp"));
        await sink.OnDeviceStateAsync(session, State("lamp"));

        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Information);
    }

    [Fact]
    public async Task Discoveries_go_to_the_incarnation_that_runs()
    {
        await sink.OnSnapshotAsync(session, Snapshot());
        first.Ended = true;
        Runs(second);

        await sink.OnDiscoveredDeviceAsync(Workload, new DiscoveredDeviceMessage("lamp", "acme"));

        second.Devices.Should().Equal("lamp");
    }

    [Fact]
    public async Task Private_data_frames_go_to_the_incarnation_that_runs()
    {
        var frames = Substitute.For<IAdapterDataFrameIngestor>();
        await sink.OnSnapshotAsync(session, Snapshot());
        first.Ended = true;
        Runs(second);
        router.ResolveDataFrameIngestor(Plugin).Returns(frames);

        await sink.OnDataAsync(Workload, new SessionEnvelope("m1", SessionFrameType.Data, JsonElement.Parse("{}"), "acme.button"));

        await frames.Received(1).IngestAdapterDataFrameAsync("acme.button", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static DeviceStateMessage State(string device) => new(device, new Dictionary<string, object> { ["on"] = true });

    private static SnapshotPayloadEnvelope Snapshot(params string[] devices) =>
        new([.. devices.Select(device => new DiscoveredDeviceMessage(device, "acme"))], [.. devices.Select(State)]);

    private void Resolves(bool resolved) =>
        resolver.ResolveTargetAsync(Workload, Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadIngestionTarget?>(
            resolved ? new WorkloadIngestionTarget(Substitute.For<IDeviceEventSink>(), Plugin, "acme/adapter", "adapter") : (WorkloadIngestionTarget?)null));

    private void Runs(Incarnation incarnation)
    {
        router.IsInstanceLoaded(Plugin).Returns(true);
        router.ResolveIngestor(Plugin).Returns(incarnation);
    }

    private sealed class Incarnation : IAdapterTelemetryIngestor
    {
        public bool Ended { get; set; }

        public List<string> Devices { get; } = [];

        public List<string> States { get; } = [];

        public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
        {
            Devices.Add(message.ExternalId);
            return Task.CompletedTask;
        }

        public Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
        {
            if (Ended)
            {
                throw new PooledPluginCallException(PluginCallCodes.InstanceRestarted, "Another incarnation runs.");
            }

            States.Add(message.ExternalId);
            return Task.CompletedTask;
        }
    }
}
