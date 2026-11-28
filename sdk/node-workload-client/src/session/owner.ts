import type { AdapterCommand, AdapterCommandResponse, SnapshotPayload } from './types.js';

/** The adapter-side contract the client calls back into: a sidecar implements this once and the client owns all
 * transport mechanics. The client drives snapshot-on-reconnect, so an adapter physically cannot skip it. */
export interface WorkloadSessionOwner {
  /** Builds the full current state to push immediately after (re)connect and HELLO, and again on a live session
   * once a frame the full outbound queue dropped has to be repaired. MUST reflect live state at call time, not a
   * cached handshake-time value. */
  buildSnapshot(signal: AbortSignal): Promise<SnapshotPayload> | SnapshotPayload;

  /** Handles an inbound COMMAND. Do not throw for an unsupported command — return an unsuccessful response
   * carrying the correlation id, so the caller's correlation wait always resolves. */
  handleCommand(
    command: AdapterCommand,
    signal: AbortSignal,
  ): Promise<AdapterCommandResponse> | AdapterCommandResponse;
}

/** Lifecycle callbacks the client raises so a sidecar can log or meter session events. All are optional and
 * best-effort; a throwing callback must not crash the client. */
export interface WorkloadSessionObserver {
  /** The transport connected and the server accepted HELLO (HELLO_ACK received). */
  onSessionEstablished?(): void;
  /** A full-state snapshot was pushed: after every (re)connect, and on a live session after a frame the full
   * outbound queue dropped was repaired. `onSessionEstablished` alone marks a new session. */
  onSnapshotSent?(snapshot: SnapshotPayload): void;
  /** The connect attempt itself failed (before any handshake). */
  onConnectFailed?(error: unknown): void;
  /** The established session faulted/ended and will be retried. */
  onSessionFaulted?(error: unknown): void;
  /** A reconnect was scheduled after `delayMs` (attempt number is post-increment). */
  onReconnectScheduled?(attempt: number, delayMs: number): void;
  /** The server sent a `reauth` frame (near-expiry re-present). */
  onReauthRequested?(reason: string | undefined): void;
  /** The server sent a CLOSE frame with an optional reason. */
  onServerClose?(reason: string | undefined): void;
  /** The transport closed after its bounded inbound queue overflowed. */
  onInboundQueueOverflow?(): void;
}
