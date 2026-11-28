import { describe, it, expect } from 'vitest';
import { SessionProtocol, SnapshotEntryTooLargeError } from '../src/session/SessionProtocol.js';
import { SessionEnvelope, SessionParseError } from '../src/session/SessionEnvelope.js';
import { SessionDataKind } from '../src/session/SessionDataKind.js';
import {
  SessionFrameType,
  type HelloFrame,
  type DeviceStateMessage,
  type DiscoveredDeviceMessage,
  type AdapterHealthMessage,
  type AdapterCommandResponse,
  type SnapshotPayload,
} from '../src/session/types.js';

describe('SessionProtocol construction', () => {
  it('creates a hello envelope with a fresh messageId and no dataKind', () => {
    const hello: HelloFrame = {
      instanceId: 'inst-1',
      appVersion: '1.2.3',
      specHash: 'abc',
      protocol: { version: '1', minSupported: '1' },
    };
    const env = SessionProtocol.createHello(hello);
    expect(env.type).toBe(SessionFrameType.Hello);
    expect(env.messageId).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/);
    expect(env.dataKind).toBeUndefined();
    expect(env.payload).toEqual(hello);
  });

  it('stamps dataKind=state on a device-state DATA frame', () => {
    const state: DeviceStateMessage = { externalId: 'd1', telemetry: { on: true } };
    const env = SessionProtocol.createDataState(state);
    expect(env.type).toBe(SessionFrameType.Data);
    expect(env.dataKind).toBe(SessionDataKind.State);
  });

  it('stamps dataKind=discovered on a discovered-device DATA frame', () => {
    const d: DiscoveredDeviceMessage = { externalId: 'd1', vendor: 'acme' };
    const env = SessionProtocol.createDataDiscovered(d);
    expect(env.dataKind).toBe(SessionDataKind.Discovered);
  });

  it('stamps dataKind=health on an adapter-health DATA frame', () => {
    const h: AdapterHealthMessage = {
      adapterType: 'echo',
      instanceId: 'inst-1',
      status: 'Online',
      version: '1',
      capabilities: ['echo'],
    };
    const env = SessionProtocol.createDataHealth(h);
    expect(env.dataKind).toBe(SessionDataKind.Health);
  });

  it('creates a payload-less heartbeat envelope', () => {
    const env = SessionProtocol.createHeartbeat();
    expect(env.type).toBe(SessionFrameType.Heartbeat);
    expect(env.payload).toBeUndefined();
  });

  it('generates a distinct messageId per frame', () => {
    const a = SessionProtocol.createHeartbeat();
    const b = SessionProtocol.createHeartbeat();
    expect(a.messageId).not.toBe(b.messageId);
  });
});

describe('SessionProtocol wire serialization (.NET byte-compat)', () => {
  it('serializes hello as {messageId,type:"hello",payload:{...}} with a nested camelCase protocol', () => {
    const hello: HelloFrame = {
      instanceId: 'inst-1',
      appVersion: '1.2.3',
      specHash: 'abc',
      protocol: { version: '1', minSupported: '1' },
    };
    const env = SessionProtocol.createHello(hello);
    const wire = JSON.parse(SessionProtocol.serialize(env));

    expect(Object.keys(wire).sort()).toEqual(['messageId', 'payload', 'type']);
    expect(wire.type).toBe('hello');
    expect(wire.payload).toEqual({
      instanceId: 'inst-1',
      appVersion: '1.2.3',
      specHash: 'abc',
      protocol: { version: '1', minSupported: '1' },
    });
    expect('apiSchema' in wire.payload).toBe(false);
  });

  it('serializes a DATA(state) frame with type:"data" and dataKind:"state" as a camelCase name (never an integer)', () => {
    const state: DeviceStateMessage = { externalId: 'd1', telemetry: { level: 42 } };
    const env = SessionProtocol.createDataState(state);
    const wire = JSON.parse(SessionProtocol.serialize(env));

    expect(wire.type).toBe('data');
    expect(wire.dataKind).toBe('state');
    expect(typeof wire.dataKind).toBe('string');
    expect(wire.payload).toEqual({ externalId: 'd1', telemetry: { level: 42 } });
    expect('signalQuality' in wire.payload).toBe(false);
  });

  it('omits dataKind from the wire for non-DATA frames', () => {
    const wire = JSON.parse(SessionProtocol.serialize(SessionProtocol.createHeartbeat()));
    expect('dataKind' in wire).toBe(false);
  });

  it('serializes an ack as {messageId,type:"ack",payload:{ackedMessageId}}', () => {
    const wire = JSON.parse(SessionProtocol.serialize(SessionProtocol.createAck('orig-123')));
    expect(wire.type).toBe('ack');
    expect(wire.payload).toEqual({ ackedMessageId: 'orig-123' });
  });

  it('serializes a commandResponse with a GUID-string correlationId', () => {
    const resp: AdapterCommandResponse = { correlationId: '11111111-2222-3333-4444-555555555555', success: true };
    const wire = JSON.parse(SessionProtocol.serialize(SessionProtocol.createCommandResponse(resp)));
    expect(wire.type).toBe('commandResponse');
    expect(wire.payload.correlationId).toBe('11111111-2222-3333-4444-555555555555');
    expect(wire.payload.success).toBe(true);
    expect('errorCode' in wire.payload).toBe(false);
  });

  it('serializes a snapshot with devices + states arrays', () => {
    const snap: SnapshotPayload = {
      devices: [{ externalId: 'd1', vendor: 'acme' }],
      states: [{ externalId: 'd1', telemetry: { on: false } }],
    };
    const wire = JSON.parse(SessionProtocol.serialize(SessionProtocol.createSnapshot(snap)));
    expect(wire.type).toBe('snapshot');
    expect(wire.payload.devices).toHaveLength(1);
    expect(wire.payload.states).toHaveLength(1);
  });
});

