import type {
  MatterBridgeCanonicalCommand,
  MatterBridgeCommandResponse,
} from "../src/protocol/index.js";
import {
  type CommandSink,
  CommandTimeoutError,
} from "../src/bridge/CommandSink.js";
import type { SceneSink } from "../src/bridge/SceneSink.js";
import type { CapturedSnapshot, SnapshotSource } from "../src/bridge/SnapshotSource.js";
import type {
  WebRtcIceCandidate,
  WebRtcMediaPort,
  WebRtcMediaSession,
  WebRtcSessionRef,
  WebRtcSignalEgress,
} from "../src/bridge/WebRtcMediaPort.js";
import type { RequestorSignaller, RequestorTarget } from "../src/matter/RequestorSignaller.js";
import { ExposureStore, InMemoryExposurePersistence } from "../src/bridge/ExposureStore.js";

export function createTestExposureStore(): ExposureStore {
  return new ExposureStore(new InMemoryExposurePersistence());
}

export class FakeCommandSink implements CommandSink {
  readonly published: MatterBridgeCanonicalCommand[] = [];
  readonly awaited: MatterBridgeCanonicalCommand[] = [];
  nextResponse: Partial<MatterBridgeCommandResponse> | "timeout" = { success: true };

  publish(command: MatterBridgeCanonicalCommand): void {
    this.published.push(command);
  }

  async publishAndAwait(
    command: MatterBridgeCanonicalCommand,
    timeoutMs = 3000,
  ): Promise<MatterBridgeCommandResponse> {
    this.awaited.push(command);
    if (this.nextResponse === "timeout") {
      throw new CommandTimeoutError(command.correlationId, timeoutMs);
    }
    return {
      correlationId: command.correlationId,
      success: this.nextResponse.success ?? true,
      ...(this.nextResponse.status !== undefined ? { status: this.nextResponse.status } : {}),
      ...(this.nextResponse.errorCode !== undefined ? { errorCode: this.nextResponse.errorCode } : {}),
    };
  }
}

export class FakeSceneSink implements SceneSink {
  readonly activations: Array<{ sceneId: string; fabricIndex: number }> = [];

  activate(sceneId: string, fabricIndex: number): void {
    this.activations.push({ sceneId, fabricIndex });
  }
}

export class FakeSnapshotSource implements SnapshotSource {
  readonly requested: string[] = [];
  nextError: string | undefined;

  async capture(logicalDeviceId: string): Promise<CapturedSnapshot> {
    this.requested.push(logicalDeviceId);
    if (this.nextError !== undefined) {
      throw new Error(this.nextError);
    }
    return { data: ONE_PIXEL_JPEG, width: 1, height: 1 };
  }
}

export const ONE_PIXEL_JPEG = new Uint8Array([
  0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
  0x00, 0x01, 0x00, 0x00, 0xff, 0xd9,
]);

export class FakeWebRtcMediaPort implements WebRtcMediaPort {
  readonly opened: WebRtcSessionRef[] = [];
  readonly sessions: FakeWebRtcMediaSession[] = [];
  nextOpenError: string | undefined;
  onClose: ((session: FakeWebRtcMediaSession) => void) | undefined;
  acceptOfferError: string | undefined;
  acceptOfferHook: ((session: FakeWebRtcMediaSession) => Promise<void> | void) | undefined;
  openHook: (() => Promise<void> | void) | undefined;

  async open(
    session: WebRtcSessionRef,
    egress: WebRtcSignalEgress,
    onEnded?: (reason: number) => void,
  ): Promise<WebRtcMediaSession> {
    await this.openHook?.();
    if (this.nextOpenError !== undefined) {
      throw new Error(this.nextOpenError);
    }
    this.opened.push(session);
    const fake = new FakeWebRtcMediaSession(session, egress, onEnded, () => this.onClose?.(fake));
    fake.acceptOfferError = this.acceptOfferError;
    fake.acceptOfferHook = this.acceptOfferHook;
    this.sessions.push(fake);
    return fake;
  }

