using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session;

public class SessionEnvelopeTests
{
    [Fact]
    public void FrameTypes_SerializeAsCamelCaseStrings_OnTheWire()
    {
        var env = SessionProtocol.CreateHeartbeat();
        var json = SessionProtocol.Serialize(env);

        json.Should().Contain("\"type\":\"heartbeat\"");
        json.Should().NotContain("\"type\":1");
        json.Should().Contain("\"messageId\":");
    }

    [Fact]
    public void MessageId_IsAGuidString_GeneratedPerFrame()
    {
        var a = SessionProtocol.CreateHeartbeat();
        var b = SessionProtocol.CreateHeartbeat();

        a.MessageId.Should().NotBe(b.MessageId);
        Guid.TryParse(a.MessageId, out _).Should().BeTrue();
        Guid.TryParse(b.MessageId, out _).Should().BeTrue();
    }

    [Fact]
    public void HelloFrame_RoundTrips_WithProtocolRangeAndSpecHashEcho()
    {
        var hello = new HelloFrame(
            InstanceId: "inst-42",
            AppVersion: "2.1.2",
            SpecHash: "sha256:abcdef",
            Protocol: new ProtocolRange("1", "1"),
            ApiSchema: "canonical-v3");

        var json = SessionProtocol.Serialize(SessionProtocol.CreateHello(hello));

        var parsed = SessionProtocol.Parse(json);
        parsed.IsSuccess.Should().BeTrue();
        parsed.Envelope!.Type.Should().Be(SessionFrameType.Hello);

        var read = SessionProtocol.TryReadPayload<HelloFrame>(parsed.Envelope!);
        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().BeEquivalentTo(hello);
        read.Payload!.SpecHash.Should().Be("sha256:abcdef");
        read.Payload.Protocol.Version.Should().Be("1");
        read.Payload.Protocol.MinSupported.Should().Be("1");
    }

    [Fact]
    public void HelloAckFrame_RoundTrips_CarryingNegotiatedProtocol()
    {
        var ack = new HelloAckFrame(
            Protocol: new ProtocolRange("1", "1"),
            HeartbeatSeconds: 30,
            SessionId: "sess-abc");

        var json = SessionProtocol.Serialize(SessionProtocol.CreateHelloAck(ack));
        var parsed = SessionProtocol.Parse(json);

        parsed.Envelope!.Type.Should().Be(SessionFrameType.HelloAck);
        var read = SessionProtocol.TryReadPayload<HelloAckFrame>(parsed.Envelope!);
        read.Payload.Should().BeEquivalentTo(ack);
    }

    [Fact]
    public void DataFrame_CarryingDeviceStateMessage_RoundTripsPayloadIntact()
    {
        var state = new DeviceStateMessage(
            ExternalId: "zwave-0x1234",
            Telemetry: new Dictionary<string, object>
            {
                ["power"] = "ON",
                ["brightness"] = 200
            },
            SignalQuality: 87,
            Timestamp: DateTimeOffset.Parse("2026-07-05T12:00:00Z"),
            SequenceNumber: 9);

        var json = SessionProtocol.Serialize(SessionProtocol.CreateData(state));
        var parsed = SessionProtocol.Parse(json);

        parsed.Envelope!.Type.Should().Be(SessionFrameType.Data);
        var read = SessionProtocol.TryReadPayload<DeviceStateMessage>(parsed.Envelope!);
        read.IsSuccess.Should().BeTrue();
        read.Payload!.ExternalId.Should().Be("zwave-0x1234");
        read.Payload.SignalQuality.Should().Be(87);
        read.Payload.SequenceNumber.Should().Be(9);
        read.Payload.Telemetry.Should().ContainKey("power");
    }

    [Fact]
    public void DataFrame_CarryingDiscoveredDeviceMessage_RoundTrips()
    {
        var disc = new DiscoveredDeviceMessage(
            ExternalId: "bt-aa:bb",
            Vendor: "Acme",
            Model: "Sensor9000",
            FriendlyName: "Hallway",
            Capabilities: new[] { "temperature", "humidity" });

        var json = SessionProtocol.Serialize(SessionProtocol.CreateData(disc));
        var parsed = SessionProtocol.Parse(json);
        var read = SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(parsed.Envelope!);

        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().BeEquivalentTo(disc);
    }

