/** Wire models ported from the .NET `Reeve.Adapters.Protocol` models. Field names are the CAMELCASE wire
 * names, byte-compatible with the camelCase serialization the real gateway speaks. */

/** The frame discriminator, serialized as a stable camelCase STRING on the wire (never an integer). */
export const SessionFrameType = {
  Hello: 'hello',
  HelloAck: 'helloAck',
  Heartbeat: 'heartbeat',
  Ack: 'ack',
  Snapshot: 'snapshot',
  Data: 'data',
  Command: 'command',
  CommandResponse: 'commandResponse',
  Reauth: 'reauth',
  Close: 'close',
  Error: 'error',
} as const;

export type SessionFrameType = (typeof SessionFrameType)[keyof typeof SessionFrameType];

/** The set of recognized frame-type wire strings, for parse-time validation. */
export const SESSION_FRAME_TYPES: ReadonlySet<string> = new Set(Object.values(SessionFrameType));

/** `version` is the protocol this component speaks natively; `minSupported` is the floor it accepts from
 * its peer. */
export interface ProtocolRange {
  version: string;
  minSupported: string;
}

/** Client → server, first frame after connecting. */
export interface HelloFrame {
  instanceId: string;
  appVersion: string;
  specHash: string;
  protocol: ProtocolRange;
  /** Optional API-schema tag; omitted from the wire when undefined. */
  apiSchema?: string;
}

/** Server → client acceptance of a HELLO; carries the negotiated heartbeat cadence + optional session id. */
export interface HelloAckFrame {
  protocol: ProtocolRange;
  heartbeatSeconds: number;
  sessionId?: string;
}

/** Server → client request to re-present credentials. */
export interface ReauthFrame {
  reason?: string;
}

/** Acknowledgement of a previously received frame, referenced by its `messageId` (at-least-once delivery). */
export interface AckFrame {
  ackedMessageId: string;
}

/** Orderly session termination with an optional human-readable reason. */
export interface CloseFrame {
  reason?: string;
}

/** A protocol-level error notification (e.g. HELLO rejected) that need not close the socket. */
export interface ErrorFrame {
  code: string;
  message?: string;
}

/** Self-reported adapter status (spec Models.cs `AdapterStatus`, serialized as a string enum). */
export type AdapterStatus = 'Online' | 'Offline' | 'Degraded' | 'PermissionDenied';

/** Incremental adapter-health payload (a DATA frame with `dataKind:"health"`). */
export interface AdapterHealthMessage {
  adapterType: string;
  instanceId: string;
  status: AdapterStatus;
  version: string;
  capabilities: string[];
  lastErrorMessage?: string;
  /** ISO-8601 timestamp (.NET `DateTimeOffset?`). */
  timestamp?: string;
  metadata?: Record<string, string>;
}

/** Incremental discovered-device payload (a DATA frame with `dataKind:"discovered"`). */
export interface DiscoveredDeviceMessage {
  externalId: string;
  vendor: string;
  productId?: string;
  model?: string;
  friendlyName?: string;
  capabilities?: string[];
  metadata?: Record<string, unknown>;
}

/** Incremental device-state payload (a DATA frame with `dataKind:"state"`). */
export interface DeviceStateMessage {
  externalId: string;
  telemetry: Record<string, unknown>;
  signalQuality?: number;
  /** ISO-8601 timestamp (.NET `DateTimeOffset?`). */
  timestamp?: string;
  sequenceNumber?: number;
}

/** Server → client control command targeting the adapter. `correlationId` is a GUID string. */
export interface AdapterCommand {
  commandKind: string;
  correlationId: string;
  payloadJson?: string;
  /** ISO-8601 expiry (.NET `DateTimeOffset?`). */
  expiresAtUtc?: string;
}

/** Client → server response to a previously issued command. `correlationId` is a GUID string. */
export interface AdapterCommandResponse {
  correlationId: string;
  success: boolean;
  errorCode?: string;
  errorMessage?: string;
  payloadJson?: string;
  durationMs?: number;
}

/** The full-state bundle a sidecar MUST push after (re)connect and HELLO, before resuming incremental
 * DATA: reconnection is resync, not replay. */
export interface SnapshotPayload {
  devices: DiscoveredDeviceMessage[];
  states: DeviceStateMessage[];
}
