import { describe, it, expect, afterEach } from 'vitest';
import { WorkloadSessionClient } from '../src/session/WorkloadSessionClient.js';
import { SessionFrameType } from '../src/session/types.js';
import { SessionDataKind } from '../src/session/SessionDataKind.js';
import { MAX_FRAME_BYTES, SessionProtocol, SnapshotEntryTooLargeError } from '../src/session/SessionProtocol.js';
import type {
  AdapterHealthMessage,
  AdapterCommand,
  AdapterCommandResponse,
  SnapshotPayload,
} from '../src/session/types.js';
import type { WorkloadSessionOwner } from '../src/session/owner.js';
import {
  MockGatewayFactory,
  ManualDelays,
  waitFor,
  fireUntil,
  tick,
  type MockGatewayOptions,
} from './helpers/mockGateway.js';

const SERVER_PROTOCOL = { version: '1', minSupported: '1' };

function defaultOptions(overrides: Partial<MockGatewayOptions> = {}): MockGatewayOptions {
  return { serverProtocol: SERVER_PROTOCOL, heartbeatSeconds: 25, ...overrides };
}

class RecordingOwner implements WorkloadSessionOwner {
  snapshotCalls = 0;
  commands: AdapterCommand[] = [];
  respondWith: (c: AdapterCommand) => AdapterCommandResponse = (c) => ({
    correlationId: c.correlationId,
    success: true,
    ...(c.payloadJson !== undefined ? { payloadJson: c.payloadJson } : {}),
  });
  throwOnCommand = false;

  constructor(private snapshotValue: SnapshotPayload = { devices: [], states: [] }) {}

  buildSnapshot(): SnapshotPayload {
    this.snapshotCalls++;
    return this.snapshotValue;
  }

  handleCommand(command: AdapterCommand): AdapterCommandResponse {
    this.commands.push(command);
    if (this.throwOnCommand) {
      throw new Error('boom');
    }
    return this.respondWith(command);
  }
}

const clients: WorkloadSessionClient[] = [];
function track(c: WorkloadSessionClient): WorkloadSessionClient {
  clients.push(c);
  return c;
}
afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.stop().catch(() => undefined)));
});

function baseOptions(factory: MockGatewayFactory, owner: WorkloadSessionOwner, delays: ManualDelays) {
  return {
    gatewayUrl: 'ws://mock/ws/workloads/inst-1',
    token: 'rwt_test',
    instanceId: 'inst-1',
    appVersion: '1.2.3',
    specHash: 'spec-hash',
    owner,
    transportFactory: factory,
    delay: delays.delay,
    heartbeatDelay: delays.delay,
    backoffSample: () => 0,
  };
}

describe('HELLO handshake', () => {
  it('sends HELLO first with instance/appVersion/specHash/protocol/apiSchema', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient({ ...baseOptions(factory, owner, delays), apiSchema: 'schema-v1' }));
    client.start();

    await waitFor(() => (factory.current?.frames(SessionFrameType.Snapshot).length ?? 0) > 0);
    const hello = factory.current!.received[0]!;
    expect(hello.type).toBe(SessionFrameType.Hello);
    expect(hello.payload).toEqual({
      instanceId: 'inst-1',
      appVersion: '1.2.3',
      specHash: 'spec-hash',
      protocol: { version: '1', minSupported: '1' },
      apiSchema: 'schema-v1',
    });
  });

  it('omits apiSchema from HELLO when not configured', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const client = track(new WorkloadSessionClient(baseOptions(factory, new RecordingOwner(), new ManualDelays())));
    client.start();
    await waitFor(() => (factory.current?.received.length ?? 0) > 0);
    const wire = JSON.parse(SessionProtocol.serialize(factory.current!.received[0]!));
    expect('apiSchema' in wire.payload).toBe(false);
  });

  it('a failed connect advances backoff and retries (no snapshot on that attempt)', async () => {
    const factory = new MockGatewayFactory((attempt) => defaultOptions({ failConnect: attempt === 0 }));
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();

    await waitFor(() => delays.pendingCount > 0);
    expect(factory.connections.length).toBe(1);
    delays.fireNext();
    await waitFor(() => owner.snapshotCalls === 1);
    expect(factory.connections.length).toBe(2);
  });
});

