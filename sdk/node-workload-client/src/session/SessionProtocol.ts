import { randomUUID } from 'node:crypto';
import { SessionDataKind } from './SessionDataKind.js';
import {
  type SessionEnvelope,
  type PayloadReadResult,
  type SessionParseResult,
  SessionParseError,
} from './SessionEnvelope.js';
import {
  SessionFrameType,
  SESSION_FRAME_TYPES,
  type HelloFrame,
  type HelloAckFrame,
  type ReauthFrame,
  type AckFrame,
  type CloseFrame,
  type ErrorFrame,
  type SnapshotPayload,
  type AdapterCommand,
  type AdapterCommandResponse,
  type DeviceStateMessage,
  type DiscoveredDeviceMessage,
  type AdapterHealthMessage,
} from './types.js';

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder('utf-8', { fatal: false });

/** The largest frame the workload gateway accepts, in bytes of UTF-8 JSON. A larger frame closes the session. */
export const MAX_FRAME_BYTES = 1024 * 1024;

/** Thrown by {@link SessionProtocol.createSnapshotFrames} when one snapshot entry does not fit a frame on its own. */
export class SnapshotEntryTooLargeError extends Error {
  constructor(
    readonly section: 'devices' | 'states',
    readonly index: number,
    readonly frameBytes: number,
    readonly maxFrameBytes: number,
  ) {
    super(
      `Snapshot ${section}[${index}] needs a ${frameBytes}-byte SNAPSHOT frame on its own, above the gateway's ` +
        `${maxFrameBytes}-byte frame limit; shrink that entry (its metadata or telemetry).`,
    );
    this.name = 'SnapshotEntryTooLargeError';
  }
}

/** Byte-compatible on the wire with the .NET `SessionProtocol`: camelCase STRING discriminators, never ordinals,
 * and `parse`/`tryRead*` never throw so a socket read-loop survives a hostile or newer peer. */
