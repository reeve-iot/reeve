import { WebSocket } from 'ws';

/** One instance models one connection attempt; the send/receive pair carry whole session frames (one
 * envelope per call). The client discards a transport after a disconnect and asks the factory for a fresh one. */
export interface WorkloadClientTransport {
  /** Opens the connection, presenting the bearer credential in the `Authorization` header only — never the
   * query string. Rejects on failure so the caller's reconnect loop treats it like any other fault. */
  connect(signal: AbortSignal): Promise<void>;

  /** Sends one complete session frame (already serialized to UTF-8 wire bytes) as a single text message. */
  send(utf8Frame: Uint8Array, signal: AbortSignal): Promise<void>;

  /** Receives the next complete inbound message. Resolves `null` when the peer closed the connection. */
  receive(signal: AbortSignal): Promise<Uint8Array | null>;

  /** Best-effort orderly close; never rejects (a peer that has already vanished is not an error). */
  close(code: number, reason: string): Promise<void>;

  /** Releases resources for this connection attempt. */
  dispose(): Promise<void>;
}

/** Mints a fresh transport per connection attempt. The token supplier is re-read per {@link create} so a
 * reauth-driven reconnect picks up a rotated credential. */
export interface WorkloadClientTransportFactory {
  /** Creates (but does not yet connect) a transport for the next attempt. */
  create(): WorkloadClientTransport;
}

const WS_NORMAL_CLOSURE = 1000;
const INBOUND_HIGH_WATER_FRAMES = 64;
const INBOUND_HIGH_WATER_BYTES = 256 * 1024;
const INBOUND_LOW_WATER_FRAMES = 16;
const INBOUND_LOW_WATER_BYTES = 64 * 1024;
const INBOUND_HARD_CAP_FRAMES = 1024;
const INBOUND_HARD_CAP_BYTES = 4 * 1024 * 1024;
const MAX_INBOUND_MESSAGE_BYTES = INBOUND_HARD_CAP_BYTES;

/** The production transport over the `ws` library. Each `message` event is one complete session frame, since
 * the sender emits one envelope per send. */
export class WsWorkloadClientTransport implements WorkloadClientTransport {
  private socket: WebSocket | undefined;
  private readonly inbound: Array<Uint8Array | null> = [];
  private inboundBytes = 0;
  private inboundWaiter: ((value: Uint8Array | null) => void) | undefined;
  private closed = false;
  private pausedByUs = false;

  constructor(
    private readonly url: string,
    private readonly token: string,
    private readonly onInboundQueueOverflow?: () => void,
  ) {}

  connect(signal: AbortSignal): Promise<void> {
    return new Promise<void>((resolve, reject) => {
      const socket = new WebSocket(this.url, {
        headers: { Authorization: `Bearer ${this.token}` },
        maxPayload: MAX_INBOUND_MESSAGE_BYTES,
      });
      this.socket = socket;

      const onAbort = () => {
        socket.terminate();
        reject(new Error('connect aborted'));
      };

      socket.once('open', () => {
        signal.removeEventListener('abort', onAbort);
        resolve();
      });
      socket.once('error', (err) => {
        signal.removeEventListener('abort', onAbort);
        reject(err);
      });

      if (signal.aborted) {
        onAbort();
        return;
      }
      signal.addEventListener('abort', onAbort, { once: true });

      socket.on('message', (data: Buffer | ArrayBuffer | Buffer[], isBinary: boolean) => {
        void isBinary;
        const bytes = toBytes(data);
        this.enqueue(bytes);
      });
      socket.on('close', () => {
        this.closed = true;
        this.enqueue(null);
      });
    });
  }

  send(utf8Frame: Uint8Array, _signal: AbortSignal): Promise<void> {
    void _signal;
    return new Promise<void>((resolve, reject) => {
      const socket = this.socket;
      if (socket === undefined || socket.readyState !== WebSocket.OPEN) {
        reject(new Error('transport not open'));
        return;
      }
      socket.send(Buffer.from(utf8Frame).toString('utf-8'), (err) => {
        if (err) reject(err);
        else resolve();
      });
    });
  }

