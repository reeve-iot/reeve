using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using MQTTnet;
using Reeve.Adapters.Protocol;
using Reeve.Contracts.Devices.Canonical;
using Reeve.MatterBridge.Protocol;
using Xunit;

namespace Reeve.MatterBridge.Protocol.Tests;

public class ProtocolParityTests
{
    private static bool IsRecord(Type type) =>
        type.GetMethod("<Clone>$", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic) is not null;

    private static JsonNode ToWire<T>(T payload)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic("t")
            .WithAdapterPayload(payload)
            .Build();

        var json = message.ConvertPayloadToString();
        return JsonNode.Parse(json!)!;
    }

    private static T FromWire<T>(JsonNode wire)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic("t")
            .WithPayload(wire.ToJsonString())
            .Build();

        var envelope = message.ToAdapterEnvelope<T>();
        envelope.Should().NotBeNull("the fixture entry must deserialise into {0}", typeof(T).Name);
        return envelope!.Payload;
    }

    private static JsonNode AssertRoundTrips<T>(string fixtureKey)
    {
        var golden = GoldenFixture.Entry(fixtureKey);

        var record = FromWire<T>(golden);
        var reSerialised = ToWire(record);

        GoldenFixture.DeepEquals(reSerialised, golden).Should().BeTrue(
            "record {0} must re-serialise to the golden fixture entry '{1}'.\n  golden:    {2}\n  reSerial.: {3}",
            typeof(T).Name, fixtureKey, golden.ToJsonString(), reSerialised.ToJsonString());

        var generated = MatterBridgeJsonContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>;
        generated.Should().NotBeNull("the generated context must list {0}", typeof(T).Name);
        var viaContext = JsonSerializer.SerializeToNode(JsonSerializer.Deserialize(golden.ToJsonString(), generated!), generated!);
        GoldenFixture.DeepEquals(viaContext!, golden).Should().BeTrue(
            "record {0} must round-trip '{1}' through the generated context.\n  golden:    {2}\n  generated: {3}",
            typeof(T).Name, fixtureKey, golden.ToJsonString(), viaContext!.ToJsonString());

        return reSerialised;
    }

    [Fact]
    public void ExposeDevice_full_round_trips() =>
        AssertRoundTrips<MatterBridgeExposeDevice>("MatterBridgeExposeDevice");

    [Fact]
    public void ExposeDevice_minimal_round_trips() =>
        AssertRoundTrips<MatterBridgeExposeDevice>("MatterBridgeExposeDeviceMinimal");

    [Fact]
    public void ExposeDevice_with_a_TokenSet_capability_round_trips() =>
        AssertRoundTrips<MatterBridgeExposeDevice>("MatterBridgeExposeDeviceVacuum");

    [Fact]
    public void ExposeDevice_with_an_on_off_kind_round_trips() =>
        AssertRoundTrips<MatterBridgeExposeDevice>("MatterBridgeExposeDeviceSwitch");

    [Fact]
    public void ExposeSnapshot_round_trips() =>
        AssertRoundTrips<MatterBridgeExposeSnapshot>("MatterBridgeExposeSnapshot");

    [Fact]
    public void ExposeRemove_round_trips() =>
        AssertRoundTrips<MatterBridgeExposeRemove>("MatterBridgeExposeRemove");

    [Fact]
    public void StateMessage_full_round_trips() =>
        AssertRoundTrips<MatterBridgeStateMessage>("MatterBridgeStateMessage");

    [Fact]
    public void StateMessage_minimal_round_trips() =>
        AssertRoundTrips<MatterBridgeStateMessage>("MatterBridgeStateMessageMinimal");

    [Fact]
    public void CanonicalCommand_round_trips() =>
        AssertRoundTrips<MatterBridgeCanonicalCommand>("MatterBridgeCanonicalCommand");

    [Fact]
    public void CanonicalCommand_carrying_a_TokenSet_round_trips() =>
        AssertRoundTrips<MatterBridgeCanonicalCommand>("MatterBridgeCanonicalCommandVacuum");

    [Fact]
    public void SceneActivate_round_trips() =>
        AssertRoundTrips<MatterBridgeSceneActivate>("MatterBridgeSceneActivate");

    [Fact]
    public void SnapshotRequest_round_trips() =>
        AssertRoundTrips<MatterBridgeSnapshotRequest>("MatterBridgeSnapshotRequest");

    [Fact]
    public void SnapshotResponse_success_round_trips() =>
        AssertRoundTrips<MatterBridgeSnapshotResponse>("MatterBridgeSnapshotResponse");

    [Fact]
    public void SnapshotResponse_failure_round_trips() =>
        AssertRoundTrips<MatterBridgeSnapshotResponse>("MatterBridgeSnapshotResponseFailure");

    [Fact]
    public void CommandResponse_success_round_trips() =>
        AssertRoundTrips<MatterBridgeCommandResponse>("MatterBridgeCommandResponse");

    [Fact]
    public void CommandResponse_failure_round_trips() =>
        AssertRoundTrips<MatterBridgeCommandResponse>("MatterBridgeCommandResponseFailure");

    [Fact]
    public void CommissioningState_open_round_trips() =>
        AssertRoundTrips<MatterBridgeCommissioningState>("MatterBridgeCommissioningState");

    [Fact]
    public void CommissioningState_closed_round_trips() =>
        AssertRoundTrips<MatterBridgeCommissioningState>("MatterBridgeCommissioningStateClosed");

    [Fact]
    public void FabricDescriptor_labelled_round_trips() =>
        AssertRoundTrips<MatterBridgeFabricDescriptor>("MatterBridgeFabricDescriptor");

    [Fact]
    public void FabricDescriptor_unlabelled_round_trips() =>
        AssertRoundTrips<MatterBridgeFabricDescriptor>("MatterBridgeFabricDescriptorUnlabelled");

    [Fact]
    public void FabricList_round_trips() =>
        AssertRoundTrips<MatterBridgeFabricList>("MatterBridgeFabricList");

    [Fact]
    public void FabricEvent_round_trips() =>
        AssertRoundTrips<MatterBridgeFabricEvent>("MatterBridgeFabricEvent");

    [Fact]
    public void CommissioningRequest_removeFabric_round_trips() =>
        AssertRoundTrips<MatterBridgeCommissioningRequest>("MatterBridgeCommissioningRequest");

    [Fact]
    public void CommissioningRequest_openWindow_round_trips() =>
        AssertRoundTrips<MatterBridgeCommissioningRequest>("MatterBridgeCommissioningRequestOpenWindow");

    [Fact]
    public void Wire_enums_serialise_as_member_name_strings()
    {
        var device = FromWire<MatterBridgeExposeDevice>(GoldenFixture.Entry("MatterBridgeExposeDevice"));
        var wire = ToWire(device).AsObject();

        wire["deviceType"]!.GetValue<string>().Should().Be("Light");
        wire["availabilityDescriptor"]!["deviceType"]!.GetValue<string>().Should().Be("Light");

        var firstCapKind = wire["availabilityDescriptor"]!["capabilities"]!.AsArray()[0]!["kind"]!;
        firstCapKind.GetValue<string>().Should().Be("Toggle");

        var brightnessKind = wire["canonicalState"]!["light.brightness"]!["kind"]!;
        brightnessKind.GetValue<string>().Should().Be("Number");

        wire["unmappedProperties"]!.AsArray()[0]!["valueType"]!.GetValue<string>().Should().Be("Number");
    }

    [Fact]
    public void Command_request_deviceType_and_kind_are_strings()
    {
        var command = FromWire<MatterBridgeCanonicalCommand>(
            GoldenFixture.Entry("MatterBridgeCanonicalCommand"));
        var wire = ToWire(command).AsObject();

        wire["request"]!["deviceType"]!.GetValue<string>().Should().Be("Light");
        wire["request"]!["values"]!.AsArray()[0]!["kind"]!.GetValue<string>().Should().Be("Toggle");
        wire["request"]!["values"]!.AsArray()[1]!["kind"]!.GetValue<string>().Should().Be("Number");
    }

    [Fact]
    public void ColorModel_serialises_as_numeric_ordinal()
    {
        var device = FromWire<MatterBridgeExposeDevice>(GoldenFixture.Entry("MatterBridgeExposeDevice"));
        var wire = ToWire(device).AsObject();

        var colorModel = wire["canonicalState"]!["light.color"]!["color"]!["model"]!;
        colorModel.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public void Null_optional_fields_are_omitted_from_the_wire()
    {
        var device = FromWire<MatterBridgeExposeDevice>(
            GoldenFixture.Entry("MatterBridgeExposeDeviceMinimal"));
        var wire = ToWire(device).AsObject();

        wire.ContainsKey("canonicalState").Should().BeFalse();
        wire.ContainsKey("unmappedProperties").Should().BeFalse();
        wire.ContainsKey("roomName").Should().BeFalse();

        var closed = FromWire<MatterBridgeCommissioningState>(
            GoldenFixture.Entry("MatterBridgeCommissioningStateClosed"));
        var closedWire = ToWire(closed).AsObject();
        closedWire.ContainsKey("qrCodePayload").Should().BeFalse();
        closedWire.ContainsKey("manualPairingCode").Should().BeFalse();
        closedWire.ContainsKey("windowKind").Should().BeFalse();
        closedWire.ContainsKey("windowExpiresAtUtc").Should().BeFalse();
    }

    [Fact]
    public void Null_canonicalState_value_is_preserved_as_explicit_null()
    {
        var state = FromWire<MatterBridgeStateMessage>(GoldenFixture.Entry("MatterBridgeStateMessage"));
        state.CanonicalState.Should().ContainKey("lock.doorState");
        state.CanonicalState["lock.doorState"].Should().BeNull();

        var wire = ToWire(state).AsObject();
        wire["canonicalState"]!.AsObject().ContainsKey("lock.doorState").Should().BeTrue();
        wire["canonicalState"]!["lock.doorState"].Should().BeNull();
    }

    [Fact]
    public void Every_record_has_a_golden_entry()
    {
        var recordTypeNames = typeof(MatterBridgeTopics).Assembly
            .GetExportedTypes()
            .Where(t => t.IsClass && t.Name.StartsWith("MatterBridge", StringComparison.Ordinal) && IsRecord(t))
            .Select(t => t.Name)
            .ToList();

        recordTypeNames.Should().NotBeEmpty();

        var fixtureKeys = GoldenFixture.Root
            .Select(kv => kv.Key)
            .Where(k => !k.StartsWith('_'))
            .ToList();

        foreach (var name in recordTypeNames)
        {
            fixtureKeys.Should().Contain(
                name, "record {0} must have a golden fixture entry of the same name", name);
        }
    }
}
