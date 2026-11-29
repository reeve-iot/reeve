import { ReconnectBackoff, type ReconnectBackoffOptions } from './backoff.js';
import { MessageDeduplicator } from './MessageDeduplicator.js';
import { MAX_FRAME_BYTES, SessionProtocol } from './SessionProtocol.js';
import { SESSION_DATA_KINDS } from './SessionDataKind.js';
import { SessionFrameType } from './types.js';
import type { SessionEnvelope } from './SessionEnvelope.js';
import type {
  AdapterCommandResponse,
  AdapterHealthMessage,
  DeviceStateMessage,
  DiscoveredDeviceMessage,
  HelloAckFrame,
  HelloFrame,
  ProtocolRange,
} from './types.js';
import { WsWorkloadClientTransport } from './transport.js';
import type { WorkloadClientTransport, WorkloadClientTransportFactory } from './transport.js';
import type { WorkloadSessionOwner, WorkloadSessionObserver } from './owner.js';

/** The native protocol version this client speaks (mirrors .NET `ProtocolConstants.Version`). */
export const PROTOCOL_VERSION = '1';

const DEFAULT_HEARTBEAT_MS = 30_000;
const MIN_HEARTBEAT_MS = 1_000;
const DEFAULT_OUTBOUND_CAPACITY = 1024;
const SNAPSHOT_OBSERVATION_KIND = 'snapshot';

/** Configuration for a {@link WorkloadSessionClient}, sourced from the per-workload secret + bootstrap
 * env. Mirrors the .NET `WorkloadSessionOptions`. */
export interface WorkloadSessionClientOptions {
  /** The gateway WS URL, `wss://…/ws/workloads/{instanceId}`. Only used by the default transport factory. */
  gatewayUrl: string;
  /** The per-instance gateway credential (`rwt_…`), sent as a bearer header only. Only used by the default transport factory. */
  token: string;
  /** The instance id claimed in the HELLO frame. MUST match the URL's `{instanceId}` and the token's bound instance. */
  instanceId: string;
  /** The adapter's application version, echoed in HELLO (`appVersion`). */
  appVersion: string;
  /** The `REEVE_SPEC_HASH` echoed in HELLO (`specHash`) — the HealthGate identity anchor. */
  specHash: string;
  /** Optional API-schema tag echoed in HELLO (`apiSchema`). */
  apiSchema?: string;
  /** The protocol range this sidecar speaks natively. Defaults to `{version:"1",minSupported:"1"}`. */
  protocol?: ProtocolRange;

  /** The adapter callback contract. Required. */
  owner: WorkloadSessionOwner;
  /** Optional lifecycle callbacks. */
  observer?: WorkloadSessionObserver;

  /** Reconnect base delay in ms (default ~500). */
  backoffBaseMs?: number;
  /** Reconnect delay cap in ms (default 30000). A session that served at least this long, or one the gateway ended
   * with a CLOSE frame after the handshake, resets the backoff to its base delay. One that drops sooner keeps
   * climbing, so a server that keeps dropping fresh sessions is retried no faster than the backoff allows. */
  backoffMaxMs?: number;
  /** How long (ms) to wait for the server's HELLO_ACK before treating the attempt as failed. Default 10000. */
  helloAckTimeoutMs?: number;
  /** De-dup window size for inbound frames. Default 4096. */
  deduplicatorCapacity?: number;
  /** Bounded outbound queue capacity; newest is dropped when full, and a fresh snapshot follows once the backlog
   * drains. Default 1024. */
  outboundCapacity?: number;