  receive(signal: AbortSignal): Promise<Uint8Array | null> {
    if (this.inbound.length > 0) {
      const value = this.inbound.shift() ?? null;
      if (value !== null) this.inboundBytes -= value.byteLength;
      if (
        this.pausedByUs &&
        this.inbound.length <= INBOUND_LOW_WATER_FRAMES &&
        this.inboundBytes <= INBOUND_LOW_WATER_BYTES
      ) {
        this.pausedByUs = false;
        this.socket?.resume();
      }
      return Promise.resolve(value);
    }
    if (this.closed) {
      return Promise.resolve(null);
    }
    return new Promise<Uint8Array | null>((resolve, reject) => {
      const onAbort = () => {
        this.inboundWaiter = undefined;
        reject(new Error('receive aborted'));
      };
      if (signal.aborted) {
        onAbort();
        return;
      }
      signal.addEventListener('abort', onAbort, { once: true });
      this.inboundWaiter = (value) => {
        signal.removeEventListener('abort', onAbort);
        resolve(value);
      };
    });
  }

  async close(code: number = WS_NORMAL_CLOSURE, reason: string = ''): Promise<void> {
    try {
      this.socket?.close(code, reason);
    } catch {
    }
  }

  async dispose(): Promise<void> {
    try {
      const socket = this.socket;
      socket?.removeAllListeners();
      socket?.on('error', () => undefined);
      socket?.terminate();
    } catch {
    }
    this.socket = undefined;
  }

  private enqueue(value: Uint8Array | null): void {
    if (value !== null && this.closed) return;
    const waiter = this.inboundWaiter;
    if (waiter !== undefined) {
      this.inboundWaiter = undefined;
      waiter(value);
    } else {
      if (
        value !== null &&
        (this.inbound.length + 1 > INBOUND_HARD_CAP_FRAMES ||
          this.inboundBytes + value.byteLength > INBOUND_HARD_CAP_BYTES)
      ) {
        this.closed = true;
        if (this.onInboundQueueOverflow === undefined) {
          console.warn(
            `Workload WebSocket inbound queue exceeded ${INBOUND_HARD_CAP_FRAMES} frames or ${INBOUND_HARD_CAP_BYTES} bytes; closing session`,
          );
        } else {
          try {
            this.onInboundQueueOverflow();
          } catch {
          }
        }
        this.inbound.push(null);
        this.socket?.close(1013, 'inbound queue limit exceeded');
        return;
      }
      this.inbound.push(value);
      if (value !== null) this.inboundBytes += value.byteLength;
      if (
        !this.pausedByUs &&
        (this.inbound.length >= INBOUND_HIGH_WATER_FRAMES || this.inboundBytes >= INBOUND_HIGH_WATER_BYTES)
      ) {
        this.pausedByUs = true;
        this.socket?.pause();
      }
    }
  }
}

function toBytes(data: Buffer | ArrayBuffer | Buffer[]): Uint8Array {
  if (Array.isArray(data)) {
    return new Uint8Array(Buffer.concat(data));
  }
  if (data instanceof ArrayBuffer) {
    return new Uint8Array(data);
  }
  return new Uint8Array(data);
}

/** The production transport factory: one transport per attempt, re-reading the token from the supplier each
 * time so a reauth-driven reconnect picks up a rotated credential. */
export class WsWorkloadClientTransportFactory implements WorkloadClientTransportFactory {
  constructor(
    private readonly url: string,
    private readonly readToken: () => string,
    private readonly onInboundQueueOverflow?: () => void,
  ) {}

  create(): WorkloadClientTransport {
    return new WsWorkloadClientTransport(this.url, this.readToken(), this.onInboundQueueOverflow);
  }
}