describe('snapshot-before-DATA on connect AND reconnect', () => {
  it('emits SNAPSHOT before any DATA on the first connect', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner({ devices: [{ externalId: 'd1', vendor: 'acme' }], states: [] });
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    client.publishState({ externalId: 'd1', telemetry: { on: true } });
    await waitFor(() => (factory.current?.frames(SessionFrameType.Data).length ?? 0) > 0);

    const types = factory.current!.received.map((f) => f.type);
    const snapIdx = types.indexOf(SessionFrameType.Snapshot);
    const dataIdx = types.indexOf(SessionFrameType.Data);
    expect(snapIdx).toBeGreaterThanOrEqual(0);
    expect(dataIdx).toBeGreaterThan(snapIdx);
  });

  it('re-snapshots before DATA on every reconnect and drops pre-disconnect queued DATA', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);
    const firstConn = factory.current!;

    firstConn.serverDisconnect();
    client.publishState({ externalId: 'd1', telemetry: { stale: true } });

    await fireUntil(delays, () => owner.snapshotCalls === 2);
    const secondConn = factory.current!;
    expect(secondConn).not.toBe(firstConn);

    const secondTypes = secondConn.received.map((f) => f.type);
    expect(secondTypes[0]).toBe(SessionFrameType.Hello);
    expect(secondTypes[1]).toBe(SessionFrameType.Snapshot);
    expect(secondConn.frames(SessionFrameType.Data).length).toBe(0);
  });
});

describe('a snapshot above the gateway frame cap', () => {
  it('goes out as several SNAPSHOT frames under the cap, all before any DATA', async () => {
    const devices = Array.from({ length: 1500 }, (_, i) => ({
      externalId: `dev-${i}`,
      vendor: 'acme',
      metadata: { blob: 'x'.repeat(1000) },
    }));
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner({ devices, states: [] });
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    client.publishState({ externalId: 'dev-1', telemetry: { on: true } });
    await waitFor(() => (factory.current?.frames(SessionFrameType.Data).length ?? 0) > 0);

    const snapshots = factory.current!.frames(SessionFrameType.Snapshot);
    expect(snapshots.length).toBeGreaterThan(1);
    for (const frame of snapshots) {
      expect(SessionProtocol.serializeToUtf8Bytes(frame).length).toBeLessThanOrEqual(MAX_FRAME_BYTES);
    }
    expect(snapshots.flatMap((f) => (f.payload as SnapshotPayload).devices)).toEqual(devices);
    const types = factory.current!.received.map((f) => f.type);
    expect(types.lastIndexOf(SessionFrameType.Snapshot)).toBeLessThan(types.indexOf(SessionFrameType.Data));
  });

  it('fails the session loudly and sends no snapshot when one entry cannot fit a frame', async () => {
    const faults: unknown[] = [];
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner({
      devices: [{ externalId: 'huge', vendor: 'acme', metadata: { blob: 'x'.repeat(MAX_FRAME_BYTES) } }],
      states: [],
    });
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient({
      ...baseOptions(factory, owner, delays),
      observer: { onSessionFaulted: (err) => faults.push(err) },
    }));
    client.start();

    await waitFor(() => faults.length === 1);
    expect(faults[0]).toBeInstanceOf(SnapshotEntryTooLargeError);
    expect(factory.current!.frames(SessionFrameType.Snapshot)).toHaveLength(0);
  });
});

describe('DATA frames carry the right dataKind', () => {
  it('stamps state/discovered/health kinds', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    client.publishState({ externalId: 'd1', telemetry: {} });
    client.publishDiscovered({ externalId: 'd1', vendor: 'acme' });
    client.publishHealth({ adapterType: 'echo', instanceId: 'inst-1', status: 'Online', version: '1', capabilities: [] });

    await waitFor(() => factory.current!.frames(SessionFrameType.Data).length === 3);
    const kinds = factory.current!.frames(SessionFrameType.Data).map((f) => f.dataKind);
    expect(kinds).toEqual([SessionDataKind.State, SessionDataKind.Discovered, SessionDataKind.Health]);
  });
});