  /** Injected transport factory. Defaults to a real `ws` transport built from `gatewayUrl` + `token`. */
  transportFactory?: WorkloadClientTransportFactory;
  /** Injected inter-attempt delay `(ms, signal) => Promise`. Defaults to a real timer. */
  delay?: (ms: number, signal: AbortSignal) => Promise<void>;
  /** Injected heartbeat cadence delay `(ms, signal) => Promise`. Defaults to a real timer. */
  heartbeatDelay?: (ms: number, signal: AbortSignal) => Promise<void>;
  /** Injected backoff sample source in [0,1). Defaults to Math.random. */
  backoffSample?: () => number;
  /** Injected monotonic clock in ms that times a session against `backoffMaxMs`. Defaults to `performance.now`. */
  now?: () => number;
}

/** The reference WS session client for the workload gateway: a sidecar implements only
 * {@link WorkloadSessionOwner}, and this owns connect, HELLO, snapshot-on-reconnect and backoff. */
export class WorkloadSessionClient {
  private readonly options: WorkloadSessionClientOptions;
  private readonly owner: WorkloadSessionOwner;
  private readonly observer: WorkloadSessionObserver;
  private readonly transportFactory: WorkloadClientTransportFactory;
  private readonly backoff: ReconnectBackoff;
  private readonly delay: (ms: number, signal: AbortSignal) => Promise<void>;
  private readonly heartbeatDelay: (ms: number, signal: AbortSignal) => Promise<void>;
  private readonly helloAckTimeoutMs: number;
  private readonly deduplicatorCapacity: number;
  private readonly outboundCapacity: number;
  private readonly protocol: ProtocolRange;
  private readonly healthySessionMs: number;
  private readonly now: () => number;

  private outbound: Uint8Array[] = [];
  private resyncPending = false;
  private lastHealth: AdapterHealthMessage | undefined;
  private outboundWaiter: (() => void) | undefined;

  private runController: AbortController | undefined;
  private running = false;
  private runPromise: Promise<void> | undefined;

  constructor(options: WorkloadSessionClientOptions) {
    if (options.owner === undefined || options.owner === null) {
      throw new TypeError('options.owner is required.');
    }
    this.options = options;
    this.owner = options.owner;
    this.observer = options.observer ?? {};
    this.protocol = options.protocol ?? { version: PROTOCOL_VERSION, minSupported: PROTOCOL_VERSION };
    this.helloAckTimeoutMs = options.helloAckTimeoutMs ?? 10_000;
    this.deduplicatorCapacity = options.deduplicatorCapacity ?? MessageDeduplicator.DEFAULT_CAPACITY;
    this.outboundCapacity = options.outboundCapacity ?? DEFAULT_OUTBOUND_CAPACITY;
    this.delay = options.delay ?? realDelay;
    this.heartbeatDelay = options.heartbeatDelay ?? realDelay;

    const backoffOpts: ReconnectBackoffOptions = {};
    if (options.backoffBaseMs !== undefined) backoffOpts.baseMs = options.backoffBaseMs;
    if (options.backoffMaxMs !== undefined) backoffOpts.maxMs = options.backoffMaxMs;
    if (options.backoffSample !== undefined) backoffOpts.sample = options.backoffSample;
    this.backoff = new ReconnectBackoff(backoffOpts);
    this.healthySessionMs = options.backoffMaxMs ?? ReconnectBackoff.DEFAULT_MAX_MS;
    this.now = options.now ?? (() => performance.now());

    this.transportFactory = options.transportFactory ?? defaultTransportFactory(
      options.gatewayUrl,
      options.token,
      this.observer.onInboundQueueOverflow === undefined
        ? undefined
        : () => this.observer.onInboundQueueOverflow?.(),
    );
  }

  /** Enqueues a device-state DATA frame. Returns `false` if dropped (queue full); the client then sends a fresh
   * snapshot from {@link WorkloadSessionOwner.buildSnapshot} once the backlog drains, followed by the last health
   * published, so the drop is repaired without a reconnect. */
  publishState(state: DeviceStateMessage): boolean {
    return this.enqueue(SessionProtocol.serializeToUtf8Bytes(SessionProtocol.createDataState(state)));
  }

