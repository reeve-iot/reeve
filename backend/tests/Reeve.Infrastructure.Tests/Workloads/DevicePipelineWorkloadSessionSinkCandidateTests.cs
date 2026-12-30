using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class DevicePipelineWorkloadSessionSinkCandidateTests
{
    private static readonly Guid WorkloadInstance = new("22222222-2222-2222-2222-222222222222");

    private static (DevicePipelineWorkloadSessionSink Sink, IDeviceEventSink Pipeline, IWorkloadDiscoveryCandidateSink Candidates)
        Build(bool resolves = true)
    {
        var pipeline = Substitute.For<IDeviceEventSink>();
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IDeviceEventSink?>(resolves ? pipeline : null));
        var candidates = Substitute.For<IWorkloadDiscoveryCandidateSink>();
        candidates.TryEnqueue(Arg.Any<DiscoveryCandidateEnvelope>()).Returns(true);

        var sink = new DevicePipelineWorkloadSessionSink(resolver, candidates, NullLogger<DevicePipelineWorkloadSessionSink>.Instance, new NoPluginDataFrameRouter(), TimeProvider.System, new InProcessWorkloadCommandAwaiter());
        return (sink, pipeline, candidates);
    }

    [Fact]
    public async Task A_ble_candidate_is_routed_to_the_discovery_pipeline_not_the_device_store()
    {
        var (sink, pipeline, candidates) = Build();
        var discovered = new DiscoveredDeviceMessage(
            ExternalId: "AA:BB:CC:DD:EE:FF",
            Vendor: "bt",
            FriendlyName: "Some Sensor",
            Capabilities: new[] { "ble-candidate" });

        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, discovered);

        candidates.Received(1).TryEnqueue(Arg.Is<DiscoveryCandidateEnvelope>(
            e => e.Type == "ble" && e.Identifier == "AA:BB:CC:DD:EE:FF"));
        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
    }

    [Fact]
    public async Task A_candidate_does_not_even_resolve_the_device_owner()
    {
        var pipeline = Substitute.For<IDeviceEventSink>();
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        var candidates = Substitute.For<IWorkloadDiscoveryCandidateSink>();
        candidates.TryEnqueue(Arg.Any<DiscoveryCandidateEnvelope>()).Returns(true);
        var sink = new DevicePipelineWorkloadSessionSink(resolver, candidates, NullLogger<DevicePipelineWorkloadSessionSink>.Instance, new NoPluginDataFrameRouter(), TimeProvider.System, new InProcessWorkloadCommandAwaiter());

        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, new DiscoveredDeviceMessage(
            "AA:BB:CC:DD:EE:FF", "bt", Capabilities: new[] { "ble-candidate" }));

        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default, default);
        candidates.Received(1).TryEnqueue(Arg.Any<DiscoveryCandidateEnvelope>());
    }

    [Fact]
    public async Task A_normal_discovery_still_materializes_a_device()
    {
        var (sink, pipeline, candidates) = Build();
        var discovered = new DiscoveredDeviceMessage("dev-2", "acme", FriendlyName: "Kitchen Sensor");

        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, discovered);

        await pipeline.Received(1).DeviceDiscoveredAsync(
            Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "dev-2" && d.FriendlyName == "Kitchen Sensor"),
            Arg.Any<CancellationToken>());
        candidates.DidNotReceiveWithAnyArgs().TryEnqueue(default!);
    }

    [Fact]
    public async Task Candidate_preserves_ble_metadata_rssi_name_mfg_data_and_service_uuids()
    {
        var (sink, _, candidates) = Build();
        var metadata = new Dictionary<string, object>
        {
            ["rssi"] = -67,
            ["name"] = "Flower care",
            ["manufacturerData"] = "AABBCC",
            ["serviceUUIDs"] = new[] { "0000fe95-0000-1000-8000-00805f9b34fb" },
        };
        var discovered = new DiscoveredDeviceMessage(
            "AA:BB:CC:DD:EE:FF", "bt", Capabilities: new[] { "ble-candidate" }, Metadata: metadata);

        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, discovered);

        candidates.Received(1).TryEnqueue(Arg.Is<DiscoveryCandidateEnvelope>(e =>
            e.Metadata.ContainsKey("rssi") &&
            e.Metadata.ContainsKey("name") &&
            e.Metadata.ContainsKey("manufacturerData") &&
            e.Metadata.ContainsKey("serviceUUIDs")));
    }

    [Fact]
    public async Task Candidate_type_is_derived_from_the_marker_prefix()
    {
        var (sink, _, candidates) = Build();
        var discovered = new DiscoveredDeviceMessage(
            "vendor:prod:serial", "someadapter", Capabilities: new[] { "usb-candidate" });

        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, discovered);

        candidates.Received(1).TryEnqueue(Arg.Is<DiscoveryCandidateEnvelope>(e => e.Type == "usb"));
    }

    [Fact]
    public async Task Snapshot_candidates_route_to_discovery_and_normal_devices_still_materialize()
    {
        var (sink, pipeline, candidates) = Build();
        var snapshot = new SnapshotPayloadEnvelope(
            Devices: new[]
            {
                new DiscoveredDeviceMessage("AA:BB:CC:DD:EE:01", "bt", Capabilities: new[] { "ble-candidate" }),
                new DiscoveredDeviceMessage("real-dev", "acme", FriendlyName: "Real"),
            },
            States: Array.Empty<DeviceStateMessage>());

        await sink.OnSnapshotAsync(new AdapterSessionStates(WorkloadInstance), snapshot);

        candidates.Received(1).TryEnqueue(Arg.Is<DiscoveryCandidateEnvelope>(e => e.Identifier == "AA:BB:CC:DD:EE:01"));
        await pipeline.Received(1).DeviceDiscoveredAsync(
            Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "real-dev"), Arg.Any<CancellationToken>());
        await pipeline.DidNotReceive().DeviceDiscoveredAsync(
            Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == "AA:BB:CC:DD:EE:01"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Empty_or_whitespace_marker_is_not_treated_as_a_candidate()
    {
        var (sink, pipeline, candidates) = Build();
        var discovered = new DiscoveredDeviceMessage("dev-x", "acme", Capabilities: new[] { "-candidate" });

        await sink.OnDiscoveredDeviceAsync(WorkloadInstance, discovered);

        candidates.DidNotReceiveWithAnyArgs().TryEnqueue(default!);
        await pipeline.Received(1).DeviceDiscoveredAsync(Arg.Any<DiscoveredUnknownDevice>(), Arg.Any<CancellationToken>());
    }
}