export const SessionProtocol = {
  createHello(hello: HelloFrame): SessionEnvelope {
    return envelope(SessionFrameType.Hello, hello);
  },

  createHelloAck(ack: HelloAckFrame): SessionEnvelope {
    return envelope(SessionFrameType.HelloAck, ack);
  },

  createReauth(reauth: ReauthFrame): SessionEnvelope {
    return envelope(SessionFrameType.Reauth, reauth);
  },

  createClose(close: CloseFrame): SessionEnvelope {
    return envelope(SessionFrameType.Close, close);
  },

  createError(error: ErrorFrame): SessionEnvelope {
    return envelope(SessionFrameType.Error, error);
  },

  createSnapshot(snapshot: SnapshotPayload): SessionEnvelope {
    return envelope(SessionFrameType.Snapshot, snapshot);
  },

  /** Splits a snapshot into as few SNAPSHOT frames as fit under `maxFrameBytes` each, keeping entry order.
   * The gateway upserts every entry, so several frames apply as one snapshot. Always returns at least one frame;
   * throws {@link SnapshotEntryTooLargeError} before returning anything when one entry cannot fit alone. */
  createSnapshotFrames(snapshot: SnapshotPayload, maxFrameBytes: number = MAX_FRAME_BYTES): SessionEnvelope[] {
    const emptyBytes = snapshotFrameBytes([], []);
    const frames: SessionEnvelope[] = [];
    let devices: DiscoveredDeviceMessage[] = [];
    let states: DeviceStateMessage[] = [];
    let size = emptyBytes;

    const place = (section: 'devices' | 'states', index: number, entryBytes: number, count: number): void => {
      if (emptyBytes + entryBytes > maxFrameBytes) {
        throw new SnapshotEntryTooLargeError(section, index, emptyBytes + entryBytes, maxFrameBytes);
      }
      const cost = entryBytes + (count > 0 ? 1 : 0);
      if (size + cost <= maxFrameBytes) {
        size += cost;
        return;
      }
      frames.push(envelope(SessionFrameType.Snapshot, { devices, states }));
      devices = [];
      states = [];
      size = emptyBytes + entryBytes;
    };

    (snapshot.devices ?? []).forEach((device, index) => {
      place('devices', index, snapshotFrameBytes([device], []) - emptyBytes, devices.length);
      devices.push(device);
    });
    (snapshot.states ?? []).forEach((state, index) => {
      place('states', index, snapshotFrameBytes([], [state]) - emptyBytes, states.length);
      states.push(state);
    });

    frames.push(envelope(SessionFrameType.Snapshot, { devices, states }));
    return frames;
  },

  createCommand(command: AdapterCommand): SessionEnvelope {
    return envelope(SessionFrameType.Command, command);
  },

  createCommandResponse(response: AdapterCommandResponse): SessionEnvelope {
    return envelope(SessionFrameType.CommandResponse, response);
  },

  /** Creates an Ack envelope for the given `ackedMessageId`. */
  createAck(ackedMessageId: string): SessionEnvelope {
    const frame: AckFrame = { ackedMessageId };
    return envelope(SessionFrameType.Ack, frame);
  },

  /** Creates a payload-less Heartbeat envelope. */
  createHeartbeat(): SessionEnvelope {
    return { messageId: newMessageId(), type: SessionFrameType.Heartbeat };
  },

  /** The GENERIC extensibility seam: a DATA envelope carrying `payload` verbatim under an ARBITRARY `dataKind`,
   * so a downstream package can add a kind without editing this client. The typed helpers route through here. */
  createData(payload: unknown, dataKind: string): SessionEnvelope {
    return dataEnvelope(payload, dataKind);
  },

  /** Creates a DATA(state) envelope, stamped with `dataKind:"state"`. */
  createDataState(state: DeviceStateMessage): SessionEnvelope {
    return dataEnvelope(state, SessionDataKind.State);
  },

  /** Creates a DATA(discovered) envelope, stamped with `dataKind:"discovered"`. */
  createDataDiscovered(discovered: DiscoveredDeviceMessage): SessionEnvelope {
    return dataEnvelope(discovered, SessionDataKind.Discovered);
  },

  /** Creates a DATA(health) envelope, stamped with `dataKind:"health"`. */
  createDataHealth(health: AdapterHealthMessage): SessionEnvelope {
    return dataEnvelope(health, SessionDataKind.Health);
  },

  /** Serializes an envelope to its canonical camelCase wire JSON string (undefined fields omitted). */
  serialize(env: SessionEnvelope): string {
    return JSON.stringify(toWire(env));
  },

  /** Serializes an envelope to UTF-8 wire bytes. */
  serializeToUtf8Bytes(env: SessionEnvelope): Uint8Array {
    return textEncoder.encode(SessionProtocol.serialize(env));
  },

  /** Parses a raw wire string into a {@link SessionEnvelope}. Never throws. */
  parse(json: string): SessionParseResult {
    if (typeof json !== 'string' || json.trim().length === 0) {
      return fail(SessionParseError.MalformedJson);
    }

    let root: unknown;
    try {
      root = JSON.parse(json);
    } catch {
      return fail(SessionParseError.MalformedJson);
    }

    if (typeof root !== 'object' || root === null || Array.isArray(root)) {
      return fail(SessionParseError.MalformedJson);
    }

    const obj = root as Record<string, unknown>;

    const messageId = obj['messageId'];
    if (typeof messageId !== 'string' || messageId.length === 0) {
      return fail(SessionParseError.MissingMessageId);
    }

    const typeRaw = obj['type'];
    if (typeof typeRaw !== 'string') {
      return fail(SessionParseError.UnknownFrameType);
    }
    const frameType = parseFrameType(typeRaw);
    if (frameType === undefined) {
      return fail(SessionParseError.UnknownFrameType);
    }

    const rawPayload = obj['payload'];
    const payload = rawPayload === null || rawPayload === undefined ? undefined : rawPayload;

    let dataKind: SessionDataKind | undefined;
    if (frameType === SessionFrameType.Data && typeof obj['dataKind'] === 'string') {
      dataKind = parseDataKind(obj['dataKind']);
    }

    const env: SessionEnvelope = { messageId, type: frameType };
    if (payload !== undefined) env.payload = payload;
    if (dataKind !== undefined) env.dataKind = dataKind;
    return { isSuccess: true, envelope: env, error: SessionParseError.None };
  },

  /** Parses UTF-8 wire bytes into a {@link SessionEnvelope}. Never throws. */
  parseBytes(utf8: Uint8Array): SessionParseResult {
    try {
      return SessionProtocol.parse(textDecoder.decode(utf8));
    } catch {
      return fail(SessionParseError.MalformedJson);
    }
  },

  tryReadHelloAck(env: SessionEnvelope): PayloadReadResult<HelloAckFrame> {
    return readPayload<HelloAckFrame>(env, SessionFrameType.HelloAck);
  },

  tryReadAck(env: SessionEnvelope): PayloadReadResult<AckFrame> {
    return readPayload<AckFrame>(env, SessionFrameType.Ack);
  },

  tryReadCommand(env: SessionEnvelope): PayloadReadResult<AdapterCommand> {
    return readPayload<AdapterCommand>(env, SessionFrameType.Command);
  },

  tryReadCommandResponse(env: SessionEnvelope): PayloadReadResult<AdapterCommandResponse> {
    return readPayload<AdapterCommandResponse>(env, SessionFrameType.CommandResponse);
  },

  tryReadReauth(env: SessionEnvelope): PayloadReadResult<ReauthFrame> {
    return readPayload<ReauthFrame>(env, SessionFrameType.Reauth);
  },

  tryReadClose(env: SessionEnvelope): PayloadReadResult<CloseFrame> {
    return readPayload<CloseFrame>(env, SessionFrameType.Close);
  },

  tryReadError(env: SessionEnvelope): PayloadReadResult<ErrorFrame> {
    return readPayload<ErrorFrame>(env, SessionFrameType.Error);
  },

  tryReadSnapshot(env: SessionEnvelope): PayloadReadResult<SnapshotPayload> {
    return readPayload<SnapshotPayload>(env, SessionFrameType.Snapshot);
  },

  /** Reads a DATA frame's payload as `T` ONLY when its `dataKind` equals `expectedDataKind`. Returns a defined
   * `PayloadTypeMismatch` — never throws — on any mismatch or a missing/non-object payload. */
  tryReadData<T>(env: SessionEnvelope, expectedDataKind: string): PayloadReadResult<T> {
    if (env.type !== SessionFrameType.Data || env.dataKind !== expectedDataKind) {
      return payloadFail(SessionParseError.PayloadTypeMismatch);
    }
    const payload = env.payload;
    if (payload === undefined || payload === null || typeof payload !== 'object') {
      return payloadFail(SessionParseError.PayloadTypeMismatch);
    }
    return { isSuccess: true, payload: payload as T, error: SessionParseError.None };
  },
};

