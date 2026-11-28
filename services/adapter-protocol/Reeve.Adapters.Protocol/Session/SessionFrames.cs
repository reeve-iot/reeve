namespace Reeve.Adapters.Protocol.Session;

/// <summary>The release-level protocol pair. Compatible when the ranges overlap:
/// <c>m.MinSupported ≤ s.Version ∧ s.MinSupported ≤ m.Version</c>.</summary>
public record ProtocolRange(string Version, string MinSupported);

/// <summary>The first frame the sidecar sends after connecting. The backend verifies the token-to-instance
/// binding (mismatch closes) and evaluates compatibility on wire truth, not manifest assertion.</summary>
public record HelloFrame(
    string InstanceId,
    string AppVersion,
    string SpecHash,
    ProtocolRange Protocol,
    string? ApiSchema = null
);

/// <summary>Server acceptance of a <see cref="HelloFrame"/>, carrying the negotiated heartbeat cadence and an
/// optional server-assigned session id for diagnostics.</summary>
public record HelloAckFrame(
    ProtocolRange Protocol,
    int HeartbeatSeconds,
    string? SessionId = null
);

/// <summary>Server request to re-present credentials without dropping the socket: a near-expiry session gets
/// a reauth frame rather than a hard kill.</summary>
public record ReauthFrame(string? Reason = null);

/// <summary>Acknowledgement of a frame by its <c>messageId</c>. Delivery is at-least-once, so consumers
/// de-dupe on that id.</summary>
public record AckFrame(string AckedMessageId);

/// <summary>Orderly session termination with an optional human-readable reason.</summary>
public record CloseFrame(string? Reason = null);

/// <summary>A protocol-level error notification (e.g. HELLO rejected) that need not close the socket.</summary>
public record ErrorFrame(string Code, string? Message = null);

/// <summary>The full-state bundle a sidecar MUST push after reconnect and HELLO, before resuming incremental
/// data frames: reconnection is resync, not replay.</summary>
public record SnapshotPayload(
    IReadOnlyList<DiscoveredDeviceMessage> Devices,
    IReadOnlyList<DeviceStateMessage> States
);