  /** Enqueues a discovered-device DATA frame. Returns `false` if dropped (queue full). */
  publishDiscovered(discovered: DiscoveredDeviceMessage): boolean {
    return this.enqueue(SessionProtocol.serializeToUtf8Bytes(SessionProtocol.createDataDiscovered(discovered)));
  }

  /** Enqueues an adapter-health DATA frame. Returns `false` if dropped (queue full). */
  publishHealth(health: AdapterHealthMessage): boolean {
    this.lastHealth = health;
    return this.enqueue(SessionProtocol.serializeToUtf8Bytes(SessionProtocol.createDataHealth(health)));
  }

  /** Enqueues a DATA frame of a private `dataKind`, which the gateway hands to the plugin's data-frame ingestor and
   * replicates to the replicas that observe that kind. Best-effort: no snapshot carries it, so a frame the full queue
   * drops (returns `false`) or one discarded with the queue at the next connect is not re-sent. A kind that carries
   * current state is re-published from {@link WorkloadSessionObserver.onSnapshotSent}, which runs after the snapshot of
   * every connect and of every repair. Throws a `RangeError` for a blank kind or a reserved one (`state`, `discovered`,
   * `health`, `snapshot`); the well-known kinds have their own methods. Also throws a `RangeError` for a frame above
   * `MAX_FRAME_BYTES`, since the gateway closes a session that sends one. */
  publishData(payload: unknown, dataKind: string): boolean {
    if (dataKind.trim().length === 0 || SESSION_DATA_KINDS.has(dataKind) || dataKind === SNAPSHOT_OBSERVATION_KIND) {
      throw new RangeError(`The data kind '${dataKind}' is blank or reserved; publish a well-known kind through its own method.`);
    }
    const frame = SessionProtocol.serializeToUtf8Bytes(SessionProtocol.createData(payload, dataKind));
    if (frame.length > MAX_FRAME_BYTES) {
      throw new RangeError(`The '${dataKind}' frame is ${frame.length} bytes, above the gateway's ${MAX_FRAME_BYTES}-byte frame limit.`);
    }
    return this.enqueue(frame);
  }

  /** Starts the connect→HELLO→snapshot→serve loop in the background, reconnecting with backoff+jitter
   * until {@link stop}, which awaits the loop's completion. */
  start(): void {
    if (this.running) {
      throw new Error('WorkloadSessionClient is already running.');
    }
    this.running = true;
    this.runController = new AbortController();
    this.runPromise = this.runAsync(this.runController.signal);
  }

  /** Signals the loop to stop and awaits its clean shutdown. Idempotent. */
  async stop(): Promise<void> {
    if (!this.running) {
      return;
    }
    this.running = false;
    this.runController?.abort();
    this.wakeOutbound();
    try {
      await this.runPromise;
    } finally {
      this.runController = undefined;
      this.runPromise = undefined;
    }
  }

  /** The connect→HELLO→snapshot→serve loop, exposed so a caller can `await` it directly. Returns only
   * on abort. */
  async runAsync(stoppingSignal: AbortSignal): Promise<void> {
    while (!stoppingSignal.aborted) {
      let healthy = false;
      try {
        healthy = await this.runOneSession(stoppingSignal);
      } catch (err) {
        if (stoppingSignal.aborted) return;
        this.observer.onSessionFaulted?.(err);
      }

      if (stoppingSignal.aborted) return;

      if (healthy) {
        this.backoff.reset();
      }

      const waitMs = this.backoff.nextDelayMs();
      this.observer.onReconnectScheduled?.(this.backoff.attempt, waitMs);
      try {
        await this.delay(waitMs, stoppingSignal);
      } catch {
        if (stoppingSignal.aborted) return;
      }
    }
  }

