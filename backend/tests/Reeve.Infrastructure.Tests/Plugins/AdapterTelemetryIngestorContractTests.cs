using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class AdapterTelemetryIngestorContractTests
{
    private sealed class CapturingIngestor : IAdapterTelemetryIngestor
    {
        public DiscoveredDeviceMessage? LastDiscovered { get; private set; }
        public DeviceStateMessage? LastState { get; private set; }
        public CancellationToken LastToken { get; private set; }

        public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
        {
            LastDiscovered = message;
            LastToken = cancellationToken;
            return Task.CompletedTask;
        }

        public Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
        {
            LastState = message;
            LastToken = cancellationToken;
            return Task.CompletedTask;
        }
    }

    private sealed class NonImplementingPlugin
    {
    }

    [Fact]
    public async Task IngestDiscoveredDeviceAsync_ReceivesExactMessageInstance()
    {
        var ingestor = new CapturingIngestor();
        var message = new DiscoveredDeviceMessage(
            ExternalId: "0x00158d0001abcdef",
            Vendor: "zigbee2mqtt",
            ProductId: "TS0601",
            Model: "TuYa Radiator",
            FriendlyName: "Living Room TRV",
            Capabilities: new[] { "climate" });

        await ((IAdapterTelemetryIngestor)ingestor).IngestDiscoveredDeviceAsync(message, CancellationToken.None);

        ingestor.LastDiscovered.Should().BeSameAs(message, "the SDK hands the plugin the exact typed frame, not a copy");
    }

    [Fact]
    public async Task IngestDeviceStateAsync_ReceivesExactMessageInstance()
    {
        var ingestor = new CapturingIngestor();
        var message = new DeviceStateMessage(
            ExternalId: "0x00158d0001abcdef",
            Telemetry: new Dictionary<string, object> { ["temperature"] = 21.5 });

        await ((IAdapterTelemetryIngestor)ingestor).IngestDeviceStateAsync(message, CancellationToken.None);

        ingestor.LastState.Should().BeSameAs(message);
    }

    [Fact]
    public async Task IngestDeviceStateAsync_PassesTelemetryDictionaryThroughUnmodified()
    {
        var ingestor = new CapturingIngestor();
        var telemetry = new Dictionary<string, object>
        {
            ["__adapterPubKey"] = "BASE64-PUBKEY==",
            ["__sourceReplica"] = "reeve-0",
            ["battery"] = 87,
        };
        var message = new DeviceStateMessage(ExternalId: "sensor-1", Telemetry: telemetry);

        await ((IAdapterTelemetryIngestor)ingestor).IngestDeviceStateAsync(message, CancellationToken.None);

        var received = ingestor.LastState!.Telemetry;
        received.Should().BeSameAs(telemetry, "the SDK boundary passes the dictionary through, it does not copy or sanitize it");
        received.Should().ContainKey("__adapterPubKey");
        received["__adapterPubKey"].Should().Be("BASE64-PUBKEY==");
        received.Should().ContainKey("__sourceReplica");
        received["__sourceReplica"].Should().Be("reeve-0");
        received.Should().ContainKey("battery");
        received.Should().HaveCount(3);
    }

    [Fact]
    public async Task IngestDiscoveredDeviceAsync_PassesMetadataDictionaryThroughUnmodified()
    {
        var ingestor = new CapturingIngestor();
        var metadata = new Dictionary<string, object>
        {
            ["__adapterPubKey"] = "BASE64-PUBKEY==",
            ["__ieeeAddr"] = "0x00158d0001abcdef",
            ["manufacturer"] = "TuYa",
        };
        var message = new DiscoveredDeviceMessage(
            ExternalId: "0x00158d0001abcdef",
            Vendor: "zigbee2mqtt",
            Metadata: metadata);

        await ((IAdapterTelemetryIngestor)ingestor).IngestDiscoveredDeviceAsync(message, CancellationToken.None);

        var received = ingestor.LastDiscovered!.Metadata!;
        received.Should().BeSameAs(metadata, "the SDK boundary passes Metadata through, it does not copy or sanitize it");
        received.Should().ContainKey("__adapterPubKey");
        received["__adapterPubKey"].Should().Be("BASE64-PUBKEY==");
        received.Should().ContainKey("__ieeeAddr");
        received["__ieeeAddr"].Should().Be("0x00158d0001abcdef");
        received.Should().HaveCount(3);
    }

    [Fact]
    public void CapabilityDetection_ImplementerIsDetected_NonImplementerIsNot()
    {
        object implementer = new CapturingIngestor();
        object nonImplementer = new NonImplementingPlugin();

        (implementer is IAdapterTelemetryIngestor).Should().BeTrue();
        (nonImplementer is IAdapterTelemetryIngestor).Should().BeFalse(
            "the interface is optional/additive; non-implementers keep the generic fallback");
    }
}