describe('SessionProtocol.parse (never throws)', () => {
  it('parses a well-formed hello frame', () => {
    const raw = JSON.stringify({ messageId: 'm1', type: 'hello', payload: { instanceId: 'x' } });
    const res = SessionProtocol.parse(raw);
    expect(res.isSuccess).toBe(true);
    expect(res.envelope?.messageId).toBe('m1');
    expect(res.envelope?.type).toBe(SessionFrameType.Hello);
  });

  it('reads dataKind off a DATA frame', () => {
    const raw = JSON.stringify({ messageId: 'm1', type: 'data', dataKind: 'discovered', payload: { externalId: 'd' } });
    const res = SessionProtocol.parse(raw);
    expect(res.envelope?.dataKind).toBe(SessionDataKind.Discovered);
  });

  it('ignores dataKind on a non-DATA frame', () => {
    const raw = JSON.stringify({ messageId: 'm1', type: 'ack', dataKind: 'state', payload: { ackedMessageId: 'z' } });
    const res = SessionProtocol.parse(raw);
    expect(res.envelope?.dataKind).toBeUndefined();
  });

  it('retains a downstream/unknown dataKind verbatim (OPEN discriminator)', () => {
    const raw = JSON.stringify({ messageId: 'm1', type: 'data', dataKind: 'matterThreadStatus', payload: {} });
    const res = SessionProtocol.parse(raw);
    expect(res.isSuccess).toBe(true);
    expect(res.envelope?.dataKind).toBe('matterThreadStatus');
  });

  it('rejects a numeric dataKind string (never binds an ordinal)', () => {
    const raw = JSON.stringify({ messageId: 'm1', type: 'data', dataKind: '0', payload: {} });
    const res = SessionProtocol.parse(raw);
    expect(res.envelope?.dataKind).toBeUndefined();
  });

  it('fails on malformed JSON without throwing', () => {
    const res = SessionProtocol.parse('{ not json');
    expect(res.isSuccess).toBe(false);
    expect(res.error).toBe(SessionParseError.MalformedJson);
  });

  it('fails on a missing messageId', () => {
    const res = SessionProtocol.parse(JSON.stringify({ type: 'heartbeat' }));
    expect(res.error).toBe(SessionParseError.MissingMessageId);
  });

  it('fails on an empty messageId', () => {
    const res = SessionProtocol.parse(JSON.stringify({ messageId: '', type: 'heartbeat' }));
    expect(res.error).toBe(SessionParseError.MissingMessageId);
  });

  it('fails on an unknown frame type', () => {
    const res = SessionProtocol.parse(JSON.stringify({ messageId: 'm', type: 'bogus' }));
    expect(res.error).toBe(SessionParseError.UnknownFrameType);
  });

  it('rejects a numeric frame-type string (never binds an ordinal)', () => {
    const res = SessionProtocol.parse(JSON.stringify({ messageId: 'm', type: '7' }));
    expect(res.error).toBe(SessionParseError.UnknownFrameType);
  });

  it('accepts a case-insensitive frame type name', () => {
    const res = SessionProtocol.parse(JSON.stringify({ messageId: 'm', type: 'HelloAck' }));
    expect(res.isSuccess).toBe(true);
    expect(res.envelope?.type).toBe(SessionFrameType.HelloAck);
  });

  it('parses UTF-8 bytes', () => {
    const bytes = SessionProtocol.serializeToUtf8Bytes(SessionProtocol.createHeartbeat());
    const res = SessionProtocol.parseBytes(bytes);
    expect(res.isSuccess).toBe(true);
    expect(res.envelope?.type).toBe(SessionFrameType.Heartbeat);
  });
});