  private async runOneSession(stoppingSignal: AbortSignal): Promise<boolean> {
    const transport = this.transportFactory.create();
    try {
      try {
        await transport.connect(stoppingSignal);
      } catch (err) {
        if (stoppingSignal.aborted) throw err;
        this.observer.onConnectFailed?.(err);
        return false;
      }

      const hello: HelloFrame = {
        instanceId: this.options.instanceId,
        appVersion: this.options.appVersion,
        specHash: this.options.specHash,
        protocol: this.protocol,
      };
      if (this.options.apiSchema !== undefined) hello.apiSchema = this.options.apiSchema;
      await transport.send(SessionProtocol.serializeToUtf8Bytes(SessionProtocol.createHello(hello)), stoppingSignal);

      const ack = await this.awaitHelloAck(transport, stoppingSignal);
      if (ack === undefined) {
        await transport.close(1002, 'no hello-ack');
        return false;
      }

      this.observer.onSessionEstablished?.();
      const heartbeatMs = negotiateHeartbeatMs(ack.heartbeatSeconds);

      this.drainOutbound();
      this.resyncPending = false;
      const snapshot = await this.owner.buildSnapshot(stoppingSignal);
      for (const frame of SessionProtocol.createSnapshotFrames(snapshot)) {
        await transport.send(SessionProtocol.serializeToUtf8Bytes(frame), stoppingSignal);
      }
      this.observer.onSnapshotSent?.(snapshot);
      if (this.lastHealth !== undefined) {
        await transport.send(SessionProtocol.serializeToUtf8Bytes(SessionProtocol.createDataHealth(this.lastHealth)), stoppingSignal);
      }

      const servingSince = this.now();
      const sessionController = new AbortController();
      const linkedAbort = () => sessionController.abort();
      linkAbort(stoppingSignal, linkedAbort);
      const deduplicator = new MessageDeduplicator(this.deduplicatorCapacity);
      const sendState = { chain: Promise.resolve() };

      const sessionSignal = sessionController.signal;
      const send = this.pumpOutbound(transport, sendState, sessionSignal);
      const receive = this.receiveLoop(transport, sendState, deduplicator, sessionSignal);
      const heartbeat = this.selfHeartbeatLoop(transport, sendState, heartbeatMs, sessionSignal);

      let closedByGateway = false;
      try {
        await Promise.race([send, receive, heartbeat]);
      } finally {
        sessionController.abort();
        stoppingSignal.removeEventListener('abort', linkedAbort);
        this.wakeOutbound();
        await transport.close(1000, 'session ending');
        const [, received] = await Promise.allSettled([send, receive, heartbeat]);
        closedByGateway = received.status === 'fulfilled' && received.value;
      }

      // A CLOSE frame after the handshake is the gateway asking for a reconnect (a plugin instance start wants a
      // fresh snapshot), not a failure, so it does not climb the backoff. A drop, a reauth or a rejection still does
      // until a session has served for the backoff cap.
      return closedByGateway || this.now() - servingSince >= this.healthySessionMs;
    } finally {
      await transport.dispose();
    }
  }

  private async awaitHelloAck(
    transport: WorkloadClientTransport,
    stoppingSignal: AbortSignal,
  ): Promise<HelloAckFrame | undefined> {
    const deadline = new AbortController();
    const onStop = () => deadline.abort();
    linkAbort(stoppingSignal, onStop);
    const timer = setTimeout(() => deadline.abort(), this.helloAckTimeoutMs);
    try {
      while (!deadline.signal.aborted) {
        let raw: Uint8Array | null;
        try {
          raw = await transport.receive(deadline.signal);
        } catch {
          return undefined;
        }
        if (raw === null) {
          return undefined;
        }

        const parsed = SessionProtocol.parseBytes(raw);
        if (!parsed.isSuccess) {
          continue;
        }
        const env = parsed.envelope;
        switch (env.type) {
          case SessionFrameType.HelloAck: {
            const read = SessionProtocol.tryReadHelloAck(env);
            return read.isSuccess
              ? read.payload
              : { protocol: this.protocol, heartbeatSeconds: DEFAULT_HEARTBEAT_MS / 1000 };
          }
          case SessionFrameType.Error:
          case SessionFrameType.Close:
            return undefined;
          default:
            continue;
        }
      }
    } finally {
      clearTimeout(timer);
      stoppingSignal.removeEventListener('abort', onStop);
    }
    return undefined;
  }