describe('heartbeat', () => {
  it('self-heartbeats at the negotiated cadence and responds to server heartbeats', async () => {
    const factory = new MockGatewayFactory(defaultOptions({ heartbeatSeconds: 25 }));
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    await waitFor(() => delays.pendingMs.includes(25000));
    delays.fireAll();
    await waitFor(() => factory.current!.frames(SessionFrameType.Heartbeat).length >= 1);

    const before = factory.current!.frames(SessionFrameType.Heartbeat).length;
    factory.current!.serverHeartbeat();
    await waitFor(() => factory.current!.frames(SessionFrameType.Heartbeat).length === before + 1);
  });

  it('clamps a non-positive negotiated heartbeat to the default cadence', async () => {
    const factory = new MockGatewayFactory(defaultOptions({ heartbeatSeconds: 0 }));
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);
    await waitFor(() => delays.pendingMs.includes(30000));
  });
});

describe('command → commandResponse round-trip + de-dupe', () => {
  it('acks, handles, and responds to a command', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    const cmdId = factory.current!.serverCommand({ commandKind: 'echo', correlationId: 'corr-1', payloadJson: '{"x":1}' });
    await waitFor(() => factory.current!.frames(SessionFrameType.CommandResponse).length === 1);

    const acks = factory.current!.frames(SessionFrameType.Ack).map((f) => (f.payload as { ackedMessageId: string }).ackedMessageId);
    expect(acks).toContain(cmdId);
    expect(owner.commands).toHaveLength(1);
    const resp = factory.current!.frames(SessionFrameType.CommandResponse)[0]!.payload as AdapterCommandResponse;
    expect(resp.correlationId).toBe('corr-1');
    expect(resp.success).toBe(true);
  });

  it('de-dupes a redelivered command (acks twice, handles once)', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    const cmdEnv = SessionProtocol.createCommand({ commandKind: 'echo', correlationId: 'corr-2' });
    factory.current!.serverResend(cmdEnv);
    await waitFor(() => owner.commands.length === 1);
    factory.current!.serverResend(cmdEnv);
    await tick(5);

    expect(owner.commands).toHaveLength(1);
    const acksForCmd = factory.current!
      .frames(SessionFrameType.Ack)
      .filter((f) => (f.payload as { ackedMessageId: string }).ackedMessageId === cmdEnv.messageId);
    expect(acksForCmd.length).toBe(2);
  });

  it('surfaces a throwing handler as an unsuccessful handler_error response', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    owner.throwOnCommand = true;
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    factory.current!.serverCommand({ commandKind: 'boom', correlationId: 'corr-3' });
    await waitFor(() => factory.current!.frames(SessionFrameType.CommandResponse).length === 1);
    const resp = factory.current!.frames(SessionFrameType.CommandResponse)[0]!.payload as AdapterCommandResponse;
    expect(resp.success).toBe(false);
    expect(resp.errorCode).toBe('handler_error');
    expect(resp.correlationId).toBe('corr-3');
  });
});

describe('reauth + close drive a reconnect', () => {
  it('reauth tears the session down and reconnects (no in-band HELLO on the live socket)', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    let reauthReason: string | undefined = 'unset';
    const client = track(
      new WorkloadSessionClient({
        ...baseOptions(factory, owner, delays),
        observer: { onReauthRequested: (r) => (reauthReason = r) },
      }),
    );
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);
    const firstConn = factory.current!;

    firstConn.serverReauth('near-expiry');
    await fireUntil(delays, () => owner.snapshotCalls === 2);
    expect(reauthReason).toBe('near-expiry');
    expect(factory.connections.length).toBe(2);
    expect(firstConn.frames(SessionFrameType.Hello).length).toBe(1);
  });

  it('a server CLOSE frame reconnects', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    let closeReason: string | undefined = 'unset';
    const client = track(
      new WorkloadSessionClient({
        ...baseOptions(factory, owner, delays),
        observer: { onServerClose: (r) => (closeReason = r) },
      }),
    );
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);
    factory.current!.serverClose('bye');
    await fireUntil(delays, () => owner.snapshotCalls === 2);
    expect(closeReason).toBe('bye');
  });
});