describe('SessionProtocol.tryReadPayload (never throws)', () => {
  function envelopeFrom(o: unknown): SessionEnvelope {
    const res = SessionProtocol.parse(JSON.stringify(o));
    if (!res.isSuccess) throw new Error('setup parse failed');
    return res.envelope;
  }

  it('reads a HelloAck payload off a helloAck frame', () => {
    const env = envelopeFrom({ messageId: 'm', type: 'helloAck', payload: { protocol: { version: '1', minSupported: '1' }, heartbeatSeconds: 25 } });
    const read = SessionProtocol.tryReadHelloAck(env);
    expect(read.isSuccess).toBe(true);
    expect(read.payload?.heartbeatSeconds).toBe(25);
  });

  it('reads a command payload off a command frame', () => {
    const env = envelopeFrom({ messageId: 'm', type: 'command', payload: { commandKind: 'echo', correlationId: 'c1' } });
    const read = SessionProtocol.tryReadCommand(env);
    expect(read.payload?.commandKind).toBe('echo');
  });

  it('fails to read a command payload off a helloAck frame (frame/type mismatch)', () => {
    const env = envelopeFrom({ messageId: 'm', type: 'helloAck', payload: { heartbeatSeconds: 1 } });
    const read = SessionProtocol.tryReadCommand(env);
    expect(read.isSuccess).toBe(false);
    expect(read.error).toBe(SessionParseError.PayloadTypeMismatch);
  });

  it('fails to read a payload from a payload-less frame', () => {
    const env = envelopeFrom({ messageId: 'm', type: 'heartbeat' });
    const read = SessionProtocol.tryReadHelloAck(env);
    expect(read.isSuccess).toBe(false);
  });
});

describe('SessionProtocol.createSnapshotFrames', () => {
  const device = (i: number, padding: number): DiscoveredDeviceMessage => ({
    externalId: `dev-${i}`,
    vendor: 'acme',
    metadata: { blob: 'x'.repeat(padding) },
  });
  const state = (i: number): DeviceStateMessage => ({ externalId: `dev-${i}`, telemetry: { on: i % 2 === 0 } });
  const bytes = (env: unknown) => SessionProtocol.serializeToUtf8Bytes(env as never).length;

  it('keeps a snapshot that fits in one frame', () => {
    const snapshot: SnapshotPayload = { devices: [device(1, 10)], states: [state(1)] };

    const frames = SessionProtocol.createSnapshotFrames(snapshot);

    expect(frames).toHaveLength(1);
    expect(frames[0]!.payload).toEqual(snapshot);
  });

  it('sends one frame for an empty snapshot', () => {
    const frames = SessionProtocol.createSnapshotFrames({ devices: [], states: [] });

    expect(frames).toHaveLength(1);
    expect(frames[0]!.payload).toEqual({ devices: [], states: [] });
  });

  it('splits a large snapshot into frames under the cap that together carry every entry in order', () => {
    const devices = Array.from({ length: 40 }, (_, i) => device(i, 900));
    const states = Array.from({ length: 40 }, (_, i) => state(i));
    const cap = 8 * 1024;

    const frames = SessionProtocol.createSnapshotFrames({ devices, states }, cap);

    expect(frames.length).toBeGreaterThan(1);
    for (const frame of frames) {
      expect(frame.type).toBe(SessionFrameType.Snapshot);
      expect(bytes(frame)).toBeLessThanOrEqual(cap);
    }
    const payloads = frames.map((f) => f.payload as SnapshotPayload);
    expect(payloads.flatMap((p) => p.devices)).toEqual(devices);
    expect(payloads.flatMap((p) => p.states)).toEqual(states);
    expect(new Set(frames.map((f) => f.messageId)).size).toBe(frames.length);
  });

  it('fills a frame up to exactly the cap', () => {
    const devices = [device(1, 100), device(2, 100)];
    const exact = bytes(SessionProtocol.createSnapshot({ devices, states: [] }));

    expect(SessionProtocol.createSnapshotFrames({ devices, states: [] }, exact)).toHaveLength(1);
    expect(SessionProtocol.createSnapshotFrames({ devices, states: [] }, exact - 1)).toHaveLength(2);
  });

  it('refuses an entry that cannot fit a frame alone, naming it', () => {
    const snapshot: SnapshotPayload = { devices: [device(0, 10)], states: [] };
    snapshot.devices.push(device(1, 5000));

    let thrown: unknown;
    try {
      SessionProtocol.createSnapshotFrames(snapshot, 4096);
    } catch (err) {
      thrown = err;
    }

    expect(thrown).toBeInstanceOf(SnapshotEntryTooLargeError);
    expect(thrown).toMatchObject({ section: 'devices', index: 1, maxFrameBytes: 4096 });
  });
});
