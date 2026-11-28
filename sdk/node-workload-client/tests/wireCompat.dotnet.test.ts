import { describe, it, expect } from 'vitest';
import { SessionProtocol } from '../src/session/SessionProtocol.js';
import { dotnetAvailable, runDotnet } from './helpers/dotnet.js';

const available = dotnetAvailable();

function stripMessageId(o: Record<string, unknown>): Record<string, unknown> {
  const { messageId: _drop, ...rest } = o;
  void _drop;
  return rest;
}

(available ? describe : describe.skip)('wire-compat vs the real .NET SessionProtocol serializer', () => {
  let fixtures: Record<string, Record<string, unknown>>;

  it(
    'loads .NET fixtures',
    () => {
      const r = runDotnet('fixtures');
      expect(r.status, `dotnet fixtures failed: ${r.stderr}`).toBe(0);
      const raw = JSON.parse(r.stdout.trim()) as Record<string, string>;
      fixtures = Object.fromEntries(
        Object.entries(raw).map(([k, v]) => [k, JSON.parse(v) as Record<string, unknown>]),
      );
      expect(Object.keys(fixtures)).toContain('dataState');
    },
    300_000,
  );

  it('HELLO (with apiSchema) matches the .NET wire shape', () => {
    const ts = JSON.parse(
      SessionProtocol.serialize(
        SessionProtocol.createHello({
          instanceId: '6f9619ff-8b86-d011-b42d-00cf4fc964ff',
          appVersion: '1.2.3',
          specHash: 'spec-hash',
          protocol: { version: '1', minSupported: '1' },
          apiSchema: 'schema-v1',
        }),
      ),
    );
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.hello!));
  });

  it('HELLO (no apiSchema) omits the field exactly like .NET', () => {
    const ts = JSON.parse(
      SessionProtocol.serialize(
        SessionProtocol.createHello({
          instanceId: '6f9619ff-8b86-d011-b42d-00cf4fc964ff',
          appVersion: '1.2.3',
          specHash: 'spec-hash',
          protocol: { version: '1', minSupported: '1' },
        }),
      ),
    );
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.helloNoSchema!));
    expect('apiSchema' in (ts.payload as object)).toBe(false);
  });

  it('DATA(state) matches: type:"data", dataKind:"state" (camelCase name), telemetry preserved', () => {
    const ts = JSON.parse(
      SessionProtocol.serialize(
        SessionProtocol.createDataState({ externalId: 'dev-1', telemetry: { level: 42, on: true } }),
      ),
    );
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.dataState!));
    expect(ts.dataKind).toBe('state');
    expect(typeof ts.dataKind).toBe('string');
  });

  it('DATA(discovered) matches and stamps dataKind:"discovered"', () => {
    const ts = JSON.parse(
      SessionProtocol.serialize(
        SessionProtocol.createDataDiscovered({ externalId: 'dev-1', vendor: 'acme', friendlyName: 'Lamp' }),
      ),
    );
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.dataDiscovered!));
  });

  it('DATA(open dataKind) — a TS matterThreadStatus frame matches the .NET generic CreateData<T> wire form', () => {
    const ts = JSON.parse(
      SessionProtocol.serialize(
        SessionProtocol.createData({ externalId: 'thread-1', vendor: 'matter' }, 'matterThreadStatus'),
      ),
    );
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.dataOpenKind!));
    expect(ts.dataKind).toBe('matterThreadStatus');
    expect(typeof ts.dataKind).toBe('string');
  });

  it('DATA(matterBridge*) emitted by .NET parses in TS and retains the downstream dataKind verbatim', () => {
    const wire = fixtures.dataMatterBridge!;
    const parsed = SessionProtocol.parse(JSON.stringify(wire));
    expect(parsed.isSuccess).toBe(true);
    expect(parsed.envelope?.type).toBe('data');
    expect(parsed.envelope?.dataKind).toBe('matterBridgeSceneActivate');

    const ts = JSON.parse(
      SessionProtocol.serialize(
        SessionProtocol.createData(
          {
            correlationId: '88888888-8888-8888-8888-888888888888',
            sceneId: '99999999-9999-9999-9999-999999999999',
            fabricIndex: 1,
          },
          'matterBridgeSceneActivate',
        ),
      ),
    );
    expect(stripMessageId(ts)).toEqual(stripMessageId(wire));

    const read = SessionProtocol.tryReadData<{ sceneId: string }>(parsed.envelope!, 'matterBridgeSceneActivate');
    expect(read.isSuccess).toBe(true);
    expect(read.payload?.sceneId).toBe('99999999-9999-9999-9999-999999999999');
  });

  it('DATA(health) matches and stamps dataKind:"health" with a string status enum', () => {
    const ts = JSON.parse(
      SessionProtocol.serialize(
        SessionProtocol.createDataHealth({
          adapterType: 'echo',
          instanceId: 'inst-1',
          status: 'Online',
          version: '1',
          capabilities: ['echo'],
        }),
      ),
    );
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.dataHealth!));
    expect((ts.payload as { status: string }).status).toBe('Online');
  });

  it('ACK matches {type:"ack",payload:{ackedMessageId}}', () => {
    const ts = JSON.parse(SessionProtocol.serialize(SessionProtocol.createAck('orig-123')));
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.ack!));
  });

  it('HEARTBEAT matches (payload-less)', () => {
    const ts = JSON.parse(SessionProtocol.serialize(SessionProtocol.createHeartbeat()));
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.heartbeat!));
    expect('payload' in ts).toBe(false);
  });

  it('SNAPSHOT matches {devices,states}', () => {
    const ts = JSON.parse(
      SessionProtocol.serialize(
        SessionProtocol.createSnapshot({
          devices: [{ externalId: 'dev-1', vendor: 'acme' }],
          states: [{ externalId: 'dev-1', telemetry: { on: false } }],
        }),
      ),
    );
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.snapshot!));
  });

  it('COMMAND_RESPONSE matches with a GUID-string correlationId', () => {
    const ts = JSON.parse(
      SessionProtocol.serialize(
        SessionProtocol.createCommandResponse({
          correlationId: '11111111-2222-3333-4444-555555555555',
          success: true,
        }),
      ),
    );
    expect(stripMessageId(ts)).toEqual(stripMessageId(fixtures.commandResponse!));
  });
});