    [Fact]
    public void DataFrame_CarryingDeviceStateMessage_IsTaggedWithStateDataKind_OnTheWire()
    {
        var state = new DeviceStateMessage("ext-1", new Dictionary<string, object> { ["on"] = true });
        var env = SessionProtocol.CreateData(state);

        env.DataKind.Should().Be(SessionDataKinds.State);
        var json = SessionProtocol.Serialize(env);
        json.Should().Contain("\"dataKind\":\"state\"");

        var parsed = SessionProtocol.Parse(json);
        parsed.Envelope!.Type.Should().Be(SessionFrameType.Data);
        parsed.Envelope.DataKind.Should().Be(SessionDataKinds.State);
    }

    [Fact]
    public void DataFrame_CarryingDiscoveredDeviceMessage_IsTaggedWithDiscoveredDataKind()
    {
        var disc = new DiscoveredDeviceMessage("ext-2", Vendor: "acme");
        var env = SessionProtocol.CreateData(disc);

        env.DataKind.Should().Be(SessionDataKinds.Discovered);
        var parsed = SessionProtocol.Parse(SessionProtocol.Serialize(env));
        parsed.Envelope!.DataKind.Should().Be(SessionDataKinds.Discovered);
    }

    [Fact]
    public void DataFrame_CarryingAdapterHealthMessage_IsTaggedWithHealthDataKind()
    {
        var health = new AdapterHealthMessage("echo", "adapter-1", AdapterStatus.Online, "1", ["echo"]);
        var env = SessionProtocol.CreateData(health);

        env.DataKind.Should().Be(SessionDataKinds.Health);
        var parsed = SessionProtocol.Parse(SessionProtocol.Serialize(env));
        parsed.Envelope!.DataKind.Should().Be(SessionDataKinds.Health);
    }

    [Fact]
    public void DataKind_SerializesAsCamelCaseString_NotAnOrdinal()
    {
        var env = SessionProtocol.CreateData(new DiscoveredDeviceMessage("e", "v"));
        var json = SessionProtocol.Serialize(env);

        json.Should().Contain("\"dataKind\":\"discovered\"");
        json.Should().NotContain("\"dataKind\":1");
    }

    [Fact]
    public void NonDataFrames_DoNotCarryADataKind_OnTheWire()
    {
        var env = SessionProtocol.CreateCommand(new AdapterCommand("k", Guid.NewGuid()));
        env.DataKind.Should().BeNull();
        SessionProtocol.Serialize(env).Should().NotContain("dataKind");

        var heartbeat = SessionProtocol.CreateHeartbeat();
        heartbeat.DataKind.Should().BeNull();
        SessionProtocol.Serialize(heartbeat).Should().NotContain("dataKind");
    }

    [Fact]
    public void Parse_DataFrame_WithNoDataKind_YieldsNullDataKind()
    {
        const string json =
            """{"messageId":"11111111-1111-1111-1111-111111111111","type":"data","payload":{"externalId":"e","telemetry":{"on":true}}}""";

        var result = SessionProtocol.Parse(json);
        result.IsSuccess.Should().BeTrue();
        result.Envelope!.Type.Should().Be(SessionFrameType.Data);
        result.Envelope.DataKind.Should().BeNull();
    }