describe('bounded outbound queue drop-on-full', () => {
  it('drops the newest publish when the queue is full', async () => {
    const factory = new MockGatewayFactory(defaultOptions({ failConnect: true }));
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(
      new WorkloadSessionClient({ ...baseOptions(factory, owner, delays), outboundCapacity: 3 }),
    );
    client.start();
    await waitFor(() => delays.pendingCount > 0);

    expect(client.publishState({ externalId: 'a', telemetry: {} })).toBe(true);
    expect(client.publishState({ externalId: 'b', telemetry: {} })).toBe(true);
    expect(client.publishState({ externalId: 'c', telemetry: {} })).toBe(true);
    expect(client.publishState({ externalId: 'd', telemetry: {} })).toBe(false);
  });

  const health: AdapterHealthMessage = { adapterType: 'echo', instanceId: 'inst-1', status: 'Online', version: '1', capabilities: [] };

  async function overflowAndRepair(healthAt: 'never' | 'first' | 'dropped') {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(
      new WorkloadSessionClient({ ...baseOptions(factory, owner, delays), outboundCapacity: 2 }),
    );
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    const published = [
      healthAt === 'first' ? client.publishHealth(health) : client.publishState({ externalId: 'z', telemetry: { on: true } }),
      client.publishState({ externalId: 'a', telemetry: { on: true } }),
      healthAt === 'dropped' ? client.publishHealth(health) : client.publishState({ externalId: 'b', telemetry: { on: true } }),
    ];
    await waitFor(() => (factory.current?.frames(SessionFrameType.Snapshot).length ?? 0) === 2);
    expect(client.publishState({ externalId: 'after-repair', telemetry: { on: true } })).toBe(true);
    await waitFor(() =>
      factory.current!.frames(SessionFrameType.Data).some((f) => (f.payload as { externalId?: string }).externalId === 'after-repair'),
    );

    const sent = factory.current!.received
      .filter((f) => f.type === SessionFrameType.Data || f.type === SessionFrameType.Snapshot)
      .map((f) => (f.type === SessionFrameType.Data ? f.dataKind : f.type));
    return { published, sent, snapshotCalls: owner.snapshotCalls };
  }

  it('repairs a drop on a live session with a fresh snapshot and the last health once the backlog drains', async () => {
    const { published, sent, snapshotCalls } = await overflowAndRepair('first');

    expect(published).toEqual([true, true, false]);
    expect(snapshotCalls).toBe(2);
    expect(sent).toEqual([SessionFrameType.Snapshot, 'health', 'state', SessionFrameType.Snapshot, 'health', 'state']);
  });

  it('sends no health with a repair when the adapter never published one', async () => {
    const { published, sent } = await overflowAndRepair('never');

    expect(published).toEqual([true, true, false]);
    expect(sent).toEqual([SessionFrameType.Snapshot, 'state', 'state', SessionFrameType.Snapshot, 'state']);
  });

  it('re-sends a health frame the full queue dropped after the repair snapshot', async () => {
    const { published, sent } = await overflowAndRepair('dropped');

    expect(published).toEqual([true, true, false]);
    expect(sent).toEqual([SessionFrameType.Snapshot, 'state', 'state', SessionFrameType.Snapshot, 'health', 'state']);
  });

  it('sends the last health after the connect snapshot when the queue that held it was cleared', async () => {
    const factory = new MockGatewayFactory((attempt) => defaultOptions({ failConnect: attempt === 0 }));
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => delays.pendingCount > 0);

    expect(client.publishHealth(health)).toBe(true);
    delays.fireNext();
    await waitFor(() => (factory.current?.frames(SessionFrameType.Data).length ?? 0) === 1);

    const sent = factory.current!.received
      .filter((f) => f.type === SessionFrameType.Data || f.type === SessionFrameType.Snapshot)
      .map((f) => (f.type === SessionFrameType.Data ? f.dataKind : f.type));
    expect(sent).toEqual([SessionFrameType.Snapshot, 'health']);
  });
});

