import { SessionProtocol } from '../../src/session/SessionProtocol.js';
import { SessionFrameType } from '../../src/session/types.js';
import type { SessionEnvelope } from '../../src/session/SessionEnvelope.js';
import type { AdapterCommand, HelloAckFrame, HelloFrame, ProtocolRange } from '../../src/session/types.js';
import type {
  WorkloadClientTransport,
  WorkloadClientTransportFactory,
} from '../../src/session/transport.js';

/**
 * In-memory server side of the session protocol. One instance = one connection attempt. */
export class MockGatewayTransport implements WorkloadClientTransport {
  /** Every frame the client sent, in order (parsed). */
  readonly received: SessionEnvelope[] = [];
  /** The HELLO the client presented, once it connects. */
  acceptedHello: HelloFrame | undefined;

  private readonly serverToClient: Array<Uint8Array | null> = [];
  private receiveWaiter: ((v: Uint8Array | null) => void) | undefined;
  private connected = false;
  private disposed = false;

  constructor(private readonly options: MockGatewayOptions) {}

  async connect(_signal: AbortSignal): Promise<void> {
    if (this.options.failConnect) {
      throw new Error('mock: connect refused');
    }
    this.connected = true;
  }

  async send(utf8Frame: Uint8Array, _signal: AbortSignal): Promise<void> {
    if (!this.connected || this.disposed) {
      throw new Error('mock: transport not open');
    }
    const parsed = SessionProtocol.parseBytes(utf8Frame);
    if (!parsed.isSuccess) {
      return;
    }
    const env = parsed.envelope;
    this.received.push(env);
    await this.onClientFrame(env);
  }

  receive(signal: AbortSignal): Promise<Uint8Array | null> {
    if (this.serverToClient.length > 0) {
      return Promise.resolve(this.serverToClient.shift() ?? null);
    }
    return new Promise<Uint8Array | null>((resolve, reject) => {
      const onAbort = () => {
        this.receiveWaiter = undefined;
        reject(new Error('mock: receive aborted'));
      };
      if (signal.aborted) {
        onAbort();
        return;
      }
      signal.addEventListener('abort', onAbort, { once: true });
      this.receiveWaiter = (v) => {
        signal.removeEventListener('abort', onAbort);
        resolve(v);
      };
    });
  }

  async close(_code: number, _reason: string): Promise<void> {
    this.connected = false;
  }

  async dispose(): Promise<void> {
    this.disposed = true;
  }

  /** Pushes a server→client heartbeat. */
  serverHeartbeat(): void {
    this.pushToClient(SessionProtocol.createHeartbeat());
  }

  /** Pushes a server→client COMMAND; returns the sent messageId. */
  serverCommand(command: AdapterCommand): string {
    const env = SessionProtocol.createCommand(command);
    this.pushToClient(env);
    return env.messageId;
  }

  /** Re-sends an already-built envelope verbatim (same messageId) to test the client's inbound de-dup. */
  serverResend(env: SessionEnvelope): void {
    this.pushToClient(env);
  }

  /** Pushes a server→client reauth frame. */
  serverReauth(reason?: string): void {
    this.pushToClient(SessionProtocol.createReauth({ ...(reason !== undefined ? { reason } : {}) }));
  }

  /** Pushes a server→client CLOSE frame. */
  serverClose(reason?: string): void {
    this.pushToClient(SessionProtocol.createClose({ ...(reason !== undefined ? { reason } : {}) }));
  }

  /** Simulates the socket dropping (peer close), so the client reconnects. */
  serverDisconnect(): void {
    this.pushRawToClient(null);
  }

  /** Frames the client sent, filtered by type. */
  frames(type: SessionFrameType): SessionEnvelope[] {
    return this.received.filter((f) => f.type === type);
  }

  private async onClientFrame(env: SessionEnvelope): Promise<void> {
    switch (env.type) {
      case SessionFrameType.Hello: {
        this.acceptedHello = env.payload as HelloFrame;
        if (this.options.autoAckHello !== false) {
          const ack: HelloAckFrame = {
            protocol: this.options.serverProtocol,
            heartbeatSeconds: this.options.heartbeatSeconds,
            sessionId: 'mock-session',
          };
          this.pushToClient(SessionProtocol.createHelloAck(ack));
        }
        return;
      }
      case SessionFrameType.Snapshot:
      case SessionFrameType.Data:
      case SessionFrameType.CommandResponse:
        if (this.options.ackDataPlane !== false) {
          this.pushToClient(SessionProtocol.createAck(env.messageId));
        }
        return;
      default:
        return;
    }
  }

