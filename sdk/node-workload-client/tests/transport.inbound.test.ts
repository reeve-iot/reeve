import { createServer } from 'node:http';
import type { AddressInfo } from 'node:net';
import { WebSocket, WebSocketServer } from 'ws';
import { afterEach, describe, expect, it, vi } from 'vitest';

import { WsWorkloadClientTransport } from '../src/session/transport.js';
import { WorkloadSessionClient } from '../src/session/WorkloadSessionClient.js';

const servers: WebSocketServer[] = [];
const httpServers: ReturnType<typeof createServer>[] = [];
const peers: WebSocket[] = [];
const clients: WorkloadSessionClient[] = [];

afterEach(async () => {
  await Promise.all(clients.splice(0).map(client => client.stop()));
  for (const peer of peers.splice(0)) peer.terminate();
  for (const server of servers.splice(0)) {
    await new Promise<void>(resolve => server.close(() => resolve()));
  }
  for (const server of httpServers.splice(0)) {
    await new Promise<void>(resolve => server.close(() => resolve()));
  }
});

async function overflowSession(observer?: { onInboundQueueOverflow?(): void }): Promise<WebSocket> {
  const http = createServer();
  httpServers.push(http);
  const wsServer = new WebSocketServer({ server: http });
  servers.push(wsServer);
  await new Promise<void>(resolve => http.listen(0, '127.0.0.1', resolve));
  const address = http.address() as AddressInfo;
  const accepted = new Promise<WebSocket>(resolve => {
    wsServer.once('connection', socket => {
      peers.push(socket);
      resolve(socket);
    });
  });
  clients.push(new WorkloadSessionClient({
    gatewayUrl: `ws://127.0.0.1:${address.port}`,
    token: 'token',
    instanceId: 'test',
    appVersion: '1',
    specHash: 'test',
    owner: { buildSnapshot: () => ({ devices: [], states: [] }), handleCommand: command => ({ correlationId: command.correlationId, success: true }) },
    ...(observer !== undefined ? { observer } : {}),
  }));
  clients[clients.length - 1]!.start();
  return accepted;
}

function overflowWrite(peer: WebSocket): void {
  const socket = (peer as unknown as { _socket: import('node:net').Socket })._socket;
  const frames = Buffer.alloc(5000 * 2);
  for (let offset = 0; offset < frames.length; offset += 2) {
    frames[offset] = 0x81;
    frames[offset + 1] = 0x00;
  }
  socket.write(frames);
}

async function gateway(): Promise<{ transport: WsWorkloadClientTransport; peer: WebSocket }> {
  const http = createServer();
  httpServers.push(http);
  const wsServer = new WebSocketServer({ server: http });
  servers.push(wsServer);
  await new Promise<void>(resolve => http.listen(0, '127.0.0.1', resolve));
  const address = http.address() as AddressInfo;
  const accepted = new Promise<WebSocket>(resolve => {
    wsServer.once('connection', socket => {
      peers.push(socket);
      resolve(socket);
    });
  });
  const transport = new WsWorkloadClientTransport(`ws://127.0.0.1:${address.port}`, 'token');
  await transport.connect(new AbortController().signal);
  return { transport, peer: await accepted };
}

function text(value: Uint8Array | null): string | null {
  return value === null ? null : Buffer.from(value).toString('utf-8');
}

describe('WsWorkloadClientTransport inbound buffering', () => {
  it('receives a 3 MiB text message and keeps the session open', async () => {
    const { transport, peer } = await gateway();
    const payload = 'x'.repeat(3 * 1024 * 1024);
    peer.send(payload);

    const received = await transport.receive(AbortSignal.timeout(5000));
    expect(received?.byteLength).toBe(payload.length);
    expect(peer.readyState).toBe(WebSocket.OPEN);
  }, 10_000);

  it('delivers a coalesced burst in order and keeps the session open', async () => {
    const { transport, peer } = await gateway();
    const frames = Array.from({ length: 200 }, (_, index) => `frame-${index}`);
    for (const frame of frames) peer.send(frame);

    const received: string[] = [];
    for (let i = 0; i < frames.length; i++) {
      received.push(text(await transport.receive(new AbortController().signal)) ?? '');
    }
    expect(received).toEqual(frames);

    const controller = new AbortController();
    const pending = transport.receive(controller.signal);
    const result = await Promise.race([
      pending.then(() => 'settled'),
      new Promise<'pending'>(resolve => setTimeout(() => resolve('pending'), 30)),
    ]);
    expect(result).toBe('pending');
    controller.abort();
  });

  it('uses TCP backpressure while the consumer is idle, then resumes and drains every frame in order', async () => {
    const { transport, peer } = await gateway();
    const count = 8192;
    const payload = 'x'.repeat(1024 - 8);
    for (let index = 0; index < count; index++) {
      peer.send(`${String(index).padStart(8, '0')}${payload}`);
    }

    await new Promise(resolve => setTimeout(resolve, 1000));
    expect(peer.bufferedAmount).toBeGreaterThan(0);

    for (let index = 0; index < count; index++) {
      const frame = text(await transport.receive(new AbortController().signal));
      expect(frame?.slice(0, 8)).toBe(String(index).padStart(8, '0'));
    }
  }, 10_000);

  it('closes when one socket write overflows the hard frame cap', async () => {
    const { transport, peer } = await gateway();
    const socket = (peer as unknown as { _socket: import('node:net').Socket })._socket;
    const frames = Buffer.alloc(5000 * 2);
    for (let offset = 0; offset < frames.length; offset += 2) {
      frames[offset] = 0x81;
      frames[offset + 1] = 0x00;
    }
    socket.write(frames);

    let value: Uint8Array | null = new Uint8Array();
    let received = 0;
    while (value !== null && received < 6000) {
      value = await transport.receive(AbortSignal.timeout(5000));
      received++;
    }
    expect(value).toBeNull();
  }, 10_000);

  it('warns when a default-factory session has no overflow observer', async () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    try {
      const peer = await overflowSession();
      overflowWrite(peer);
      await new Promise(resolve => setTimeout(resolve, 100));
      expect(warn).toHaveBeenCalled();
    } finally {
      warn.mockRestore();
    }
  }, 10_000);

  it('calls the overflow observer without warning when configured', async () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    const onInboundQueueOverflow = vi.fn();
    try {
      const peer = await overflowSession({ onInboundQueueOverflow });
      overflowWrite(peer);
      await new Promise(resolve => setTimeout(resolve, 100));
      expect(onInboundQueueOverflow).toHaveBeenCalled();
      expect(warn).not.toHaveBeenCalled();
    } finally {
      warn.mockRestore();
    }
  }, 10_000);
});