describe('private data kinds', () => {
  const kind = 'acme.radio-health';

  function privatePings(factory: MockGatewayFactory): string[] {
    return factory.current!.frames(SessionFrameType.Data)
      .filter((f) => f.dataKind === kind)
      .map((f) => (f.payload as { ping: string }).ping);
  }

  function sentKinds(factory: MockGatewayFactory): (string | undefined)[] {
    return factory.current!.received
      .filter((f) => f.type === SessionFrameType.Data || f.type === SessionFrameType.Snapshot)
      .map((f) => (f.type === SessionFrameType.Data ? f.dataKind : f.type));
  }

  function rePublishingClient(factory: MockGatewayFactory, owner: RecordingOwner, delays: ManualDelays, outboundCapacity?: number) {
    let snapshots = 0;
    const holder: { client?: WorkloadSessionClient } = {};
    holder.client = track(
      new WorkloadSessionClient({
        ...baseOptions(factory, owner, delays),
        ...(outboundCapacity !== undefined ? { outboundCapacity } : {}),
        observer: { onSnapshotSent: () => holder.client!.publishData({ ping: `current-${++snapshots}` }, kind) },
      }),
    );
    return holder.client;
  }

  it('reaches the session after the snapshot with its kind and payload', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    expect(client.publishData({ ping: 'live' }, kind)).toBe(true);
    await waitFor(() => privatePings(factory).length === 1);

    expect(privatePings(factory)).toEqual(['live']);
    expect(sentKinds(factory)).toEqual([SessionFrameType.Snapshot, kind]);
  });

  it.each(['state', 'discovered', 'health', 'snapshot', '', '  '])('refuses the reserved or blank kind %j', (reserved) => {
    const client = track(new WorkloadSessionClient(baseOptions(new MockGatewayFactory(defaultOptions()), new RecordingOwner(), new ManualDelays())));

    expect(() => client.publishData({ ping: 'refused' }, reserved)).toThrow(RangeError);
    expect(client.publishData({ ping: 'control' }, kind)).toBe(true);
  });

  it('sends a frame at the gateway frame limit and refuses one a byte over it', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    const overhead = SessionProtocol.serializeToUtf8Bytes(SessionProtocol.createData({ ping: '' }, kind)).length;
    const atLimit = 'x'.repeat(MAX_FRAME_BYTES - overhead);
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    expect(() => client.publishData({ ping: `${atLimit}x` }, kind)).toThrow(RangeError);
    expect(client.publishData({ ping: atLimit }, kind)).toBe(true);
    await waitFor(() => privatePings(factory).length === 1);

    expect(privatePings(factory)).toEqual([atLimit]);
  });

  it('sends the frame as checked when the caller mutates the payload afterwards', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(new WorkloadSessionClient(baseOptions(factory, owner, delays)));
    client.start();
    await waitFor(() => owner.snapshotCalls === 1);

    const payload = { ping: 'checked' };
    expect(client.publishData(payload, kind)).toBe(true);
    payload.ping = 'x'.repeat(MAX_FRAME_BYTES);
    await waitFor(() => privatePings(factory).length === 1);

    expect(privatePings(factory)).toEqual(['checked']);
  });

  it('discards a frame published before the session and sends what the owner re-publishes after the connect snapshot', async () => {
    const factory = new MockGatewayFactory((attempt) => defaultOptions({ failConnect: attempt === 0 }));
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = rePublishingClient(factory, owner, delays);
    client.start();
    await waitFor(() => delays.pendingCount > 0);

    expect(client.publishData({ ping: 'stale' }, kind)).toBe(true);
    delays.fireNext();
    await waitFor(() => (factory.current?.frames(SessionFrameType.Data).length ?? 0) === 1);

    expect(privatePings(factory)).toEqual(['current-1']);
    expect(sentKinds(factory)).toEqual([SessionFrameType.Snapshot, kind]);
  });

  it('reports a frame the full queue dropped, never re-sends it, and sends what the owner re-publishes after the repair snapshot', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = rePublishingClient(factory, owner, delays, 2);
    client.start();
    await waitFor(() => privatePings(factory).includes('current-1'));

    const published = [
      client.publishData({ ping: 'a' }, kind),
      client.publishData({ ping: 'b' }, kind),
      client.publishData({ ping: 'dropped' }, kind),
    ];
    await waitFor(() => privatePings(factory).includes('current-2'));

    expect(published).toEqual([true, true, false]);
    expect(privatePings(factory)).toEqual(['current-1', 'a', 'b', 'current-2']);
    expect(sentKinds(factory)).toEqual([SessionFrameType.Snapshot, kind, kind, kind, SessionFrameType.Snapshot, kind]);
  });
});