  private pushToClient(env: SessionEnvelope): void {
    this.pushRawToClient(SessionProtocol.serializeToUtf8Bytes(env));
  }

  private pushRawToClient(bytes: Uint8Array | null): void {
    const waiter = this.receiveWaiter;
    if (waiter !== undefined) {
      this.receiveWaiter = undefined;
      waiter(bytes);
    } else {
      this.serverToClient.push(bytes);
    }
  }
}

export interface MockGatewayOptions {
  serverProtocol: ProtocolRange;
  heartbeatSeconds: number;
  autoAckHello?: boolean;
  ackDataPlane?: boolean;
  failConnect?: boolean;
}

/** Mints a fresh {@link MockGatewayTransport} per connection attempt and records the connection sequence. */
export class MockGatewayFactory implements WorkloadClientTransportFactory {
  readonly connections: MockGatewayTransport[] = [];
  private optionsFor: (attempt: number) => MockGatewayOptions;

  constructor(optionsFor: MockGatewayOptions | ((attempt: number) => MockGatewayOptions)) {
    this.optionsFor = typeof optionsFor === 'function' ? optionsFor : () => optionsFor;
  }

  create(): MockGatewayTransport {
    const t = new MockGatewayTransport(this.optionsFor(this.connections.length));
    this.connections.push(t);
    return t;
  }

  /** The most recent connection, or undefined before the first connect. */
  get current(): MockGatewayTransport | undefined {
    return this.connections[this.connections.length - 1];
  }
}

/** A deterministic, manually-advanced clock/delay source for driving heartbeat + backoff cadence without real sleeps. */
export class ManualDelays {
  private pending: Array<{ ms: number; resolve: () => void; reject: (e: unknown) => void; signal: AbortSignal }> = [];

  /** The delay function to inject (matches the client's `(ms, signal) => Promise<void>`). */
  readonly delay = (ms: number, signal: AbortSignal): Promise<void> => {
    return new Promise<void>((resolve, reject) => {
      if (signal.aborted) {
        reject(new Error('aborted'));
        return;
      }
      const entry = { ms, resolve, reject, signal };
      const onAbort = () => {
        this.pending = this.pending.filter((e) => e !== entry);
        reject(new Error('aborted'));
      };
      signal.addEventListener('abort', onAbort, { once: true });
      this.pending.push(entry);
    });
  };

  /** How many delays are currently awaiting. */
  get pendingCount(): number {
    return this.pending.length;
  }

  /** The requested durations (ms) of all currently-pending delays, in order. */
  get pendingMs(): number[] {
    return this.pending.map((e) => e.ms);
  }

  /** Resolves the oldest pending delay (as if its timer fired). Returns false if none pending. */
  fireNext(): boolean {
    const entry = this.pending.shift();
    if (entry === undefined) return false;
    entry.resolve();
    return true;
  }

  /** Resolves all currently-pending delays. */
  fireAll(): number {
    const n = this.pending.length;
    const current = this.pending;
    this.pending = [];
    for (const e of current) e.resolve();
    return n;
  }
}

/** Yields to the microtask queue so the client's async loops can advance. */
export async function tick(times = 1): Promise<void> {
  for (let i = 0; i < times; i++) {
    await Promise.resolve();
    await new Promise<void>((r) => setImmediate(r));
  }
}

/** Fires pending manual delays until `predicate` holds; one round is not enough because a
 * reconnect schedules its next delay only after the prior round drives teardown/backoff. */
export async function fireUntil(delays: ManualDelays, predicate: () => boolean, maxRounds = 200): Promise<void> {
  for (let i = 0; i < maxRounds; i++) {
    if (predicate()) return;
    delays.fireAll();
    await tick();
  }
  if (!predicate()) {
    throw new Error('fireUntil: condition not met within round budget');
  }
}

/** Polls `predicate` on the microtask/macrotask queue until true or a bounded number of ticks elapses. */
export async function waitFor(predicate: () => boolean, maxTicks = 200): Promise<void> {
  for (let i = 0; i < maxTicks; i++) {
    if (predicate()) return;
    await tick();
  }
  if (!predicate()) {
    throw new Error('waitFor: condition not met within tick budget');
  }
}
