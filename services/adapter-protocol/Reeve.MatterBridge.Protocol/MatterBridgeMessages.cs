using Reeve.Contracts.Devices.Canonical;

namespace Reeve.MatterBridge.Protocol;

/// <summary>One device the backend asks the bridge to expose as a Matter bridged endpoint. Enum-valued
/// fields serialise as their member-name STRING; a null canonical value means "key present, no value".</summary>
public sealed record MatterBridgeExposeDevice(
    string LogicalDeviceId,
    string FriendlyName,
    DeviceType DeviceType,
    string Availability,
    CapabilityAvailabilityDescriptor AvailabilityDescriptor,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    string? RoomName = null,
    string? OnOffKind = null)
{
    /// <summary>Administrator names for the device's areas (a vacuum's rooms), by area token.</summary>
    public IReadOnlyDictionary<string, string>? AreaLabels { get; init; }

    /// <summary>The device has not reported for so long that it counts as unreachable; absent means it has not.</summary>
    public bool? Silent { get; init; }
}

/// <summary>The complete exposed set, a LIVE frame; the bridge deletes what it omits, except <c>RetainedDeviceIds</c>
/// (an exported scene that is disabled), kept closed. <c>SequenceNumber</c> orders state against frames; optional.</summary>
public sealed record MatterBridgeExposeSnapshot(
    IReadOnlyList<MatterBridgeExposeDevice> Devices,
    long Revision,
    IReadOnlyList<string>? RetainedDeviceIds = null,
    long? SequenceNumber = null);

/// <summary>Remove a single exposed device; removing an absent id is a no-op.</summary>
public sealed record MatterBridgeExposeRemove(
    string LogicalDeviceId);

/// <summary>A live canonical-state update for one exposed device — a DEDICATED typed record, never the
/// base telemetry bag. <c>SequenceNumber</c> is monotonic per device and out-of-order updates drop.</summary>
public sealed record MatterBridgeStateMessage(
    string LogicalDeviceId,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> CanonicalState,
    string Timestamp,
    long SequenceNumber,
    string? Availability = null)
{
    /// <summary>Belongs to <c>Availability</c>: a message without one says nothing about silence either.</summary>
    public bool? Silent { get; init; }
}

/// <summary>A Matter-originated command sent back to the backend as canonical intent, replacing the base
/// adapter command: the direction is reversed and the payload is a canonical request. A command whose sender waits
/// for the answer carries how long it waits; the backend refuses to start it later than that.</summary>
public sealed record MatterBridgeCanonicalCommand(
    string CorrelationId,
    string LogicalDeviceId,
    int FabricIndex,
    CanonicalDeviceCommandRequest Request,
    int? AnswerWithinMs = null);

/// <summary>A Matter-originated scene activation. Scenes are not a device type and have no capability
/// key, so a dedicated record is used rather than a canonical command request.</summary>
public sealed record MatterBridgeSceneActivate(
    string CorrelationId,
    string SceneId,
    int FabricIndex);

/// <summary>The backend's response to a canonical command or scene activation. <c>Success</c> is derived
/// from the raw status string, because the device path carries no boolean of its own.</summary>
public sealed record MatterBridgeCommandResponse(
    string CorrelationId,
    bool Success,
    string? Status = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    double? DurationMs = null);

/// <summary>A Matter-originated request for one still frame: the bridge owns no media plane, so it asks
/// the backend, which proxies the camera's snapshot route exactly as it does for a browser.</summary>
public sealed record MatterBridgeSnapshotRequest(
    string CorrelationId,
    string LogicalDeviceId,
    int FabricIndex);

/// <summary>The frame rides as Base64 because the session plane carries JSON. NO pixel dimensions: the
/// backend never decodes the picture, so only the JPEG itself is certain to match the bytes sent.</summary>
public sealed record MatterBridgeSnapshotResponse(
    string CorrelationId,
    bool Success,
    string? DataBase64 = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>Asks the backend for permission to fetch one camera's live media. The bridge never composes a
/// request naming a device — it is named inside a signature the bridge cannot forge or edit.</summary>
public sealed record MatterBridgeMediaTicketRequest(
    string CorrelationId,
    string LogicalDeviceId,
    int FabricIndex);

/// <summary>The ticket is a CREDENTIAL and belongs in a header, never a query string. Revocation is by
/// EXPIRY only: single use would need a replay cache, defeating mint-here / redeem-there.</summary>
public sealed record MatterBridgeMediaTicketResponse(
    string CorrelationId,
    bool Success,
    string? Ticket = null,
    string? StreamPath = null,
    string? ExpiresAtUtc = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>Published NON-retained and on demand: the QR / manual pairing codes are the SPAKE2+
/// credential and are present only while a window is open.</summary>
public sealed record MatterBridgeCommissioningState(
    bool Commissioned,
    bool WindowOpen,
    int VendorId,
    int ProductId,
    string? WindowKind = null,
    string? QrCodePayload = null,
    string? ManualPairingCode = null,
    string? WindowExpiresAtUtc = null);

/// <summary>An operator commissioning-control request: <c>"open-window"</c>, <c>"remove-fabric"</c> (which
/// alone reads <c>FabricIndex</c>) or <c>"rotate"</c>.</summary>
public sealed record MatterBridgeCommissioningRequest(
    string Action,
    int? FabricIndex = null);

/// <summary>One joined Matter fabric. <c>NodeId</c> is the bridge's 64-bit node id, as a string.</summary>
public sealed record MatterBridgeFabricDescriptor(
    int FabricIndex,
    int RootVendorId,
    string NodeId,
    string? Label = null);

/// <summary>The current fabric list, published retained on <c>fabric/list</c>.</summary>
public sealed record MatterBridgeFabricList(
    IReadOnlyList<MatterBridgeFabricDescriptor> Fabrics);

/// <summary>A fabric added/removed delta; <c>Change</c> is <c>"added"</c> or <c>"removed"</c>.</summary>
public sealed record MatterBridgeFabricEvent(
    string Change,
    MatterBridgeFabricDescriptor Fabric,
    string TimestampUtc);