describe('backoff schedule (injected sample + delay)', () => {
  it('schedules delays within the doubling ceilings across consecutive failed connects', async () => {
    const factory = new MockGatewayFactory(defaultOptions({ failConnect: true }));
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const client = track(
      new WorkloadSessionClient({
        ...baseOptions(factory, owner, delays),
        backoffSample: () => 1,
        backoffBaseMs: 500,
        backoffMaxMs: 30_000,
      }),
    );
    client.start();

    const seen: number[] = [];
    for (let i = 0; i < 4; i++) {
      await waitFor(() => delays.pendingCount > 0);
      seen.push(Math.round(delays.pendingMs[0]!));
      delays.fireNext();
    }
    expect(seen[0]).toBeLessThanOrEqual(500);
    expect(seen[1]).toBeGreaterThan(500);
    expect(seen[1]).toBeLessThanOrEqual(1000);
    expect(seen[2]).toBeGreaterThan(1000);
    expect(seen[2]).toBeLessThanOrEqual(2000);
    expect(seen[3]).toBeGreaterThan(2000);
    expect(seen[3]).toBeLessThanOrEqual(4000);
  });

  type SessionEnding = 'drop' | 'close-frame' | 'reauth-frame';

  async function attemptsAfterSessionsLasting(sessionMs: number, ending: SessionEnding = 'drop'): Promise<number[]> {
    const factory = new MockGatewayFactory(defaultOptions());
    const owner = new RecordingOwner();
    const delays = new ManualDelays();
    const attempts: number[] = [];
    let clock = 0;
    const client = track(
      new WorkloadSessionClient({
        ...baseOptions(factory, owner, delays),
        backoffMaxMs: 30_000,
        now: () => clock,
        observer: { onReconnectScheduled: (attempt) => attempts.push(attempt) },
      }),
    );
    client.start();
    for (let session = 1; session <= 3; session++) {
      await waitFor(() => owner.snapshotCalls === session);
      clock += sessionMs;
      if (ending === 'close-frame') {
        factory.current!.serverClose('reconnect for a fresh snapshot');
      } else if (ending === 'reauth-frame') {
        factory.current!.serverReauth('token near expiry');
      } else {
        factory.current!.serverDisconnect();
      }
      await waitFor(() => attempts.length === session && delays.pendingCount === 1);
      delays.fireNext();
    }
    return attempts;
  }

  it('resets backoff after a session that served for the backoff cap so a later drop retries promptly', async () => {
    expect(await attemptsAfterSessionsLasting(30_000)).toEqual([1, 1, 1]);
  });

  it('keeps climbing the backoff when each session drops right after it opens', async () => {
    expect(await attemptsAfterSessionsLasting(1_000)).toEqual([1, 2, 3]);
  });

  it('resets the backoff when the gateway ends a session with a CLOSE frame', async () => {
    expect(await attemptsAfterSessionsLasting(1_000, 'close-frame')).toEqual([1, 1, 1]);
  });

  it('keeps climbing the backoff when the gateway ends each short session with a REAUTH frame', async () => {
    expect(await attemptsAfterSessionsLasting(1_000, 'reauth-frame')).toEqual([1, 2, 3]);
  });

  it('keeps climbing the backoff when the gateway answers the hello with a CLOSE frame instead of a hello-ack', async () => {
    const factory = new MockGatewayFactory({ ...defaultOptions(), autoAckHello: false });
    const delays = new ManualDelays();
    const attempts: number[] = [];
    const client = track(
      new WorkloadSessionClient({
        ...baseOptions(factory, new RecordingOwner(), delays),
        backoffMaxMs: 30_000,
        observer: { onReconnectScheduled: (attempt) => attempts.push(attempt) },
      }),
    );
    client.start();
    for (let connection = 1; connection <= 3; connection++) {
      await waitFor(
        () => factory.connections.length === connection && factory.current!.acceptedHello !== undefined,
      );
      factory.current!.serverClose('fenced');
      await waitFor(() => attempts.length === connection && delays.pendingCount === 1);
      delays.fireNext();
    }
    expect(attempts).toEqual([1, 2, 3]);
  });
});

describe('lifecycle', () => {
  it('start twice throws; stop is idempotent', async () => {
    const factory = new MockGatewayFactory(defaultOptions());
    const client = track(new WorkloadSessionClient(baseOptions(factory, new RecordingOwner(), new ManualDelays())));
    client.start();
    expect(() => client.start()).toThrow();
    await client.stop();
    await client.stop();
  });
});