  sessionFor(logicalDeviceId: string, webRtcSessionId: number): FakeWebRtcMediaSession | undefined {
    return this.sessions.find(
      (s) => s.ref.logicalDeviceId === logicalDeviceId && s.ref.webRtcSessionId === webRtcSessionId,
    );
  }
}

export class FakeWebRtcMediaSession implements WebRtcMediaSession {
  readonly remoteOffers: string[] = [];
  readonly remoteAnswers: string[] = [];
  readonly remoteCandidates: WebRtcIceCandidate[] = [];
  closedWith: number | undefined;
  closeCalls = 0;
  acceptOfferError: string | undefined;
  acceptOfferHook: ((session: FakeWebRtcMediaSession) => Promise<void> | void) | undefined;

  constructor(
    readonly ref: WebRtcSessionRef,
    readonly egress: WebRtcSignalEgress,
    private readonly onEnded?: (reason: number) => void,
    private readonly onClose?: () => void,
  ) {}

  endUnexpectedly(reason: number): void {
    this.onEnded?.(reason);
  }

  async acceptOffer(sdp: string): Promise<string> {
    this.remoteOffers.push(sdp);
    await this.acceptOfferHook?.(this);
    if (this.acceptOfferError !== undefined) {
      throw new Error(this.acceptOfferError);
    }
    return `v=0\r\no=- ${this.ref.webRtcSessionId} 0 IN IP4 0.0.0.0\r\ns=reeve-answer\r\n`;
  }

  async createOffer(): Promise<string> {
    return `v=0\r\no=- ${this.ref.webRtcSessionId} 0 IN IP4 0.0.0.0\r\ns=reeve-offer\r\n`;
  }

  async acceptAnswer(sdp: string): Promise<void> {
    this.remoteAnswers.push(sdp);
  }

  async addIceCandidates(candidates: readonly WebRtcIceCandidate[]): Promise<void> {
    this.remoteCandidates.push(...candidates);
  }

  async close(reason: number): Promise<void> {
    this.closeCalls += 1;
    this.closedWith = reason;
    this.onClose?.();
  }
}

export class FakeRequestorSignaller implements RequestorSignaller {
  readonly offers: Array<{ target: RequestorTarget; sdp: string }> = [];
  readonly answers: Array<{ target: RequestorTarget; sdp: string }> = [];
  readonly candidates: Array<{ target: RequestorTarget; candidates: readonly WebRtcIceCandidate[] }> = [];
  readonly ends: Array<{ target: RequestorTarget; reason: number }> = [];
  readonly endedSignals: AbortSignal[] = [];
  readonly log: string[] = [];
  nextOfferError: string | undefined;
  nextAnswerError: string | undefined;
  onPushFailure: (() => void) | undefined;
  beforePush: (() => Promise<void>) | undefined;

  forSession(target: RequestorTarget, ended?: AbortSignal): WebRtcSignalEgress {
    if (ended !== undefined) this.endedSignals.push(ended);
    return {
      offer: async (sdp: string) => {
        await this.beforePush?.();
        if (this.nextOfferError !== undefined) {
          const error = this.nextOfferError;
          this.nextOfferError = undefined;
          this.onPushFailure?.();
          throw new Error(error);
        }
        this.offers.push({ target, sdp });
        this.log.push("offer");
      },
      answer: async (sdp: string) => {
        await this.beforePush?.();
        if (this.nextAnswerError !== undefined) {
          const error = this.nextAnswerError;
          this.nextAnswerError = undefined;
          this.onPushFailure?.();
          throw new Error(error);
        }
        this.answers.push({ target, sdp });
        this.log.push("answer");
      },
      iceCandidates: async (candidates: readonly WebRtcIceCandidate[]) => {
        this.candidates.push({ target, candidates });
        this.log.push(`candidates:${candidates.map((c) => c.candidate).join(",")}`);
      },
      end: async (reason: number) => {
        this.ends.push({ target, reason });
      },
    };
  }
}
