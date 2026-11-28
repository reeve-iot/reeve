import { createServer, type Server, type Socket } from 'node:net';
import { afterEach, describe, expect, it } from 'vitest';

import { WsWorkloadClientTransport } from '../src/session/transport.js';

const servers: Server[] = [];
const accepted: Socket[] = [];

afterEach(async () => {
  for (const socket of accepted.splice(0)) socket.destroy();
  for (const server of servers.splice(0)) {
    await new Promise<void>(resolve => server.close(() => resolve()));
  }
});

async function silentServer(): Promise<string> {
  const server = createServer(socket => {
    accepted.push(socket);
    socket.on('error', () => undefined);
  });
  servers.push(server);
  await new Promise<void>(resolve => server.listen(0, '127.0.0.1', () => resolve()));
  const address = server.address();
  if (address === null || typeof address === 'string') throw new Error('no port');
  return `ws://127.0.0.1:${address.port}`;
}

async function uncaughtDuring(scenario: () => Promise<void>): Promise<unknown[]> {
  const raised: unknown[] = [];
  const runnersOwn = process.listeners('uncaughtException');
  for (const listener of runnersOwn) process.off('uncaughtException', listener);
  const capture = (err: unknown): void => {
    raised.push(err);
  };
  process.on('uncaughtException', capture);
  try {
    await scenario();
    await new Promise<void>(resolve => setTimeout(resolve, 50));
  } finally {
    process.off('uncaughtException', capture);
    for (const listener of runnersOwn) process.on('uncaughtException', listener);
  }
  return raised;
}

describe('WsWorkloadClientTransport, terminating a socket that never opened', () => {
  it('does not crash the process when connect is called with an already-aborted signal', async () => {
    const url = await silentServer();
    const transport = new WsWorkloadClientTransport(url, 'token');

    const raised = await uncaughtDuring(async () => {
      const aborted = AbortSignal.abort();
      await expect(transport.connect(aborted)).rejects.toThrow();
    });

    expect(
      raised,
      'terminate() on a CONNECTING socket emits `error` a tick later; with no listener attached that is an '
        + 'uncaughtException, and a workload told to stop mid-reconnect takes the process down with it',
    ).toEqual([]);
  });

  it('does not crash the process when disposed while the connection is still in flight', async () => {
    const url = await silentServer();
    const transport = new WsWorkloadClientTransport(url, 'token');

    const raised = await uncaughtDuring(async () => {
      const controller = new AbortController();
      const connecting = transport.connect(controller.signal);
      connecting.catch(() => undefined);
      await new Promise<void>(resolve => setTimeout(resolve, 20));
      await transport.dispose();
    });

    expect(
      raised,
      'dispose() strips every listener and then terminates — including the `error` listener that would '
        + 'have caught the abort the terminate itself causes',
    ).toEqual([]);
  });
});
