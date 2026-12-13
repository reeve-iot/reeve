import { WebRtcTransportProviderServer } from "@matter/main/behaviors/web-rtc-transport-provider";
import { WebRtcTransportProvider } from "@matter/main/clusters/web-rtc-transport-provider";
import { WebRtcTransportDefinitions } from "@matter/main/clusters/web-rtc-transport-definitions";
import { FabricIndex, Status, StatusResponseError, StreamUsage } from "@matter/main/types";
import { FabricManager, type Fabric } from "@matter/protocol";

import { IceCandidateGate } from "../../bridge/IceCandidateGate.js";
import {
  WebRtcOfferUnsupportedError,
  type WebRtcIceCandidate,
  type WebRtcMediaSession,
  type WebRtcSessionRef,
  type WebRtcSignalEgress,
} from "../../bridge/WebRtcMediaPort.js";
import { getEndpointRuntime, type EndpointRuntime } from "../EndpointRuntime.js";
import { DEFAULT_VIDEO_STREAM_REQUEST, ReeveFullCameraServer } from "./cameraAvStream.js";
import type { RequestorTarget } from "../RequestorSignaller.js";

interface LiveWebRtcSession {
  readonly ref: WebRtcSessionRef;
  readonly target: RequestorTarget;
  readonly egress: WebRtcSignalEgress;
  readonly ended: AbortController;
  readonly candidates: IceCandidateGate;
  readonly media: WebRtcMediaSession;
  readonly videoStreamIds: readonly number[];
  readonly autoAllocated: boolean;
  readonly forgetFabricSession: () => void;
  releaseLedger?: Map<number, number>;
}

interface EndpointSessions {
  readonly live: Map<number, LiveWebRtcSession>;
  pendingReconcile?: Promise<void> | undefined;
  reconcileRequests: number;
  readonly pendingStreamReleases: Map<number, number>;
}

const sessionsByEndpoint = new Map<string, EndpointSessions>();

// Include opens that have not yet returned a media handle. Scope removals to this Matter node.
type FabricSession = { fabricIndex: number; revoke(): Promise<void> };
const fabricSessions = new WeakMap<FabricManager, Set<FabricSession>>();
const leavingFabrics = new WeakSet<Fabric>();
const FABRIC_REMOVED_REASON = WebRtcTransportDefinitions.WebRtcEndReason.UserHangup;

export function installCameraFabricCleanup(fabrics: FabricManager): () => void {
  const pending = new WeakMap<Fabric, Promise<void>>();
  const revoke = (fabric: Fabric): Promise<void> => {
    const existing = pending.get(fabric);
    if (existing !== undefined) return existing;
    leavingFabrics.add(fabric);
    const cleanup = Promise.all(
      [...(fabricSessions.get(fabrics) ?? [])]
        .filter((session) => session.fabricIndex === fabric.fabricIndex)
        .map((session) => session.revoke()),
    ).then(() => {}).catch((error: unknown) => {
      console.warn("[matter-bridge] bridge.webrtc_fabric_cleanup_failed", {
        fabricIndex: fabric.fabricIndex,
        error: error instanceof Error ? error.message : String(error),
      });
    });
    pending.set(fabric, cleanup);
    return cleanup;
  };
  // Leaving is synchronous. Start revocation immediately and let the awaited deleting event finish it.
  const onLeaving = (fabric: Fabric) => { void revoke(fabric); };
  fabrics.events.leaving.on(onLeaving);
  fabrics.events.deleting.on(revoke);
  return () => {
    fabrics.events.leaving.off(onLeaving);
    fabrics.events.deleting.off(revoke);
  };
}

const reservedSessionIds = new Set<number>();

let nextSessionIdCounter = 1;

function sessionIdInUse(id: number): boolean {
  if (reservedSessionIds.has(id)) return true;
  for (const entry of sessionsByEndpoint.values()) {
    if (entry.live.has(id)) return true;
  }
  return false;
}

const inFlightSignals = new Set<Promise<void>>();
const inFlightStateWrites = new Set<Promise<void>>();

