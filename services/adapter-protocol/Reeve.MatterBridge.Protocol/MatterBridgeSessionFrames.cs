using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.MatterBridge.Protocol;

/// <summary>The OPEN <c>dataKind</c> values for the DATA frames the bridge ORIGINATES UP, extending
/// <see cref="SessionDataKinds"/> without editing that Matter-free core.</summary>
public static class MatterBridgeDataKinds
{
    /// <summary>A bridge → backend DATA frame carrying a <see cref="MatterBridgeCommissioningState"/>.</summary>
    public const string Commissioning = "matterBridgeCommissioning";

    /// <summary>A bridge → backend DATA frame carrying a <see cref="MatterBridgeFabricList"/> (retained full set).</summary>
    public const string FabricList = "matterBridgeFabricList";

    /// <summary>A bridge → backend DATA frame carrying a <see cref="MatterBridgeFabricEvent"/> (added/removed delta).</summary>
    public const string FabricEvent = "matterBridgeFabricEvent";

    /// <summary>A bridge → backend DATA frame carrying a <see cref="MatterBridgeCanonicalCommand"/> (Matter-originated intent).</summary>
    public const string CanonicalCommand = "matterBridgeCanonicalCommand";

    /// <summary>A bridge → backend DATA frame carrying a <see cref="MatterBridgeSceneActivate"/> (Matter-originated scene).</summary>
    public const string SceneActivate = "matterBridgeSceneActivate";

    /// <summary>A bridge → backend DATA frame carrying a <see cref="MatterBridgeSnapshotRequest"/> (Matter-originated CaptureSnapshot).</summary>
    public const string SnapshotRequest = "matterBridgeSnapshotRequest";

    /// <summary>A bridge → backend DATA frame carrying a <see cref="MatterBridgeMediaTicketRequest"/>.</summary>
    public const string MediaTicketRequest = "matterBridgeMediaTicketRequest";

    /// <summary>All Matter-bridge DATA kinds (for guard/coverage tests).</summary>
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Commissioning, FabricList, FabricEvent, CanonicalCommand, SceneActivate, SnapshotRequest,
        MediaTicketRequest
    };
}

/// <summary>The <see cref="AdapterCommand.CommandKind"/> strings for Matter-bridge COMMAND frames; the
/// <c>*.response</c> group replies to a bridge-originated DATA command, keyed by CorrelationId.</summary>
public static class MatterBridgeCommandKinds
{
    /// <summary>Full exposed-set snapshot; PayloadJson = <see cref="MatterBridgeExposeSnapshot"/>.</summary>
    public const string ExposeSnapshot = "matterBridge.expose.snapshot";

    /// <summary>One device added to the exposed set; PayloadJson = <see cref="MatterBridgeExposeDevice"/>.</summary>
    public const string ExposeAdd = "matterBridge.expose.add";

    /// <summary>One device removed from the exposed set; PayloadJson = <see cref="MatterBridgeExposeRemove"/>.</summary>
    public const string ExposeRemove = "matterBridge.expose.remove";

    /// <summary>A live canonical-state update; PayloadJson = <see cref="MatterBridgeStateMessage"/>.</summary>
    public const string State = "matterBridge.state";

    /// <summary>An operator commissioning-control request; PayloadJson = <see cref="MatterBridgeCommissioningRequest"/>.</summary>
    public const string CommissioningRequest = "matterBridge.commissioning.request";

    /// <summary>Reply to a bridge canonical command; PayloadJson = <see cref="MatterBridgeCommandResponse"/>.</summary>
    public const string CommandResponse = "matterBridge.command.response";

    /// <summary>Reply to a bridge scene activation; PayloadJson = <see cref="MatterBridgeCommandResponse"/>.</summary>
    public const string SceneResponse = "matterBridge.scene.response";

    /// <summary>Reply to a bridge snapshot request; PayloadJson = <see cref="MatterBridgeSnapshotResponse"/>.</summary>
    public const string SnapshotResponse = "matterBridge.snapshot.response";

    /// <summary>Reply to a bridge media-ticket request; PayloadJson = <see cref="MatterBridgeMediaTicketResponse"/>.</summary>
    public const string MediaTicketResponse = "matterBridge.mediaTicket.response";

    /// <summary>All Matter-bridge command kinds (for guard/coverage tests).</summary>
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        ExposeSnapshot, ExposeAdd, ExposeRemove, State, CommissioningRequest, CommandResponse, SceneResponse,
        SnapshotResponse, MediaTicketResponse
    };
}

