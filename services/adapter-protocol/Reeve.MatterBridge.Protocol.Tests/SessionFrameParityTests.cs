using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.MatterBridge.Protocol;
using Xunit;

namespace Reeve.MatterBridge.Protocol.Tests;

public class SessionFrameParityTests
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static T FromGolden<T>(string fixtureKey)
    {
        var golden = GoldenFixture.Entry(fixtureKey);
        return golden.Deserialize<T>(Json)!;
    }

    private static SessionEnvelope Wire(SessionEnvelope env)
    {
        var result = SessionProtocol.Parse(SessionProtocol.Serialize(env));
        result.IsSuccess.Should().BeTrue("a well-formed Matter-bridge frame must parse");
        return result.Envelope!;
    }

    [Fact]
    public void CanonicalCommand_ridesDataFrame_taggedMatterBridgeCanonicalCommand_andRoundTrips()
    {
        var command = FromGolden<MatterBridgeCanonicalCommand>("MatterBridgeCanonicalCommand");
        var env = MatterBridgeSessionFrames.CreateCanonicalCommandData(command);

        env.Type.Should().Be(SessionFrameType.Data);
        env.DataKind.Should().Be("matterBridgeCanonicalCommand");
        SessionProtocol.Serialize(env).Should().Contain("\"dataKind\":\"matterBridgeCanonicalCommand\"");

        var read = MatterBridgeSessionFrames.TryReadCanonicalCommand(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().BeEquivalentTo(command);
    }

    [Fact]
    public void SceneActivate_ridesDataFrame_taggedMatterBridgeSceneActivate_andRoundTrips()
    {
        var scene = FromGolden<MatterBridgeSceneActivate>("MatterBridgeSceneActivate");
        var env = MatterBridgeSessionFrames.CreateSceneActivateData(scene);

        env.DataKind.Should().Be("matterBridgeSceneActivate");
        var read = MatterBridgeSessionFrames.TryReadSceneActivate(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().BeEquivalentTo(scene);
    }

    [Fact]
    public void SnapshotRequest_ridesDataFrame_taggedMatterBridgeSnapshotRequest_andRoundTrips()
    {
        var request = FromGolden<MatterBridgeSnapshotRequest>("MatterBridgeSnapshotRequest");
        var env = MatterBridgeSessionFrames.CreateSnapshotRequestData(request);

        env.DataKind.Should().Be("matterBridgeSnapshotRequest");
        var read = MatterBridgeSessionFrames.TryReadSnapshotRequest(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().BeEquivalentTo(request);
    }

    [Fact]
    public void SnapshotResponse_ridesCommandFrame_taggedMatterBridgeSnapshotResponse_andRoundTrips()
    {
        var response = FromGolden<MatterBridgeSnapshotResponse>("MatterBridgeSnapshotResponse");
        var correlationId = Guid.Parse(response.CorrelationId);
        var env = MatterBridgeSessionFrames.CreateSnapshotResponseCommand(response, correlationId);

        var read = MatterBridgeSessionFrames.TryReadSnapshotResponse(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().BeEquivalentTo(response);
    }

    [Fact]
    public void CommissioningState_ridesDataFrame_taggedMatterBridgeCommissioning_andRoundTrips()
    {
        var state = FromGolden<MatterBridgeCommissioningState>("MatterBridgeCommissioningState");
        var env = MatterBridgeSessionFrames.CreateCommissioningStateData(state);

        env.DataKind.Should().Be("matterBridgeCommissioning");
        var read = MatterBridgeSessionFrames.TryReadCommissioningState(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().BeEquivalentTo(state);
    }

    [Fact]
    public void FabricList_ridesDataFrame_taggedMatterBridgeFabricList_andRoundTrips()
    {
        var list = FromGolden<MatterBridgeFabricList>("MatterBridgeFabricList");
        var env = MatterBridgeSessionFrames.CreateFabricListData(list);

        env.DataKind.Should().Be("matterBridgeFabricList");
        var read = MatterBridgeSessionFrames.TryReadFabricList(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload!.Fabrics.Should().HaveCount(list.Fabrics.Count);
    }

    [Fact]
    public void FabricEvent_ridesDataFrame_taggedMatterBridgeFabricEvent_andRoundTrips()
    {
        var fabricEvent = FromGolden<MatterBridgeFabricEvent>("MatterBridgeFabricEvent");
        var env = MatterBridgeSessionFrames.CreateFabricEventData(fabricEvent);

        env.DataKind.Should().Be("matterBridgeFabricEvent");
        var read = MatterBridgeSessionFrames.TryReadFabricEvent(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().BeEquivalentTo(fabricEvent);
    }

    [Fact]
    public void ExposeSnapshot_ridesCommandFrame_taggedMatterBridgeExposeSnapshot_andRoundTrips()
    {
        var snapshot = FromGolden<MatterBridgeExposeSnapshot>("MatterBridgeExposeSnapshot");
        var env = MatterBridgeSessionFrames.CreateExposeSnapshotCommand(snapshot);

        env.Type.Should().Be(SessionFrameType.Command);
        env.DataKind.Should().BeNull("a COMMAND frame never carries a dataKind");

        var wired = Wire(env);
        SessionProtocol.TryReadPayload<AdapterCommand>(wired).Payload!.CommandKind
            .Should().Be("matterBridge.expose.snapshot");

        var read = MatterBridgeSessionFrames.TryReadExposeSnapshot(wired);
        read.IsSuccess.Should().BeTrue();
        read.Payload!.Revision.Should().Be(snapshot.Revision);
        read.Payload.Devices.Should().HaveCount(snapshot.Devices.Count);
    }

    [Fact]
    public void ExposeAdd_ridesCommandFrame_taggedMatterBridgeExposeAdd_andRoundTrips()
    {
        var device = FromGolden<MatterBridgeExposeDevice>("MatterBridgeExposeDevice");
        var env = MatterBridgeSessionFrames.CreateExposeAddCommand(device);

        var wired = Wire(env);
        SessionProtocol.TryReadPayload<AdapterCommand>(wired).Payload!.CommandKind.Should().Be("matterBridge.expose.add");

        var read = MatterBridgeSessionFrames.TryReadExposeAdd(wired);
        read.IsSuccess.Should().BeTrue();
        read.Payload!.LogicalDeviceId.Should().Be(device.LogicalDeviceId);
        read.Payload.DeviceType.Should().Be(device.DeviceType);
    }

    [Fact]
    public void ExposeRemove_ridesCommandFrame_taggedMatterBridgeExposeRemove_andRoundTrips()
    {
        var remove = FromGolden<MatterBridgeExposeRemove>("MatterBridgeExposeRemove");
        var env = MatterBridgeSessionFrames.CreateExposeRemoveCommand(remove);

        var read = MatterBridgeSessionFrames.TryReadExposeRemove(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload!.LogicalDeviceId.Should().Be(remove.LogicalDeviceId);
    }

    [Fact]
    public void State_ridesCommandFrame_taggedMatterBridgeState_andRoundTrips()
    {
        var state = FromGolden<MatterBridgeStateMessage>("MatterBridgeStateMessage");
        var env = MatterBridgeSessionFrames.CreateStateCommand(state);

        var wired = Wire(env);
        SessionProtocol.TryReadPayload<AdapterCommand>(wired).Payload!.CommandKind.Should().Be("matterBridge.state");

        var read = MatterBridgeSessionFrames.TryReadState(wired);
        read.IsSuccess.Should().BeTrue();
        read.Payload!.SequenceNumber.Should().Be(state.SequenceNumber);
        read.Payload.CanonicalState.Should().ContainKey("lock.doorState");
        read.Payload.CanonicalState["lock.doorState"].Should().BeNull();
    }

    [Fact]
    public void CommissioningRequest_ridesCommandFrame_taggedMatterBridgeCommissioningRequest_andRoundTrips()
    {
        var request = FromGolden<MatterBridgeCommissioningRequest>("MatterBridgeCommissioningRequest");
        var env = MatterBridgeSessionFrames.CreateCommissioningRequestCommand(request);

        var read = MatterBridgeSessionFrames.TryReadCommissioningRequest(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload!.Action.Should().Be(request.Action);
        read.Payload.FabricIndex.Should().Be(request.FabricIndex);
    }

    [Fact]
    public void CommandResponse_ridesReplyCommand_keyedByCorrelationId_andRoundTrips()
    {
        var response = FromGolden<MatterBridgeCommandResponse>("MatterBridgeCommandResponse");
        var correlationId = Guid.Parse("77777777-7777-7777-7777-777777777777");
        var env = MatterBridgeSessionFrames.CreateCommandResponseCommand(response, correlationId);

        var wired = Wire(env);
        var command = SessionProtocol.TryReadPayload<AdapterCommand>(wired).Payload!;
        command.CommandKind.Should().Be("matterBridge.command.response");
        command.CorrelationId.Should().Be(correlationId);

        var read = MatterBridgeSessionFrames.TryReadCommandResponse(wired);
        read.IsSuccess.Should().BeTrue();
        read.Payload.Should().BeEquivalentTo(response);
    }

    [Fact]
    public void SceneResponse_ridesReplyCommand_taggedMatterBridgeSceneResponse_andRoundTrips()
    {
        var response = FromGolden<MatterBridgeCommandResponse>("MatterBridgeCommandResponseFailure");
        var correlationId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var env = MatterBridgeSessionFrames.CreateSceneResponseCommand(response, correlationId);

        var command = SessionProtocol.TryReadPayload<AdapterCommand>(Wire(env)).Payload!;
        command.CommandKind.Should().Be("matterBridge.scene.response");

        var read = MatterBridgeSessionFrames.TryReadCommandResponse(Wire(env));
        read.IsSuccess.Should().BeTrue();
        read.Payload!.Success.Should().BeFalse();
        read.Payload.ErrorCode.Should().Be(response.ErrorCode);
    }

    [Fact]
    public void SessionDataPayload_isByteIdentical_toTheGoldenFixtureEntry()
    {
        var command = FromGolden<MatterBridgeCanonicalCommand>("MatterBridgeCanonicalCommand");
        var env = MatterBridgeSessionFrames.CreateCanonicalCommandData(command);
        var wired = Wire(env);

        var payloadNode = JsonNode.Parse(wired.Payload!.Value.GetRawText())!;
        GoldenFixture.DeepEquals(payloadNode, GoldenFixture.Entry("MatterBridgeCanonicalCommand"))
            .Should().BeTrue("the session DATA payload must match the shared golden fixture entry");
    }

    [Fact]
    public void CommandPayloadJson_isByteIdentical_toTheGoldenFixtureEntry()
    {
        var snapshot = FromGolden<MatterBridgeExposeSnapshot>("MatterBridgeExposeSnapshot");
        var env = MatterBridgeSessionFrames.CreateExposeSnapshotCommand(snapshot);
        var command = SessionProtocol.TryReadPayload<AdapterCommand>(Wire(env)).Payload!;

        var payloadNode = JsonNode.Parse(command.PayloadJson!)!;
        GoldenFixture.DeepEquals(payloadNode, GoldenFixture.Entry("MatterBridgeExposeSnapshot"))
            .Should().BeTrue("the COMMAND PayloadJson must match the shared golden fixture entry");
    }

    [Fact]
    public void TryReadCanonicalCommand_onWrongDataKind_returnsDefinedError_neverThrows()
    {
        var scene = FromGolden<MatterBridgeSceneActivate>("MatterBridgeSceneActivate");
        var env = Wire(MatterBridgeSessionFrames.CreateSceneActivateData(scene));

        var act = () => MatterBridgeSessionFrames.TryReadCanonicalCommand(env);
        act.Should().NotThrow();

        var read = MatterBridgeSessionFrames.TryReadCanonicalCommand(env);
        read.IsSuccess.Should().BeFalse();
        read.Error.Should().Be(SessionParseError.PayloadTypeMismatch);
    }

    [Fact]
    public void TryReadExposeSnapshot_onWrongCommandKind_returnsDefinedError_neverThrows()
    {
        var remove = FromGolden<MatterBridgeExposeRemove>("MatterBridgeExposeRemove");
        var env = Wire(MatterBridgeSessionFrames.CreateExposeRemoveCommand(remove));

        var read = MatterBridgeSessionFrames.TryReadExposeSnapshot(env);
        read.IsSuccess.Should().BeFalse();
        read.Error.Should().Be(SessionParseError.PayloadTypeMismatch);
    }

    [Fact]
    public void TryReadCommandReaders_onADataFrame_returnDefinedError_neverThrows()
    {
        var command = FromGolden<MatterBridgeCanonicalCommand>("MatterBridgeCanonicalCommand");
        var dataEnv = Wire(MatterBridgeSessionFrames.CreateCanonicalCommandData(command));

        MatterBridgeSessionFrames.TryReadState(dataEnv).IsSuccess.Should().BeFalse();
        MatterBridgeSessionFrames.TryReadCommandResponse(dataEnv).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void Parse_aMatterBridgeDataFrame_neverThrows_evenOnGarbagePayload()
    {
        const string json =
            """{"messageId":"11111111-1111-1111-1111-111111111111","type":"data","dataKind":"matterBridgeFabricEvent","payload":42}""";

        var act = () => SessionProtocol.Parse(json);
        act.Should().NotThrow();

        var result = SessionProtocol.Parse(json);
        result.IsSuccess.Should().BeTrue();
        result.Envelope!.DataKind.Should().Be("matterBridgeFabricEvent");
        MatterBridgeSessionFrames.TryReadFabricEvent(result.Envelope!).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void FrameTypeSet_isUnchanged_MatterAddsNoFrameType()
    {
        Enum.GetNames<SessionFrameType>().Should().BeEquivalentTo(new[]
        {
            "Hello", "HelloAck", "Heartbeat", "Ack", "Snapshot",
            "Data", "Command", "CommandResponse", "Reauth", "Close", "Error"
        }, options => options.WithStrictOrdering());

        var frames = new[]
        {
            MatterBridgeSessionFrames.CreateCanonicalCommandData(FromGolden<MatterBridgeCanonicalCommand>("MatterBridgeCanonicalCommand")),
            MatterBridgeSessionFrames.CreateExposeSnapshotCommand(FromGolden<MatterBridgeExposeSnapshot>("MatterBridgeExposeSnapshot")),
        };
        frames.Should().NotBeEmpty().And.OnlyContain(f => f.Type == SessionFrameType.Data || f.Type == SessionFrameType.Command);
    }
}