function sessionsFor(endpointId: string): EndpointSessions {
  let entry = sessionsByEndpoint.get(endpointId);
  if (entry === undefined) {
    entry = { live: new Map(), reconcileRequests: 0, pendingStreamReleases: new Map() };
    sessionsByEndpoint.set(endpointId, entry);
  }
  return entry;
}

function detachSession(entry: EndpointSessions, session: LiveWebRtcSession): void {
  entry.live.delete(session.ref.webRtcSessionId);
  session.forgetFabricSession();
  session.candidates.drop();
  session.ended.abort();
}

function removeSession(endpointId: string, session: LiveWebRtcSession): boolean {
  const entry = sessionsByEndpoint.get(endpointId);
  if (entry?.live.get(session.ref.webRtcSessionId) !== session) return false;
  detachSession(entry, session);
  return true;
}

export async function webRtcSignallingIdle(): Promise<void> {
  while (inFlightSignals.size > 0 || inFlightStateWrites.size > 0) {
    await Promise.allSettled([...inFlightSignals, ...inFlightStateWrites]);
  }
}

function deferSignal(context: unknown, work: () => Promise<void>): void {
  const complete = (context as { interactionComplete?: { once(observer: () => void): void } } | undefined)
    ?.interactionComplete;

  const ceiling = new Promise<void>((resolve) => {
    const timer = setTimeout(resolve, complete === undefined ? 0 : SIGNAL_DEFER_CEILING_MS);
    timer.unref?.();
  });
  const ready =
    complete === undefined
      ? ceiling
      : Promise.race([new Promise<void>((resolve) => complete.once(() => resolve())), ceiling]);

  const promise = ready
    .then(work)
    .catch((error: unknown) => {
      console.warn("[matter-bridge] bridge.webrtc_signal_failed", {
        error: error instanceof Error ? error.message : String(error),
      });
    })
    .finally(() => {
      inFlightSignals.delete(promise);
    });
  inFlightSignals.add(promise);
}

export async function closeWebRtcSessionsFor(endpointId: string, reason = WebRtcTransportDefinitions.WebRtcEndReason.UserHangup): Promise<void> {
  const entry = sessionsByEndpoint.get(endpointId);
  sessionsByEndpoint.delete(endpointId);
  if (entry === undefined) {
    return;
  }
  const sessions = [...entry.live.values()];
  for (const session of sessions) detachSession(entry, session);
  for (const session of sessions) {
    try {
      await session.media.close(reason);
    } catch (error) {
      console.warn("[matter-bridge] bridge.webrtc_close_failed", {
        endpointId,
        webRtcSessionId: session.ref.webRtcSessionId,
        error: error instanceof Error ? error.message : String(error),
      });
    }
  }
}

export async function closeAllWebRtcSessions(reason = WebRtcTransportDefinitions.WebRtcEndReason.UserHangup): Promise<void> {
  for (const endpointId of [...sessionsByEndpoint.keys()]) {
    await closeWebRtcSessionsFor(endpointId, reason);
  }
  await webRtcSignallingIdle();
}

export function resetWebRtcSessions(): void {
  for (const entry of sessionsByEndpoint.values()) {
    for (const session of entry.live.values()) detachSession(entry, session);
  }
  nextSessionIdCounter = 1;
  sessionsByEndpoint.clear();
  reservedSessionIds.clear();
  inFlightSignals.clear();
}

export function restartWebRtcSessionIds(from = 1): void {
  nextSessionIdCounter = from;
}

export function webRtcSessionCount(endpointId: string): number {
  return sessionsByEndpoint.get(endpointId)?.live.size ?? 0;
}

function peerIdentity(
  context: unknown,
  runtime: EndpointRuntime | undefined,
): { fabricIndex: number; peerNodeId: bigint } {
  const address = (context as { session?: { peerAddress?: { fabricIndex?: number; nodeId?: bigint } } } | undefined)
    ?.session?.peerAddress;
  return {
    fabricIndex: Number(address?.fabricIndex ?? runtime?.fabricIndex ?? 0),
    peerNodeId: BigInt(address?.nodeId ?? 0),
  };
}