  private async selfHeartbeatLoop(
    transport: WorkloadClientTransport,
    sendState: SendState,
    intervalMs: number,
    signal: AbortSignal,
  ): Promise<void> {
    try {
      while (!signal.aborted) {
        await this.heartbeatDelay(intervalMs, signal);
        if (signal.aborted) return;
        await this.sendSerialized(transport, sendState, SessionProtocol.createHeartbeat(), signal);
      }
    } catch {
    }
  }

  private async pumpOutbound(
    transport: WorkloadClientTransport,
    sendState: SendState,
    signal: AbortSignal,
  ): Promise<void> {
    try {
      while (!signal.aborted) {
        if (this.outbound.length === 0 && this.resyncPending) {
          this.resyncPending = false;
          await this.resync(transport, sendState, signal);
          continue;
        }
        if (this.outbound.length === 0) {
          await this.waitForOutbound(signal);
          if (signal.aborted) return;
        }
        const frame = this.outbound.shift();
        if (frame === undefined) {
          continue;
        }
        await this.sendBytes(transport, sendState, frame, signal);
      }
    } catch {
    }
  }

  private async receiveLoop(
    transport: WorkloadClientTransport,
    sendState: SendState,
    deduplicator: MessageDeduplicator,
    signal: AbortSignal,
  ): Promise<boolean> {
    try {
      while (!signal.aborted) {
        const raw = await transport.receive(signal);
        if (raw === null) {
          return false;
        }
        const parsed = SessionProtocol.parseBytes(raw);
        if (!parsed.isSuccess) {
          continue;
        }
        await this.dispatch(transport, sendState, deduplicator, parsed.envelope, signal);
      }
    } catch (error) {
      if (error instanceof SessionClosedByPeerError) {
        return true;
      }
    }
    return false;
  }

  private async dispatch(
    transport: WorkloadClientTransport,
    sendState: SendState,
    deduplicator: MessageDeduplicator,
    envelope: SessionEnvelope,
    signal: AbortSignal,
  ): Promise<void> {
    switch (envelope.type) {
      case SessionFrameType.Heartbeat:
        await this.sendSerialized(transport, sendState, SessionProtocol.createHeartbeat(), signal);
        return;

      case SessionFrameType.Ack:
      case SessionFrameType.HelloAck:
        return;

      case SessionFrameType.Reauth:
        this.observer.onReauthRequested?.(SessionProtocol.tryReadReauth(envelope).payload?.reason);
        throw new ReauthReconnectError();

      case SessionFrameType.Close:
        this.observer.onServerClose?.(SessionProtocol.tryReadClose(envelope).payload?.reason);
        throw new SessionClosedByPeerError();

      case SessionFrameType.Command:
        await this.handleCommand(transport, sendState, deduplicator, envelope, signal);
        return;

      default:
        await this.sendSerialized(transport, sendState, SessionProtocol.createAck(envelope.messageId), signal);
        return;
    }
  }

  private async handleCommand(
    transport: WorkloadClientTransport,
    sendState: SendState,
    deduplicator: MessageDeduplicator,
    envelope: SessionEnvelope,
    signal: AbortSignal,
  ): Promise<void> {
    await this.sendSerialized(transport, sendState, SessionProtocol.createAck(envelope.messageId), signal);
    if (!deduplicator.trySee(envelope.messageId)) {
      return;
    }

    const read = SessionProtocol.tryReadCommand(envelope);
    if (!read.isSuccess) {
      return;
    }
    const command = read.payload;

    let response: AdapterCommandResponse;
    try {
      response = await this.owner.handleCommand(command, signal);
    } catch (err) {
      if (signal.aborted) throw err;
      response = {
        correlationId: command.correlationId,
        success: false,
        errorCode: 'handler_error',
        errorMessage: err instanceof Error ? err.message : String(err),
      };
    }
    await this.sendSerialized(transport, sendState, SessionProtocol.createCommandResponse(response), signal);
  }

