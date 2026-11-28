import { describe, it, expect } from 'vitest';
import { SessionProtocol } from '../src/session/SessionProtocol.js';
import { SessionParseError } from '../src/session/SessionEnvelope.js';
import { SessionDataKind } from '../src/session/SessionDataKind.js';
import { SessionFrameType, SESSION_FRAME_TYPES } from '../src/session/types.js';

describe('SessionDataKind is OPEN / extensible', () => {
  it('exposes the three well-known kinds as stable camelCase strings', () => {
    expect(SessionDataKind.State).toBe('state');
    expect(SessionDataKind.Discovered).toBe('discovered');
    expect(SessionDataKind.Health).toBe('health');
  });

  it('createData stamps an ARBITRARY dataKind on a DATA frame', () => {
    const env = SessionProtocol.createData({ externalId: 'd1' }, 'matterThreadStatus');
    expect(env.type).toBe(SessionFrameType.Data);
    expect(env.dataKind).toBe('matterThreadStatus');

    const wire = JSON.parse(SessionProtocol.serialize(env));
    expect(wire.dataKind).toBe('matterThreadStatus');
    expect(wire.type).toBe('data');
  });

  it('parse RETAINS an unknown/downstream dataKind verbatim (so downstream can route it)', () => {
    const raw = JSON.stringify({
      messageId: 'm1',
      type: 'data',
      dataKind: 'matterBridgeFabricEvent',
      payload: { change: 'added' },
    });
    const res = SessionProtocol.parse(raw);
    expect(res.isSuccess).toBe(true);
    expect(res.envelope?.dataKind).toBe('matterBridgeFabricEvent');
  });

  it('tryReadData reads the payload when the dataKind matches', () => {
    const env = SessionProtocol.createData({ externalId: 'd1', vendor: 'acme' }, 'matterThreadStatus');
    const round = SessionProtocol.parse(SessionProtocol.serialize(env)).envelope!;

    const read = SessionProtocol.tryReadData<{ externalId: string; vendor: string }>(round, 'matterThreadStatus');
    expect(read.isSuccess).toBe(true);
    expect(read.payload?.externalId).toBe('d1');
    expect(read.payload?.vendor).toBe('acme');
  });

  it('tryReadData on a mismatched dataKind returns a defined error (never throws)', () => {
    const env = SessionProtocol.createData({ externalId: 'd1' }, 'matterThreadStatus');
    const read = SessionProtocol.tryReadData(env, 'matterBridgeFabricEvent');
    expect(read.isSuccess).toBe(false);
    expect(read.error).toBe(SessionParseError.PayloadTypeMismatch);
  });

  it('tryReadData on a non-DATA frame returns a defined error (never throws)', () => {
    const env = SessionProtocol.createCommand({ commandKind: 'k', correlationId: 'c1' });
    const read = SessionProtocol.tryReadData(env, SessionDataKind.State);
    expect(read.isSuccess).toBe(false);
    expect(read.error).toBe(SessionParseError.PayloadTypeMismatch);
  });

  it('tryReadData on a non-object payload returns a defined error (never throws)', () => {
    const raw = JSON.stringify({ messageId: 'm1', type: 'data', dataKind: 'matterThreadStatus', payload: 42 });
    const env = SessionProtocol.parse(raw).envelope!;
    const read = SessionProtocol.tryReadData(env, 'matterThreadStatus');
    expect(read.isSuccess).toBe(false);
    expect(read.error).toBe(SessionParseError.PayloadTypeMismatch);
  });

  it('rejects a numeric-leading dataKind (always a name, never an ordinal)', () => {
    for (const bad of ['0', '-1', '+3']) {
      const raw = JSON.stringify({ messageId: 'm', type: 'data', dataKind: bad, payload: {} });
      const res = SessionProtocol.parse(raw);
      expect(res.isSuccess).toBe(true);
      expect(res.envelope?.dataKind).toBeUndefined();
    }
  });

  it('the well-known createData* helpers still stamp their canonical kinds', () => {
    expect(SessionProtocol.createDataState({ externalId: 'e', telemetry: { on: true } }).dataKind).toBe('state');
    expect(SessionProtocol.createDataDiscovered({ externalId: 'e', vendor: 'v' }).dataKind).toBe('discovered');
    expect(
      SessionProtocol.createDataHealth({
        adapterType: 'echo',
        instanceId: 'i',
        status: 'Online',
        version: '1',
        capabilities: ['echo'],
      }).dataKind,
    ).toBe('health');
  });
});

describe('the frame-type SET is CLOSED and unchanged', () => {
  it('SESSION_FRAME_TYPES holds exactly the 11 known frame types, unchanged', () => {
    expect([...SESSION_FRAME_TYPES].sort()).toEqual(
      [
        'hello',
        'helloAck',
        'heartbeat',
        'ack',
        'snapshot',
        'data',
        'command',
        'commandResponse',
        'reauth',
        'close',
        'error',
      ].sort(),
    );
    expect(SESSION_FRAME_TYPES.size).toBe(11);
  });
});