/// <summary>Record ↔ session-frame helpers. A COMMAND payload uses the SAME camelCase + omit-null options as the
/// envelope, so a record is byte-identical either way; every <c>TryRead*</c> is non-throwing.</summary>
public static class MatterBridgeSessionFrames
{
    private static MatterBridgeJsonContext Json => MatterBridgeJsonContext.Default;

    /// <summary>backend → bridge: the full exposed set as a COMMAND (<see cref="MatterBridgeCommandKinds.ExposeSnapshot"/>).</summary>
    public static SessionEnvelope CreateExposeSnapshotCommand(MatterBridgeExposeSnapshot snapshot, Guid? correlationId = null) =>
        Command(MatterBridgeCommandKinds.ExposeSnapshot, snapshot, Json.MatterBridgeExposeSnapshot, correlationId);

    /// <summary>backend → bridge: add one exposed device (<see cref="MatterBridgeCommandKinds.ExposeAdd"/>).</summary>
    public static SessionEnvelope CreateExposeAddCommand(MatterBridgeExposeDevice device, Guid? correlationId = null) =>
        Command(MatterBridgeCommandKinds.ExposeAdd, device, Json.MatterBridgeExposeDevice, correlationId);

    /// <summary>backend → bridge: remove one exposed device (<see cref="MatterBridgeCommandKinds.ExposeRemove"/>).</summary>
    public static SessionEnvelope CreateExposeRemoveCommand(MatterBridgeExposeRemove remove, Guid? correlationId = null) =>
        Command(MatterBridgeCommandKinds.ExposeRemove, remove, Json.MatterBridgeExposeRemove, correlationId);

    /// <summary>backend → bridge: a live canonical-state update (<see cref="MatterBridgeCommandKinds.State"/>).</summary>
    public static SessionEnvelope CreateStateCommand(MatterBridgeStateMessage state, Guid? correlationId = null) =>
        Command(MatterBridgeCommandKinds.State, state, Json.MatterBridgeStateMessage, correlationId);

    /// <summary>backend → bridge: an operator commissioning-control request (<see cref="MatterBridgeCommandKinds.CommissioningRequest"/>).</summary>
    public static SessionEnvelope CreateCommissioningRequestCommand(MatterBridgeCommissioningRequest request, Guid? correlationId = null) =>
        Command(MatterBridgeCommandKinds.CommissioningRequest, request, Json.MatterBridgeCommissioningRequest, correlationId);

    /// <summary>bridge → backend: a Matter-originated canonical command (DATA, <see cref="MatterBridgeDataKinds.CanonicalCommand"/>).</summary>
    public static SessionEnvelope CreateCanonicalCommandData(MatterBridgeCanonicalCommand command) =>
        SessionProtocol.CreateData(command, MatterBridgeDataKinds.CanonicalCommand, Json.MatterBridgeCanonicalCommand);

    /// <summary>bridge → backend: a Matter-originated scene activation (DATA, <see cref="MatterBridgeDataKinds.SceneActivate"/>).</summary>
    public static SessionEnvelope CreateSceneActivateData(MatterBridgeSceneActivate scene) =>
        SessionProtocol.CreateData(scene, MatterBridgeDataKinds.SceneActivate, Json.MatterBridgeSceneActivate);

    /// <summary>bridge → backend: a Matter-originated still-frame request (DATA, <see cref="MatterBridgeDataKinds.SnapshotRequest"/>).</summary>
    public static SessionEnvelope CreateSnapshotRequestData(MatterBridgeSnapshotRequest request) =>
        SessionProtocol.CreateData(request, MatterBridgeDataKinds.SnapshotRequest, Json.MatterBridgeSnapshotRequest);

    /// <summary>bridge → backend: current commissioning state (DATA, <see cref="MatterBridgeDataKinds.Commissioning"/>).</summary>
    public static SessionEnvelope CreateCommissioningStateData(MatterBridgeCommissioningState state) =>
        SessionProtocol.CreateData(state, MatterBridgeDataKinds.Commissioning, Json.MatterBridgeCommissioningState);

    /// <summary>bridge → backend: the current fabric list (DATA, <see cref="MatterBridgeDataKinds.FabricList"/>).</summary>
    public static SessionEnvelope CreateFabricListData(MatterBridgeFabricList list) =>
        SessionProtocol.CreateData(list, MatterBridgeDataKinds.FabricList, Json.MatterBridgeFabricList);

    /// <summary>bridge → backend: a fabric added/removed delta (DATA, <see cref="MatterBridgeDataKinds.FabricEvent"/>).</summary>
    public static SessionEnvelope CreateFabricEventData(MatterBridgeFabricEvent fabricEvent) =>
        SessionProtocol.CreateData(fabricEvent, MatterBridgeDataKinds.FabricEvent, Json.MatterBridgeFabricEvent);

