import { WebRtcTransportDefinitions } from "@matter/main/clusters/web-rtc-transport-definitions";

import type { CameraStreamHandle, CameraStreamPort } from "../bridge/BackendCameraStream.js";
import type {
  WebRtcIceCandidate,
  WebRtcMediaPort,
  WebRtcMediaSession,
  WebRtcSessionRef,
  WebRtcSignalEgress,
} from "../bridge/WebRtcMediaPort.js";
import { Fmp4Demuxer, type H264Sample } from "./fmp4.js";
import { planAnswer } from "./sdpOffer.js";
import {
  nodeDataChannelBackend,
  RTP_VIDEO_CLOCK_HZ,
  type RtcBackend,
  type RtcPeer,
  type RtcVideoTrack,
  type RtcVideoTrackInit,
} from "./rtcBackend.js";

const DEFAULT_PAYLOAD_TYPE = 96;
const OWN_OFFER_MID = "video";

const SendOutcome = {
  Sent: 0,
  SessionClosed: 1,
  TrackClosed: 2,
} as const;
type SendOutcome = (typeof SendOutcome)[keyof typeof SendOutcome];
export const WEBRTC_SESSION_TIMEOUT_MS = 30_000;


export interface NodeDataChannelMediaPortOptions {
  readonly streams: CameraStreamPort;
  readonly backend?: RtcBackend;
  readonly udpPort?: number;
  readonly bindAddress?: string;
  readonly payloadType?: number;
}

export class NodeDataChannelMediaPort implements WebRtcMediaPort {
  readonly #streams: CameraStreamPort;
  readonly #backend: RtcBackend;
  readonly #options: NodeDataChannelMediaPortOptions;
  #nextSsrc = 0x52_65_00_00;

  constructor(options: NodeDataChannelMediaPortOptions) {
    this.#streams = options.streams;
    this.#backend = options.backend ?? nodeDataChannelBackend();
    this.#options = options;
  }

  async open(
    session: WebRtcSessionRef,
    egress: WebRtcSignalEgress,
    onEnded?: (reason: number) => void,
    signal?: AbortSignal,
  ): Promise<WebRtcMediaSession> {
    signal?.throwIfAborted();
    const peer = this.#backend.createPeer(`reeve-camera-${session.webRtcSessionId}`, {
      iceServers: [],
      enableIceUdpMux: true,
      ...(this.#options.udpPort === undefined
        ? {}
        : { portRangeBegin: this.#options.udpPort, portRangeEnd: this.#options.udpPort }),
      ...(this.#options.bindAddress === undefined ? {} : { bindAddress: this.#options.bindAddress }),
    });

    try {
      const ssrc = this.#nextSsrc++;
      peer.onLocalCandidate((candidate, mid) => {
        void egress
          .iceCandidates([{ candidate, sdpMid: mid, sdpmLineIndex: null }])
          .catch((error: unknown) =>
            console.debug("[matter-bridge] media.ice_push_failed", { error }),
          );
      });

      const handle = await this.#streams.open(session.logicalDeviceId, session.fabricIndex, signal);
      if (signal?.aborted) {
        handle.close();
        signal.throwIfAborted();
      }

      return new NodeDataChannelMediaSession({
        session,
        egress,
        peer,
        ssrc,
        ownOfferPayloadType: this.#options.payloadType ?? DEFAULT_PAYLOAD_TYPE,
        handle,
        onEnded,
      });
    } catch (error) {
      peer.close();
      throw error;
    }
  }
}

interface SessionParts {
  readonly session: WebRtcSessionRef;
  readonly egress: WebRtcSignalEgress;
  readonly peer: RtcPeer;
  readonly ssrc: number;
  readonly ownOfferPayloadType: number;
  readonly handle: CameraStreamHandle;
  readonly onEnded: ((reason: number) => void) | undefined;
}

class NodeDataChannelMediaSession implements WebRtcMediaSession {
  readonly #parts: SessionParts;
  #closed = false;
  #pumping = false;
  #connected = false;
  #timeout: ReturnType<typeof setTimeout> | undefined;
  #hasRemoteDescription = false;
  readonly #queuedCandidates: { candidate: string; mid: string }[] = [];
  #track: RtcVideoTrack | undefined;

