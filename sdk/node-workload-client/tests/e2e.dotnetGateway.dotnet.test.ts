import { describe, it, expect, afterAll } from 'vitest';
import { randomUUID } from 'node:crypto';
import { WorkloadSessionClient } from '../src/session/WorkloadSessionClient.js';
import { WsWorkloadClientTransportFactory } from '../src/session/transport.js';
import type { WorkloadSessionOwner } from '../src/session/owner.js';
import type { SnapshotPayload } from '../src/session/types.js';
import { dotnetAvailable, startDotnetGateway, type GatewayHandle } from './helpers/dotnet.js';

const available = dotnetAvailable();

class E2eOwner implements WorkloadSessionOwner {
  established = false;
  constructor(private snapshot: SnapshotPayload) {}
  buildSnapshot(): SnapshotPayload {
    return this.snapshot;
  }
  handleCommand(command: { correlationId: string }) {
    return { correlationId: command.correlationId, success: true };
  }
}

let gateway: GatewayHandle | undefined;
afterAll(() => {
  gateway?.stop();
});

(available ? describe : describe.skip)('e2e over a real socket vs the Kestrel mock gateway', () => {
  it(
    'connects, handshakes, and pushes snapshot + a DATA frame end-to-end',
    async () => {
      gateway = await startDotnetGateway();
      const instanceId = randomUUID();

      const owner = new E2eOwner({
        devices: [{ externalId: 'dev-1', vendor: 'acme', friendlyName: 'Lamp' }],
        states: [{ externalId: 'dev-1', telemetry: { on: true } }],
      });

      let established = false;
      let snapshotSent = false;
      const client = new WorkloadSessionClient({
        gatewayUrl: gateway.url,
        token: 'rwt_e2e_test',
        instanceId,
        appVersion: '1.0.0',
        specHash: 'e2e-spec-hash',
        owner,
        transportFactory: new WsWorkloadClientTransportFactory(gateway.url, () => 'rwt_e2e_test'),
        observer: {
          onSessionEstablished: () => (established = true),
          onSnapshotSent: () => (snapshotSent = true),
        },
      });

      client.start();

      await waitForReal(() => established && snapshotSent, 15_000);
      expect(established).toBe(true);
      expect(snapshotSent).toBe(true);

      expect(client.publishState({ externalId: 'dev-1', telemetry: { on: false } })).toBe(true);
      await new Promise((r) => setTimeout(r, 500));

      await client.stop();
    },
    120_000,
  );
});

async function waitForReal(predicate: () => boolean, timeoutMs: number): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (predicate()) return;
    await new Promise((r) => setTimeout(r, 50));
  }
  if (!predicate()) throw new Error('waitForReal: condition not met in time');
}