function newMessageId(): string {
  return randomUUID();
}

function envelope<T>(type: SessionFrameType, payload: T): SessionEnvelope {
  return { messageId: newMessageId(), type, payload };
}

function dataEnvelope<T>(payload: T, dataKind: SessionDataKind): SessionEnvelope {
  return { messageId: newMessageId(), type: SessionFrameType.Data, payload, dataKind };
}

function fail(error: Exclude<SessionParseError, typeof SessionParseError.None>): SessionParseResult {
  return { isSuccess: false, envelope: undefined, error };
}

function stripUndefined(value: unknown): unknown {
  if (Array.isArray(value)) {
    return value.map(stripUndefined);
  }
  if (value !== null && typeof value === 'object') {
    const out: Record<string, unknown> = {};
    for (const [k, v] of Object.entries(value as Record<string, unknown>)) {
      if (v !== undefined) {
        out[k] = stripUndefined(v);
      }
    }
    return out;
  }
  return value;
}

const MEASURE_MESSAGE_ID = '00000000-0000-0000-0000-000000000000';

function snapshotFrameBytes(devices: DiscoveredDeviceMessage[], states: DeviceStateMessage[]): number {
  const payload: SnapshotPayload = { devices, states };
  return textEncoder.encode(
    JSON.stringify(toWire({ messageId: MEASURE_MESSAGE_ID, type: SessionFrameType.Snapshot, payload })),
  ).length;
}

function toWire(env: SessionEnvelope): Record<string, unknown> {
  const wire: Record<string, unknown> = { messageId: env.messageId, type: env.type };
  if (env.payload !== undefined) {
    wire['payload'] = stripUndefined(env.payload);
  }
  if (env.dataKind !== undefined) {
    wire['dataKind'] = env.dataKind;
  }
  return wire;
}

function parseFrameType(raw: string): SessionFrameType | undefined {
  if (raw.length === 0) return undefined;
  const first = raw[0]!;
  if (first === '-' || first === '+' || (first >= '0' && first <= '9')) return undefined;

  const lower = raw.toLowerCase();
  for (const value of SESSION_FRAME_TYPES) {
    if (value.toLowerCase() === lower) return value as SessionFrameType;
  }
  return undefined;
}

function parseDataKind(raw: string): SessionDataKind | undefined {
  if (raw.length === 0) return undefined;
  const first = raw[0]!;
  if (first === '-' || first === '+' || (first >= '0' && first <= '9')) return undefined;
  return raw;
}

function readPayload<T>(env: SessionEnvelope, expected: SessionFrameType): PayloadReadResult<T> {
  if (env.type !== expected) {
    return payloadFail(SessionParseError.PayloadTypeMismatch);
  }
  const payload = env.payload;
  if (payload === undefined || payload === null || typeof payload !== 'object') {
    return payloadFail(SessionParseError.PayloadTypeMismatch);
  }
  return { isSuccess: true, payload: payload as T, error: SessionParseError.None };
}

function payloadFail<T>(
  error: Exclude<SessionParseError, typeof SessionParseError.None>,
): PayloadReadResult<T> {
  return { isSuccess: false, payload: undefined, error };
}
