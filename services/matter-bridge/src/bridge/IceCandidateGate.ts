import type { WebRtcIceCandidate, WebRtcSignalEgress } from "./WebRtcMediaPort.js";

interface HeldBatch {
  readonly candidates: readonly WebRtcIceCandidate[];
  readonly settle: (error?: unknown) => void;
}

export class IceCandidateGate {
  readonly egress: WebRtcSignalEgress;
  readonly #target: WebRtcSignalEgress;
  #state: "holding" | "flushing" | "open" | "dropped" = "holding";
  readonly #held: HeldBatch[] = [];

  constructor(target: WebRtcSignalEgress) {
    this.#target = target;
    this.egress = {
      offer: (sdp) => target.offer(sdp),
      answer: (sdp) => target.answer(sdp),
      end: (reason) => target.end(reason),
      iceCandidates: (candidates) => this.#push(candidates),
    };
  }

  async release(): Promise<void> {
    if (this.#state !== "holding") return;
    this.#state = "flushing";
    for (let next = this.#held.shift(); next !== undefined; next = this.#held.shift()) {
      try {
        await this.#target.iceCandidates(next.candidates);
        next.settle();
      } catch (error) {
        next.settle(error);
      }
    }
    if (this.#state === "flushing") this.#state = "open";
  }

  drop(): void {
    this.#state = "dropped";
    for (const held of this.#held.splice(0)) held.settle();
  }

  #push(candidates: readonly WebRtcIceCandidate[]): Promise<void> {
    if (this.#state === "open") return this.#target.iceCandidates(candidates);
    if (this.#state === "dropped") return Promise.resolve();
    return new Promise<void>((resolve, reject) => {
      this.#held.push({ candidates, settle: (error) => (error === undefined ? resolve() : reject(error instanceof Error ? error : new Error("Delivering the ICE candidates failed.", { cause: error }))) });
    });
  }
}