  constructor(parts: SessionParts) {
    this.#parts = parts;
    parts.peer.onStateChange((state) => {
      if (state === "connected") {
        this.#connected = true;
        this.#clearTimeout();
      } else if (state === "failed" || state === "closed") {
        void this.#end(WebRtcTransportDefinitions.WebRtcEndReason.MediaTimeout, true);
      } else if (state === "disconnected") {
        this.#connected = false;
        this.#armTimeout();
      }
    });
  }

  async acceptOffer(sdp: string): Promise<string> {
    if (this.#track === undefined) {
      const plan = planAnswer(sdp);
      for (const idle of plan.idle) {
        this.#parts.peer.addIdleMedia({
          kind: idle.kind,
          mid: idle.mid,
          payloadType: idle.format.payloadType,
          encoding: idle.format.encoding,
          fmtp: idle.format.fmtp,
        });
      }
      this.#addTrack({ mid: plan.video.mid, payloadType: plan.video.payloadType, fmtp: plan.video.fmtp });
    }
    this.#armTimeout();
    this.#setRemoteDescription(sdp, "offer");
    return this.#parts.peer.createLocalDescription("answer");
  }

  createOffer(): Promise<string> {
    if (this.#track === undefined) {
      this.#addTrack({ mid: OWN_OFFER_MID, payloadType: this.#parts.ownOfferPayloadType });
    }
    this.#armTimeout();
    return this.#parts.peer.createLocalDescription("offer");
  }

  #addTrack(negotiated: Pick<RtcVideoTrackInit, "mid" | "payloadType" | "fmtp">): void {
    const track = this.#parts.peer.addVideoTrack({
      ...negotiated,
      direction: "SendOnly",
      codec: "H264",
      ssrc: this.#parts.ssrc,
      cname: `reeve-${this.#parts.session.webRtcSessionId}`,
    });
    this.#track = track;
    track.onOpen(() => this.#startPump());
    track.onClosed(() => void this.#end(WebRtcTransportDefinitions.WebRtcEndReason.MediaTimeout, true));
  }

  async acceptAnswer(sdp: string): Promise<void> {
    this.#setRemoteDescription(sdp, "answer");
    this.#armTimeout();
  }

  async addIceCandidates(candidates: readonly WebRtcIceCandidate[]): Promise<void> {
    for (const candidate of candidates) {
      if (candidate.candidate.length === 0) {
        continue;
      }
      const pending = { candidate: candidate.candidate, mid: candidate.sdpMid ?? "0" };
      if (!this.#hasRemoteDescription) {
        this.#queuedCandidates.push(pending);
        continue;
      }
      this.#addRemoteCandidate(pending);
    }
  }

  #setRemoteDescription(sdp: string, type: "offer" | "answer"): void {
    this.#parts.peer.setRemoteDescription(sdp, type);
    this.#hasRemoteDescription = true;
    for (const pending of this.#queuedCandidates.splice(0)) {
      this.#addRemoteCandidate(pending);
    }
  }

  #addRemoteCandidate(pending: { candidate: string; mid: string }): void {
    try {
      this.#parts.peer.addRemoteCandidate(pending.candidate, pending.mid);
    } catch (error) {
      console.debug("[matter-bridge] media.remote_candidate_rejected", {
        webRtcSessionId: this.#parts.session.webRtcSessionId,
        error,
      });
    }
  }

  async close(_reason: number): Promise<void> {
    await this.#end(_reason, false);
  }

  #armTimeout(): void {
    if (this.#connected || this.#closed) return;
    this.#clearTimeout();
    this.#timeout = setTimeout(() => {
      void this.#end(WebRtcTransportDefinitions.WebRtcEndReason.MediaTimeout, true);
    }, WEBRTC_SESSION_TIMEOUT_MS);
    this.#timeout.unref?.();
  }

  #clearTimeout(): void {
    if (this.#timeout !== undefined) clearTimeout(this.#timeout);
    this.#timeout = undefined;
  }

  async #end(reason: number, signalController: boolean): Promise<void> {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    this.#clearTimeout();
    try {
      this.#parts.handle.close();
    } catch (error) {
      console.debug("[matter-bridge] media.stream_close_failed", { error });
    }
    try {
      this.#track?.close();
    } catch (error) {
      console.debug("[matter-bridge] media.track_close_failed", { error });
    }
    try {
      this.#parts.peer.close();
    } catch (error) {
      console.debug("[matter-bridge] media.peer_close_failed", { error });
    }
    try {
      this.#parts.onEnded?.(reason);
    } catch (error) {
      console.warn("[matter-bridge] media.end_callback_failed", { error });
    }
    if (signalController) {
      try {
        await this.#parts.egress.end(reason);
      } catch (error) {
        console.debug("[matter-bridge] media.end_push_failed", { error });
      }
    }
  }

  #startPump(): void {
    if (this.#closed || this.#pumping) {
      return;
    }
    this.#pumping = true;
    void this.#pump();
  }

  async #pump(): Promise<void> {
    const { handle, session } = this.#parts;
    const track = this.#track!;
    const demuxer = new Fmp4Demuxer();
    const drops = { dropping: false, dropped: 0 };
    let bytes = 0;
    let failed = false;

    try {
      for await (const chunk of handle.chunks) {
        if (this.#closed) {
          return;
        }
        bytes += chunk.length;
        const samples = demuxer.push(chunk);
        if (samples.length === 0) {
          continue;
        }
        const timescale = demuxer.timescale;
        if (timescale === undefined || timescale <= 0) {
          continue;
        }

        const outcome = this.#sendSamples(samples, timescale, track, drops);
        if (outcome === SendOutcome.TrackClosed) {
          await this.#end(WebRtcTransportDefinitions.WebRtcEndReason.MediaTimeout, true);
          return;
        }
        if (outcome === SendOutcome.SessionClosed) {
          return;
        }
      }
    } catch (error) {
      failed = true;
      if (!this.#closed) {
        console.warn("[matter-bridge] media.stream_failed", {
          logicalDeviceId: session.logicalDeviceId,
          webRtcSessionId: session.webRtcSessionId,
          error,
        });
      }
    } finally {
      this.#logPumpEnd(drops.dropped, failed, bytes);
      if (!this.#closed) {
        await this.#end(WebRtcTransportDefinitions.WebRtcEndReason.MediaTimeout, true);
      }
    }
  }

  #sendSamples(
    samples: readonly H264Sample[],
    timescale: number,
    track: RtcVideoTrack,
    drops: { dropping: boolean; dropped: number },
  ): SendOutcome {
    for (const sample of samples) {
      if (this.#closed) {
        return SendOutcome.SessionClosed;
      }
      if (!track.isOpen()) {
        return SendOutcome.TrackClosed;
      }
      if (drops.dropping && !sample.isKeyFrame) {
        drops.dropped += 1;
        continue;
      }
      const accepted = track.sendFrame(
        sample.data,
        Math.round((sample.timestampTicks * RTP_VIDEO_CLOCK_HZ) / timescale),
      );
      drops.dropping = !accepted;
      if (!accepted) {
        drops.dropped += 1;
      }
    }
    return SendOutcome.Sent;
  }

  #logPumpEnd(dropped: number, failed: boolean, bytes: number): void {
    const { session } = this.#parts;
    if (dropped > 0) {
      console.info("[matter-bridge] media.frames_dropped", {
        logicalDeviceId: session.logicalDeviceId,
        webRtcSessionId: session.webRtcSessionId,
        dropped,
      });
    }
    if (!this.#closed && !failed) {
      console.warn("[matter-bridge] media.stream_ended_early", {
        logicalDeviceId: session.logicalDeviceId,
        webRtcSessionId: session.webRtcSessionId,
        bytes,
      });
    }
  }
}