function toMatterSession(session: LiveWebRtcSession): WebRtcTransportDefinitions.WebRtcSession {
  return {
    id: session.ref.webRtcSessionId,
    peerNodeId: session.target.peerNodeId as never,
    peerEndpointId: session.target.peerEndpointId as never,
    streamUsage: session.ref.streamUsage as StreamUsage,
    metadataEnabled: false,
    ...(session.videoStreamIds.length > 0 ? { videoStreams: [...session.videoStreamIds] } : {}),
    fabricIndex: session.ref.fabricIndex as never,
  };
}

function writeCurrentSessions(
  provider: ReeveWebRtcTransportProviderServer,
  entry: EndpointSessions,
  endpointId: string,
): void {
  try {
    provider.state.currentSessions = [...entry.live.values()].map(toMatterSession);
  } catch (error) {
    console.debug("[matter-bridge] bridge.webrtc_state_write_failed", {
      endpoint: endpointId,
      aspect: "currentSessions",
      error: error instanceof Error ? error.message : String(error),
    });
  }
}

function releasePendingStreams(
  av: ReeveFullCameraServer,
  entry: EndpointSessions,
  endpointId: string,
  released: Map<number, number>,
): void {
  for (const [streamId, count] of entry.pendingStreamReleases) {
    let done = 0;
    try {
      for (; done < count; done += 1) av.videoStreamDeallocate({ videoStreamId: streamId });
    } catch (error) {
      if (StatusResponseError.is(error, Status.NotFound)) done = count;
      console.debug("[matter-bridge] bridge.webrtc_stream_release_failed", {
        endpoint: endpointId,
        videoStreamId: streamId,
        error: error instanceof Error ? error.message : String(error),
      });
    }
    if (done > 0) released.set(streamId, done);
  }
}

function settleReleasedStreams(entry: EndpointSessions, released: ReadonlyMap<number, number>): void {
  for (const [streamId, done] of released) {
    const left = (entry.pendingStreamReleases.get(streamId) ?? 0) - done;
    if (left > 0) entry.pendingStreamReleases.set(streamId, left);
    else entry.pendingStreamReleases.delete(streamId);
  }
}

const SIGNAL_DEFER_CEILING_MS = 250;