    [Fact]
    public void Parse_DataFrame_WithDownstreamDataKindString_RetainsItVerbatim_NeverThrows()
    {
        const string json =
            """{"messageId":"11111111-1111-1111-1111-111111111111","type":"data","dataKind":"matterThreadStatus","payload":{"externalId":"e","telemetry":{"on":true}}}""";

        var act = () => SessionProtocol.Parse(json);
        act.Should().NotThrow();

        var result = SessionProtocol.Parse(json);
        result.IsSuccess.Should().BeTrue();
        result.Envelope!.DataKind.Should().Be("matterThreadStatus");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    public void Parse_NumericDataKindString_IsRejected_AlwaysAName(string numericKind)
    {
        var json =
            "{\"messageId\":\"11111111-1111-1111-1111-111111111111\",\"type\":\"data\",\"dataKind\":\"" + numericKind +
            "\",\"payload\":{\"externalId\":\"e\",\"telemetry\":{\"on\":true}}}";

        var result = SessionProtocol.Parse(json);
        result.IsSuccess.Should().BeTrue();
        result.Envelope!.DataKind.Should().BeNull();
    }

    [Fact]
    public void CommandFrame_CarryingAdapterCommand_RoundTrips()
    {
        var cmd = new AdapterCommand(
            CommandKind: "set-state",
            CorrelationId: Guid.NewGuid(),
            PayloadJson: "{\"on\":true}");

        var json = SessionProtocol.Serialize(SessionProtocol.CreateCommand(cmd));
        var parsed = SessionProtocol.Parse(json);

        parsed.Envelope!.Type.Should().Be(SessionFrameType.Command);
        var read = SessionProtocol.TryReadPayload<AdapterCommand>(parsed.Envelope!);
        read.Payload.Should().BeEquivalentTo(cmd);
    }

    [Fact]
    public void CommandResponseFrame_CarryingAdapterCommandResponse_RoundTrips()
    {
        var resp = new AdapterCommandResponse(
            CorrelationId: Guid.NewGuid(),
            Success: true,
            PayloadJson: "{\"ok\":1}",
            DurationMs: 12.5);

        var json = SessionProtocol.Serialize(SessionProtocol.CreateCommandResponse(resp));
        var parsed = SessionProtocol.Parse(json);

        parsed.Envelope!.Type.Should().Be(SessionFrameType.CommandResponse);
        var read = SessionProtocol.TryReadPayload<AdapterCommandResponse>(parsed.Envelope!);
        read.Payload.Should().BeEquivalentTo(resp);
    }

    [Fact]
    public void SnapshotFrame_CarriesDiscoveredDevicesAndTheirStates()
    {
        var snapshot = new SnapshotPayload(
            Devices: new[]
            {
                new DiscoveredDeviceMessage("d1", "Acme", FriendlyName: "One"),
                new DiscoveredDeviceMessage("d2", "Acme", FriendlyName: "Two")
            },
            States: new[]
            {
                new DeviceStateMessage("d1", new Dictionary<string, object> { ["on"] = true }),
                new DeviceStateMessage("d2", new Dictionary<string, object> { ["on"] = false })
            });

        var json = SessionProtocol.Serialize(SessionProtocol.CreateSnapshot(snapshot));
        var parsed = SessionProtocol.Parse(json);

        parsed.Envelope!.Type.Should().Be(SessionFrameType.Snapshot);
        var read = SessionProtocol.TryReadPayload<SnapshotPayload>(parsed.Envelope!);
        read.IsSuccess.Should().BeTrue();
        read.Payload!.Devices.Should().HaveCount(2);
        read.Payload.States.Should().HaveCount(2);
        read.Payload.Devices[0].ExternalId.Should().Be("d1");
        read.Payload.States[1].ExternalId.Should().Be("d2");
    }

    [Fact]
    public void AckFrame_RoundTrips_ReferencingTheAckedMessageId()
    {
        var acked = Guid.NewGuid().ToString();
        var env = SessionProtocol.CreateAck(acked);

        env.Type.Should().Be(SessionFrameType.Ack);
        var json = SessionProtocol.Serialize(env);
        var parsed = SessionProtocol.Parse(json);
        var read = SessionProtocol.TryReadPayload<AckFrame>(parsed.Envelope!);

        read.IsSuccess.Should().BeTrue();
        read.Payload!.AckedMessageId.Should().Be(acked);
    }

    [Fact]
    public void ReauthFrame_RoundTrips_SoServerCanAskForCredentialsWithoutDroppingTheSocket()
    {
        var env = SessionProtocol.CreateReauth(new ReauthFrame(Reason: "token-near-expiry"));

        env.Type.Should().Be(SessionFrameType.Reauth);
        var json = SessionProtocol.Serialize(env);
        var parsed = SessionProtocol.Parse(json);
        var read = SessionProtocol.TryReadPayload<ReauthFrame>(parsed.Envelope!);

        read.Payload!.Reason.Should().Be("token-near-expiry");
    }

    [Fact]
    public void CloseFrame_RoundTrips_WithOptionalReason()
    {
        var env = SessionProtocol.CreateClose(new CloseFrame(Reason: "shutting-down"));
        var json = SessionProtocol.Serialize(env);
        var parsed = SessionProtocol.Parse(json);
        var read = SessionProtocol.TryReadPayload<CloseFrame>(parsed.Envelope!);

        read.Payload!.Reason.Should().Be("shutting-down");
    }

    [Fact]
    public void Parse_UnknownFrameType_ReturnsDefinedError_NeverThrows()
    {
        const string json = """{"messageId":"11111111-1111-1111-1111-111111111111","type":"quantumTeleport","payload":{}}""";

        var act = () => SessionProtocol.Parse(json);
        act.Should().NotThrow();

        var result = SessionProtocol.Parse(json);
        result.IsSuccess.Should().BeFalse();
        result.Envelope.Should().BeNull();
        result.Error.Should().Be(SessionParseError.UnknownFrameType);
    }

    [Theory]
    [InlineData("7")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("10")]
    public void Parse_NumericFrameTypeString_IsRejected_ParsedByNameOnly(string numericType)
    {
        var json = "{\"messageId\":\"11111111-1111-1111-1111-111111111111\",\"type\":\"" + numericType + "\",\"payload\":{}}";

        var act = () => SessionProtocol.Parse(json);
        act.Should().NotThrow();

        var result = SessionProtocol.Parse(json);
        result.IsSuccess.Should().BeFalse();
        result.Envelope.Should().BeNull();
        result.Error.Should().Be(SessionParseError.UnknownFrameType);
    }

    [Fact]
    public void Parse_MalformedJson_ReturnsDefinedError_NeverThrows()
    {
        const string json = "{ this is not json ";

        var act = () => SessionProtocol.Parse(json);
        act.Should().NotThrow();

        var result = SessionProtocol.Parse(json);
        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Be(SessionParseError.MalformedJson);
    }

    [Fact]
    public void Parse_MissingMessageId_ReturnsDefinedError()
    {
        const string json = """{"type":"heartbeat"}""";

        var result = SessionProtocol.Parse(json);
        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Be(SessionParseError.MissingMessageId);
    }

    [Fact]
    public void TryReadPayload_WrongPayloadTypeForFrame_ReturnsDefinedError_NeverThrows()
    {
        var hello = new HelloFrame("i", "v", "h", new ProtocolRange("1", "1"), null);
        var env = SessionProtocol.CreateHello(hello);

        var act = () => SessionProtocol.TryReadPayload<DeviceStateMessage>(env);
        act.Should().NotThrow();

        var read = SessionProtocol.TryReadPayload<DeviceStateMessage>(env);
        read.IsSuccess.Should().BeFalse();
        read.Error.Should().Be(SessionParseError.PayloadTypeMismatch);
    }

    [Fact]
    public void TryReadPayload_HeartbeatHasNoPayload_ReadingAsAnythingIsAnEmptyPayloadError()
    {
        var env = SessionProtocol.CreateHeartbeat();

        var read = SessionProtocol.TryReadPayload<HelloFrame>(env);
        read.IsSuccess.Should().BeFalse();
        read.Error.Should().Be(SessionParseError.PayloadTypeMismatch);
    }

    [Fact]
    public void FullEnvelopeRoundTrip_PreservesMessageId()
    {
        var hello = new HelloFrame("inst", "1.0", "hash", new ProtocolRange("1", "1"), "schema");
        var env = SessionProtocol.CreateHello(hello);
        var originalId = env.MessageId;

        var json = SessionProtocol.Serialize(env);
        var parsed = SessionProtocol.Parse(json);

        parsed.Envelope!.MessageId.Should().Be(originalId);
    }
}