    /// <summary>backend → bridge: reply to a canonical command (<see cref="MatterBridgeCommandKinds.CommandResponse"/>).</summary>
    public static SessionEnvelope CreateCommandResponseCommand(MatterBridgeCommandResponse response, Guid correlationId) =>
        Command(MatterBridgeCommandKinds.CommandResponse, response, Json.MatterBridgeCommandResponse, correlationId);

    /// <summary>backend → bridge: reply to a scene activation (<see cref="MatterBridgeCommandKinds.SceneResponse"/>).</summary>
    public static SessionEnvelope CreateSceneResponseCommand(MatterBridgeCommandResponse response, Guid correlationId) =>
        Command(MatterBridgeCommandKinds.SceneResponse, response, Json.MatterBridgeCommandResponse, correlationId);

    /// <summary>backend → bridge: the still frame answering a snapshot request (<see cref="MatterBridgeCommandKinds.SnapshotResponse"/>).</summary>
    public static SessionEnvelope CreateSnapshotResponseCommand(MatterBridgeSnapshotResponse response, Guid correlationId) =>
        Command(MatterBridgeCommandKinds.SnapshotResponse, response, Json.MatterBridgeSnapshotResponse, correlationId);

    /// <summary>Builds the backend → bridge <c>matterBridge.mediaTicket.response</c> COMMAND.</summary>
    public static SessionEnvelope CreateMediaTicketResponseCommand(MatterBridgeMediaTicketResponse response, Guid correlationId) =>
        Command(MatterBridgeCommandKinds.MediaTicketResponse, response, Json.MatterBridgeMediaTicketResponse, correlationId);

    /// <inheritdoc cref="SessionProtocol.TryReadData{T}(SessionEnvelope, string, System.Text.Json.Serialization.Metadata.JsonTypeInfo{T})"/>
    public static PayloadReadResult<MatterBridgeCanonicalCommand> TryReadCanonicalCommand(SessionEnvelope env) =>
        SessionProtocol.TryReadData(env, MatterBridgeDataKinds.CanonicalCommand, Json.MatterBridgeCanonicalCommand);

    /// <inheritdoc cref="SessionProtocol.TryReadData{T}(SessionEnvelope, string, System.Text.Json.Serialization.Metadata.JsonTypeInfo{T})"/>
    public static PayloadReadResult<MatterBridgeSceneActivate> TryReadSceneActivate(SessionEnvelope env) =>
        SessionProtocol.TryReadData(env, MatterBridgeDataKinds.SceneActivate, Json.MatterBridgeSceneActivate);

    /// <inheritdoc cref="SessionProtocol.TryReadData{T}(SessionEnvelope, string, System.Text.Json.Serialization.Metadata.JsonTypeInfo{T})"/>
    public static PayloadReadResult<MatterBridgeSnapshotRequest> TryReadSnapshotRequest(SessionEnvelope env) =>
        SessionProtocol.TryReadData(env, MatterBridgeDataKinds.SnapshotRequest, Json.MatterBridgeSnapshotRequest);

    /// <summary>Reads a <see cref="MatterBridgeMediaTicketRequest"/> out of a DATA frame.</summary>
    public static PayloadReadResult<MatterBridgeMediaTicketRequest> TryReadMediaTicketRequest(SessionEnvelope env) =>
        SessionProtocol.TryReadData(env, MatterBridgeDataKinds.MediaTicketRequest, Json.MatterBridgeMediaTicketRequest);

    /// <inheritdoc cref="SessionProtocol.TryReadData{T}(SessionEnvelope, string, System.Text.Json.Serialization.Metadata.JsonTypeInfo{T})"/>
    public static PayloadReadResult<MatterBridgeCommissioningState> TryReadCommissioningState(SessionEnvelope env) =>
        SessionProtocol.TryReadData(env, MatterBridgeDataKinds.Commissioning, Json.MatterBridgeCommissioningState);

    /// <inheritdoc cref="SessionProtocol.TryReadData{T}(SessionEnvelope, string, System.Text.Json.Serialization.Metadata.JsonTypeInfo{T})"/>
    public static PayloadReadResult<MatterBridgeFabricList> TryReadFabricList(SessionEnvelope env) =>
        SessionProtocol.TryReadData(env, MatterBridgeDataKinds.FabricList, Json.MatterBridgeFabricList);

