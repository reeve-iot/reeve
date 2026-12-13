export interface WebRtcIceCandidate {
  readonly candidate: string;
  readonly sdpMid: string | null;
  readonly sdpmLineIndex: number | null;
}

export interface WebRtcSessionRef {
  readonly webRtcSessionId: number;
  readonly logicalDeviceId: string;
  readonly fabricIndex: number;
  readonly streamUsage: number;
}

export interface WebRtcSignalEgress {
  offer(sdp: string): Promise<void>;
  answer(sdp: string): Promise<void>;
  iceCandidates(candidates: readonly WebRtcIceCandidate[]): Promise<void>;
  end(reason: number): Promise<void>;
}

export interface WebRtcMediaSession {
  acceptOffer(sdp: string): Promise<string>;
  createOffer(): Promise<string>;
  acceptAnswer(sdp: string): Promise<void>;
  addIceCandidates(candidates: readonly WebRtcIceCandidate[]): Promise<void>;
  close(reason: number): Promise<void>;
}

export class WebRtcOfferUnsupportedError extends Error {
  override readonly name = "WebRtcOfferUnsupportedError";
}

export interface WebRtcMediaPort {
  open(
    session: WebRtcSessionRef,
    egress: WebRtcSignalEgress,
    onEnded?: (reason: number) => void,
    signal?: AbortSignal,
  ): Promise<WebRtcMediaSession>;
}