  private sendSerialized(
    transport: WorkloadClientTransport,
    sendState: SendState,
    envelope: SessionEnvelope,
    signal: AbortSignal,
  ): Promise<void> {
    return this.sendBytes(transport, sendState, SessionProtocol.serializeToUtf8Bytes(envelope), signal);
  }

  private sendBytes(transport: WorkloadClientTransport, sendState: SendState, frame: Uint8Array, signal: AbortSignal): Promise<void> {
    const next = sendState.chain.then(() => transport.send(frame, signal));
    sendState.chain = next.catch(() => undefined);
    return next;
  }

  private async resync(transport: WorkloadClientTransport, sendState: SendState, signal: AbortSignal): Promise<void> {
    const snapshot = await this.owner.buildSnapshot(signal);
    for (const frame of SessionProtocol.createSnapshotFrames(snapshot)) {
      await this.sendSerialized(transport, sendState, frame, signal);
    }
    this.observer.onSnapshotSent?.(snapshot);
    if (this.lastHealth !== undefined) {
      await this.sendSerialized(transport, sendState, SessionProtocol.createDataHealth(this.lastHealth), signal);
    }
  }

  private enqueue(frame: Uint8Array): boolean {
    if (this.outbound.length >= this.outboundCapacity) {
      this.resyncPending = true;
      return false;
    }
    this.outbound.push(frame);
    this.wakeOutbound();
    return true;
  }

  private drainOutbound(): void {
    this.outbound = [];
  }

  private waitForOutbound(signal: AbortSignal): Promise<void> {
    if (this.outbound.length > 0 || signal.aborted) {
      return Promise.resolve();
    }
    return new Promise<void>((resolve) => {
      const onAbort = () => {
        this.outboundWaiter = undefined;
        resolve();
      };
      signal.addEventListener('abort', onAbort, { once: true });
      this.outboundWaiter = () => {
        signal.removeEventListener('abort', onAbort);
        resolve();
      };
    });
  }

  private wakeOutbound(): void {
    const waiter = this.outboundWaiter;
    if (waiter !== undefined) {
      this.outboundWaiter = undefined;
      waiter();
    }
  }
}

interface SendState {
  chain: Promise<void>;
}

class SessionClosedByPeerError extends Error {}

class ReauthReconnectError extends Error {}

function linkAbort(signal: AbortSignal, onAbort: () => void): void {
  if (signal.aborted) {
    onAbort();
    return;
  }
  signal.addEventListener('abort', onAbort, { once: true });
}

function negotiateHeartbeatMs(heartbeatSeconds: number): number {
  if (!(heartbeatSeconds > 0)) {
    return DEFAULT_HEARTBEAT_MS;
  }
  const ms = heartbeatSeconds * 1000;
  return ms < MIN_HEARTBEAT_MS ? MIN_HEARTBEAT_MS : ms;
}

function realDelay(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise<void>((resolve, reject) => {
    if (signal.aborted) {
      reject(new Error('aborted'));
      return;
    }
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', onAbort);
      resolve();
    }, ms);
    const onAbort = () => {
      clearTimeout(timer);
      reject(new Error('aborted'));
    };
    signal.addEventListener('abort', onAbort, { once: true });
  });
}

function defaultTransportFactory(
  gatewayUrl: string,
  token: string,
  onInboundQueueOverflow?: () => void,
): WorkloadClientTransportFactory {
  return {
    create(): WorkloadClientTransport {
      return new WsWorkloadClientTransport(gatewayUrl, token, onInboundQueueOverflow);
    },
  };
}