export class ReeveWebRtcTransportProviderServer extends WebRtcTransportProviderServer {
  get #runtime(): EndpointRuntime {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime?.webRtcMediaPort === undefined || runtime.requestorSignaller === undefined) {
      throw new StatusResponseError("this camera has no media plane", Status.Failure);
    }
    return runtime;
  }

  #requireSession(webRtcSessionId: number): LiveWebRtcSession {
    const entry = sessionsByEndpoint.get(this.endpoint.id);
    const session = entry?.live.get(webRtcSessionId);
    const identity = peerIdentity(this.context, getEndpointRuntime(this.endpoint.id));
    if (
      session?.ref.fabricIndex !== identity.fabricIndex ||
      session.target.peerNodeId !== identity.peerNodeId
    ) {
      throw new StatusResponseError(`WebRTC session ${webRtcSessionId} not found`, Status.NotFound);
    }
    return session;
  }

  #pinVideoStreams(requested: readonly number[]): { ids: readonly number[]; autoAllocated: boolean } {
    if (requested.length > 0) {
      return { ids: [...requested], autoAllocated: false };
    }
    const av = this.agent.get(ReeveFullCameraServer);
    const { videoStreamId } = av.videoStreamAllocate(DEFAULT_VIDEO_STREAM_REQUEST);
    return { ids: [videoStreamId], autoAllocated: true };
  }

  async #teardownSession(session: LiveWebRtcSession, reason: number): Promise<void> {
    if (!removeSession(this.endpoint.id, session)) return;
    if (session.autoAllocated) {
      const releases = sessionsByEndpoint.get(this.endpoint.id)!.pendingStreamReleases;
      for (const streamId of session.videoStreamIds) {
        releases.set(streamId, (releases.get(streamId) ?? 0) + 1);
      }
      session.releaseLedger = releases;
    }
    try {
      await session.media.close(reason);
    } catch (error) {
      console.warn("[matter-bridge] bridge.webrtc_close_failed", {
        endpointId: this.endpoint.id,
        webRtcSessionId: session.ref.webRtcSessionId,
        error: error instanceof Error ? error.message : String(error),
      });
    }
  }

  #scheduleReconciliation(): void {
    const entry = sessionsByEndpoint.get(this.endpoint.id);
    if (entry === undefined) return;
    entry.reconcileRequests += 1;
    if (entry.pendingReconcile === undefined) this.#runReconciliation(entry);
  }

  #runReconciliation(entry: EndpointSessions): void {
    const endpointId = this.endpoint.id;
    let seen = entry.reconcileRequests;
    const released = new Map<number, number>();
    const reconcile = async (): Promise<void> => {
      try {
        await this.endpoint.act(async (agent) => {
          const provider = agent.get(ReeveWebRtcTransportProviderServer);
          const av = agent.get(ReeveFullCameraServer);
          await agent.context.transaction.addResources(provider, av);
          await agent.context.transaction.begin();
          if (sessionsByEndpoint.get(endpointId) !== entry) return;
          seen = entry.reconcileRequests;
          writeCurrentSessions(provider, entry, endpointId);
          releasePendingStreams(av, entry, endpointId, released);
        });
        settleReleasedStreams(entry, released);
      } catch (error) {
        console.warn("[matter-bridge] bridge.webrtc_reconcile_failed", {
          endpoint: endpointId,
          error: error instanceof Error ? error.message : String(error),
        });
      }
    };
    const write: Promise<void> = reconcile().finally(() => {
      entry.pendingReconcile = undefined;
      if (entry.reconcileRequests !== seen && sessionsByEndpoint.get(endpointId) === entry) {
        this.#runReconciliation(entry);
      }
      inFlightStateWrites.delete(write);
    });
    inFlightStateWrites.add(write);
    entry.pendingReconcile = write;
  }

  #isCurrentSession(session: LiveWebRtcSession): boolean {
    return sessionsByEndpoint.get(this.endpoint.id)?.live.get(session.ref.webRtcSessionId) === session;
  }

  async #openSession(
    runtime: EndpointRuntime,
    webRtcSessionId: number,
    streamUsage: number,
    peerEndpointId: number,
    requestedVideoStreams: readonly number[],
  ): Promise<LiveWebRtcSession> {
    try {
      return await this.#registerSession(runtime, webRtcSessionId, streamUsage, peerEndpointId, requestedVideoStreams);
    } finally {
      reservedSessionIds.delete(webRtcSessionId);
    }
  }

  async #registerSession(
    runtime: EndpointRuntime,
    webRtcSessionId: number,
    streamUsage: number,
    peerEndpointId: number,
    requestedVideoStreams: readonly number[],
  ): Promise<LiveWebRtcSession> {
    const identity = peerIdentity(this.context, runtime);
    const fabrics = this.env.get(FabricManager);
    const fabricIndex = FabricIndex(identity.fabricIndex);
    // Local endpoint actions use the runtime fallback. Remote interactions must still belong to a fabric.
    const remote = "session" in this.context;
    const fabric = fabrics.maybeFor(fabricIndex);
    if (remote && (fabric === undefined || leavingFabrics.has(fabric))) {
      throw new StatusResponseError("the camera session's fabric has been removed", Status.UnsupportedAccess);
    }
    const pinned = this.#pinVideoStreams(requestedVideoStreams);
    const ref: WebRtcSessionRef = {
      webRtcSessionId,
      logicalDeviceId: runtime.member.reeveDeviceId,
      fabricIndex: identity.fabricIndex,
      streamUsage,
    };
    const target: RequestorTarget = {
      webRtcSessionId,
      fabricIndex: identity.fabricIndex,
      peerNodeId: identity.peerNodeId,
      peerEndpointId,
    };
    const ended = new AbortController();
    const candidates = new IceCandidateGate(runtime.requestorSignaller!.forSession(target, ended.signal));
    const egress = candidates.egress;
    let media: WebRtcMediaSession;
    let registered: LiveWebRtcSession | undefined;
    let tracked = fabricSessions.get(fabrics);
    if (tracked === undefined) fabricSessions.set(fabrics, (tracked = new Set()));
    const fabricSession: FabricSession = {
      fabricIndex,
      revoke: async () => {
        if (registered === undefined) {
          candidates.drop();
          ended.abort();
          return;
        }
        const entry = sessionsByEndpoint.get(this.endpoint.id);
        await this.#teardownSession(registered, FABRIC_REMOVED_REASON);
        this.#scheduleReconciliation();
        while (entry?.pendingReconcile !== undefined) await entry.pendingReconcile;
      },
    };
    tracked.add(fabricSession);
    const forgetFabricSession = () => { tracked.delete(fabricSession); };
    try {
      media = await runtime.webRtcMediaPort!.open(ref, egress, (_reason) => {
        const entry = sessionsByEndpoint.get(this.endpoint.id);
        const session = entry?.live.get(webRtcSessionId);
        if (session !== undefined && session.media === media) {
          const cleanup = Promise.resolve()
            .then(() => this.#teardownSession(session, _reason))
            .then(() => this.#scheduleReconciliation())
            .catch((error: unknown) => {
              console.warn("[matter-bridge] bridge.webrtc_end_apply_failed", {
                endpoint: this.endpoint.id,
                webRtcSessionId,
                error: error instanceof Error ? error.message : String(error),
              });
            })
            .finally(() => {
              inFlightStateWrites.delete(cleanup);
            });
          inFlightStateWrites.add(cleanup);
        }
      }, ended.signal);
    } catch (error) {
      forgetFabricSession();
      candidates.drop();
      if (ended.signal.aborted) {
        throw new StatusResponseError("the camera session's fabric has been removed", Status.UnsupportedAccess);
      }
      console.warn("[matter-bridge] bridge.webrtc_open_failed", {
        endpoint: this.endpoint.id,
        logicalDeviceId: ref.logicalDeviceId,
        error: error instanceof Error ? error.message : String(error),
      });
      ended.abort();
      throw new StatusResponseError("the camera could not open a media session", Status.Failure);
    }
    if (ended.signal.aborted || (remote && !fabrics.has(fabricIndex))) {
      forgetFabricSession();
      candidates.drop();
      ended.abort();
      await media.close(FABRIC_REMOVED_REASON);
      // Throwing rolls back the allocation in this command's transaction.
      throw new StatusResponseError("the camera session's fabric has been removed", Status.UnsupportedAccess);
    }
    const session: LiveWebRtcSession = {
      ref,
      target,
      egress,
      ended,
      candidates,
      media,
      videoStreamIds: pinned.ids,
      autoAllocated: pinned.autoAllocated,
      forgetFabricSession,
    };
    registered = session;
    sessionsFor(this.endpoint.id).live.set(webRtcSessionId, session);
    return session;
  }

  async #discardSession(session: LiveWebRtcSession): Promise<void> {
    if (!removeSession(this.endpoint.id, session)) {
      const ledger = session.releaseLedger;
      if (ledger !== undefined) {
        for (const streamId of session.videoStreamIds) {
          const left = (ledger.get(streamId) ?? 0) - 1;
          if (left > 0) ledger.set(streamId, left);
          else ledger.delete(streamId);
        }
      }
      return;
    }
    try {
      await session.media.close(WebRtcTransportDefinitions.WebRtcEndReason.OutOfResources);
    } catch (error) {
      console.warn("[matter-bridge] bridge.webrtc_discard_failed", {
        endpoint: this.endpoint.id,
        webRtcSessionId: session.ref.webRtcSessionId,
        error: error instanceof Error ? error.message : String(error),
      });
    }
  }

  #nextSessionId(): number {
    let candidate = nextSessionIdCounter;
    while (sessionIdInUse(candidate)) {
      candidate = candidate >= 0xffff ? 1 : candidate + 1;
    }
    nextSessionIdCounter = candidate >= 0xffff ? 1 : candidate + 1;
    reservedSessionIds.add(candidate);
    return candidate;
  }

  override async solicitOffer(
    request: WebRtcTransportProvider.SolicitOfferRequest,
  ): Promise<WebRtcTransportProvider.SolicitOfferResponse> {
    const runtime = this.#runtime;
    const webRtcSessionId = this.#nextSessionId();
    const session = await this.#openSession(
      runtime,
      webRtcSessionId,
      request.streamUsage,
      Number(request.originatingEndpointId),
      request.videoStreams ?? [],
    );
    this.#scheduleReconciliation();

    deferSignal(this.context, async () => {
      if (!this.#isCurrentSession(session)) return;
      try {
        const sdp = await session.media.createOffer();
        if (this.#isCurrentSession(session)) {
          await session.egress.offer(sdp);
          await session.candidates.release();
        }
      } catch (error) {
        await this.#teardownSession(session, WebRtcTransportDefinitions.WebRtcEndReason.MediaTimeout);
        this.#scheduleReconciliation();
        throw error;
      }
    });

    return {
      webRtcSessionId,
      deferredOffer: false,
    };
  }

  override async provideOffer(
    request: WebRtcTransportProvider.ProvideOfferRequest,
  ): Promise<WebRtcTransportProvider.ProvideOfferResponse> {
    const runtime = this.#runtime;
    const existing = request.webRtcSessionId === null ? undefined : this.#requireSession(request.webRtcSessionId);
    const session =
      existing ??
      (await this.#openSession(
        runtime,
        this.#nextSessionId(),
        request.streamUsage ?? StreamUsage.LiveView,
        Number(request.originatingEndpointId ?? 0),
        request.videoStreams ?? [],
      ));
    let answerSdp: string;
    try {
      if (!this.#isCurrentSession(session)) {
        throw new StatusResponseError("the camera session has ended", Status.NotFound);
      }
      answerSdp = await session.media.acceptOffer(request.sdp);
    } catch (error) {
      if (existing === undefined) {
        await this.#discardSession(session);
        this.#scheduleReconciliation();
      }
      if (error instanceof WebRtcOfferUnsupportedError) {
        throw new StatusResponseError(error.message, Status.DynamicConstraintError);
      }
      throw error;
    }
    this.#scheduleReconciliation();
    deferSignal(this.context, async () => {
      if (!this.#isCurrentSession(session)) return;
      try {
        await session.egress.answer(answerSdp);
        await session.candidates.release();
      } catch (error) {
        if (existing === undefined) {
          await this.#teardownSession(session, WebRtcTransportDefinitions.WebRtcEndReason.MediaTimeout);
          this.#scheduleReconciliation();
        }
        throw error;
      }
    });

    return { webRtcSessionId: session.ref.webRtcSessionId };
  }

  override async provideAnswer(request: WebRtcTransportProvider.ProvideAnswerRequest): Promise<void> {
    const session = this.#requireSession(request.webRtcSessionId);
    await session.media.acceptAnswer(request.sdp);
  }

  override async provideIceCandidates(request: WebRtcTransportProvider.ProvideIceCandidatesRequest): Promise<void> {
    const session = this.#requireSession(request.webRtcSessionId);
    const candidates: WebRtcIceCandidate[] = request.iceCandidates.map((c) => ({
      candidate: c.candidate,
      sdpMid: c.sdpMid ?? null,
      sdpmLineIndex: c.sdpmLineIndex ?? null,
    }));
    await session.media.addIceCandidates(candidates);
  }

  override async endSession(request: WebRtcTransportProvider.EndSessionRequest): Promise<void> {
    const session = this.#requireSession(request.webRtcSessionId);
    await this.#teardownSession(session, request.reason);
    this.#scheduleReconciliation();
  }
}