    /// <inheritdoc cref="SessionProtocol.TryReadData{T}(SessionEnvelope, string, System.Text.Json.Serialization.Metadata.JsonTypeInfo{T})"/>
    public static PayloadReadResult<MatterBridgeFabricEvent> TryReadFabricEvent(SessionEnvelope env) =>
        SessionProtocol.TryReadData(env, MatterBridgeDataKinds.FabricEvent, Json.MatterBridgeFabricEvent);

    public static PayloadReadResult<MatterBridgeExposeSnapshot> TryReadExposeSnapshot(SessionEnvelope env) =>
        TryReadCommandPayload(env, MatterBridgeCommandKinds.ExposeSnapshot, Json.MatterBridgeExposeSnapshot);

    public static PayloadReadResult<MatterBridgeExposeDevice> TryReadExposeAdd(SessionEnvelope env) =>
        TryReadCommandPayload(env, MatterBridgeCommandKinds.ExposeAdd, Json.MatterBridgeExposeDevice);

    public static PayloadReadResult<MatterBridgeExposeRemove> TryReadExposeRemove(SessionEnvelope env) =>
        TryReadCommandPayload(env, MatterBridgeCommandKinds.ExposeRemove, Json.MatterBridgeExposeRemove);

    public static PayloadReadResult<MatterBridgeStateMessage> TryReadState(SessionEnvelope env) =>
        TryReadCommandPayload(env, MatterBridgeCommandKinds.State, Json.MatterBridgeStateMessage);

    public static PayloadReadResult<MatterBridgeCommissioningRequest> TryReadCommissioningRequest(SessionEnvelope env) =>
        TryReadCommandPayload(env, MatterBridgeCommandKinds.CommissioningRequest, Json.MatterBridgeCommissioningRequest);

    /// <summary>Reads a <see cref="MatterBridgeSnapshotResponse"/> off a snapshot reply COMMAND.</summary>
    public static PayloadReadResult<MatterBridgeSnapshotResponse> TryReadSnapshotResponse(SessionEnvelope env) =>
        TryReadCommandPayload(env, MatterBridgeCommandKinds.SnapshotResponse, Json.MatterBridgeSnapshotResponse);

    /// <summary>Reads a <see cref="MatterBridgeMediaTicketResponse"/> out of a *.mediaTicket.response COMMAND.</summary>
    public static PayloadReadResult<MatterBridgeMediaTicketResponse> TryReadMediaTicketResponse(SessionEnvelope env) =>
        TryReadCommandPayload(env, MatterBridgeCommandKinds.MediaTicketResponse, Json.MatterBridgeMediaTicketResponse);

    /// <summary>Reads a <see cref="MatterBridgeCommandResponse"/> off a <c>*.response</c> reply COMMAND (canonical OR scene).</summary>
    public static PayloadReadResult<MatterBridgeCommandResponse> TryReadCommandResponse(SessionEnvelope env)
    {
        var read = SessionProtocol.TryReadPayload<AdapterCommand>(env);
        if (read is not { IsSuccess: true, Payload: { } command } ||
            (command.CommandKind != MatterBridgeCommandKinds.CommandResponse &&
             command.CommandKind != MatterBridgeCommandKinds.SceneResponse))
        {
            return PayloadReadResult<MatterBridgeCommandResponse>.Fail(SessionParseError.PayloadTypeMismatch);
        }

        return DeserializePayloadJson(command.PayloadJson, Json.MatterBridgeCommandResponse);
    }

    private static SessionEnvelope Command<T>(string commandKind, T payload, JsonTypeInfo<T> typeInfo, Guid? correlationId)
    {
        var command = new AdapterCommand(
            CommandKind: commandKind,
            CorrelationId: correlationId ?? Guid.NewGuid(),
            PayloadJson: JsonSerializer.Serialize(payload, typeInfo));
        return SessionProtocol.CreateCommand(command);
    }

    private static PayloadReadResult<T> TryReadCommandPayload<T>(SessionEnvelope env, string expectedCommandKind, JsonTypeInfo<T> typeInfo)
    {
        var read = SessionProtocol.TryReadPayload<AdapterCommand>(env);
        if (read is not { IsSuccess: true, Payload: { } command } || command.CommandKind != expectedCommandKind)
        {
            return PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch);
        }

        return DeserializePayloadJson(command.PayloadJson, typeInfo);
    }

    private static PayloadReadResult<T> DeserializePayloadJson<T>(string? payloadJson, JsonTypeInfo<T> typeInfo)
    {
        if (string.IsNullOrEmpty(payloadJson))
            return PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch);

        try
        {
            var value = JsonSerializer.Deserialize(payloadJson, typeInfo);
            return value is null
                ? PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch)
                : PayloadReadResult<T>.Success(value);
        }
        catch (JsonException)
        {
            return PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch);
        }
    }
}
