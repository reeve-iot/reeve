import {
  Audio,
  H264RtpPacketizer,
  PeerConnection,
  RtcpNackResponder,
  RtcpSrReporter,
  RtpPacketizationConfig,
  Video,
  type Track,
} from "node-datachannel";

export const RTP_VIDEO_CLOCK_HZ = 90_000;

const LOCAL_DESCRIPTION_TIMEOUT_MS = 5000;

export interface RtcPeerConfig {
  readonly iceServers: readonly never[];
  readonly enableIceUdpMux: boolean;
  readonly portRangeBegin?: number;
  readonly portRangeEnd?: number;
  readonly bindAddress?: string;
}

export interface RtcVideoTrackInit {
  readonly mid: string;
  readonly direction: "SendOnly";
  readonly codec: "H264";
  readonly payloadType: number;
  readonly fmtp?: string | undefined;
  readonly ssrc: number;
  readonly cname: string;
}

export interface RtcIdleMediaInit {
  readonly kind: "audio" | "video";
  readonly mid: string;
  readonly payloadType: number;
  readonly encoding: string;
  readonly fmtp?: string | undefined;
}

export interface RtcVideoTrack {
  onOpen(callback: () => void): void;
  onClosed(callback: () => void): void;
  isOpen(): boolean;
  sendFrame(data: Uint8Array, timestamp90k: number): boolean;
  close(): void;
}

export interface RtcPeer {
  addVideoTrack(init: RtcVideoTrackInit): RtcVideoTrack;
  addIdleMedia(init: RtcIdleMediaInit): void;
  setRemoteDescription(sdp: string, type: "offer" | "answer"): void;
  createLocalDescription(type: "offer" | "answer"): Promise<string>;
  addRemoteCandidate(candidate: string, mid: string): void;
  onLocalCandidate(callback: (candidate: string, mid: string) => void): void;
  onStateChange(callback: (state: string) => void): void;
  close(): void;
}

export interface RtcBackend {
  createPeer(name: string, config: RtcPeerConfig): RtcPeer;
}

export function nodeDataChannelBackend(): RtcBackend {
  return {
    createPeer(name, config) {
      return new NodeDataChannelPeer(name, config);
    },
  };
}

interface DescriptionWaiter {
  readonly type: "offer" | "answer";
  readonly resolve: (sdp: string) => void;
  readonly reject: (error: Error) => void;
  readonly timer: ReturnType<typeof setTimeout>;
}

class NodeDataChannelPeer implements RtcPeer {
  readonly #peer: PeerConnection;
  readonly #waiters = new Set<DescriptionWaiter>();
  #local: { type: string; sdp: string } | undefined;
  #closed = false;
  readonly #stateCallbacks = new Set<(state: string) => void>();
  readonly #idleTracks: Track[] = [];

  constructor(name: string, config: RtcPeerConfig) {
    this.#peer = new PeerConnection(name, {
      iceServers: [...config.iceServers],
      enableIceUdpMux: config.enableIceUdpMux,
      ...(config.portRangeBegin === undefined ? {} : { portRangeBegin: config.portRangeBegin }),
      ...(config.portRangeEnd === undefined ? {} : { portRangeEnd: config.portRangeEnd }),
      ...(config.bindAddress === undefined ? {} : { bindAddress: config.bindAddress }),
    });

    this.#peer.onLocalDescription((sdp, type) => {
      this.#local = { type, sdp };
      for (const waiter of this.#waiters) {
        if (waiter.type === type) {
          this.#waiters.delete(waiter);
          clearTimeout(waiter.timer);
          waiter.resolve(sdp);
        }
      }
    });
    this.#peer.onStateChange((state) => {
      for (const callback of this.#stateCallbacks) callback(state);
    });
  }

  addVideoTrack(init: RtcVideoTrackInit): RtcVideoTrack {
    const media = new Video(init.mid, init.direction);
    const profile: [] | [string] = init.fmtp === undefined ? [] : [init.fmtp];
    media.addH264Codec(init.payloadType, ...profile);
    media.addSSRC(init.ssrc, init.cname);
    const track = this.#peer.addTrack(media);

    const rtpConfig = new RtpPacketizationConfig(
      init.ssrc,
      init.cname,
      init.payloadType,
      RTP_VIDEO_CLOCK_HZ,
    );

    const packetizer = new H264RtpPacketizer("Length", rtpConfig);
    packetizer.addToChain(new RtcpSrReporter(rtpConfig));
    packetizer.addToChain(new RtcpNackResponder());
    track.setMediaHandler(packetizer);

    return new NodeDataChannelTrack(track, rtpConfig);
  }

  addIdleMedia(init: RtcIdleMediaInit): void {
    const profile: [] | [string] = init.fmtp === undefined ? [] : [init.fmtp];
    if (init.kind === "audio") {
      const media = new Audio(init.mid, "Inactive");
      media.addAudioCodec(init.payloadType, init.encoding, ...profile);
      this.#idleTracks.push(this.#peer.addTrack(media));
    } else {
      const media = new Video(init.mid, "Inactive");
      media.addVideoCodec(init.payloadType, init.encoding, ...profile);
      this.#idleTracks.push(this.#peer.addTrack(media));
    }
  }

  setRemoteDescription(sdp: string, type: "offer" | "answer"): void {
    this.#peer.setRemoteDescription(sdp, type);
  }

  createLocalDescription(type: "offer" | "answer"): Promise<string> {
    if (this.#local?.type === type) {
      return Promise.resolve(this.#local.sdp);
    }
    return new Promise<string>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#waiters.delete(waiter);
        reject(new Error(`The peer produced no local ${type} within ${LOCAL_DESCRIPTION_TIMEOUT_MS} ms.`));
      }, LOCAL_DESCRIPTION_TIMEOUT_MS);
      timer.unref?.();
      const waiter: DescriptionWaiter = { type, resolve, reject, timer };
      this.#waiters.add(waiter);

      if (type === "offer") {
        this.#peer.setLocalDescription("offer");
      }
    });
  }

  addRemoteCandidate(candidate: string, mid: string): void {
    this.#peer.addRemoteCandidate(candidate, mid);
  }

  onLocalCandidate(callback: (candidate: string, mid: string) => void): void {
    this.#peer.onLocalCandidate(callback);
  }

  onStateChange(callback: (state: string) => void): void {
    this.#stateCallbacks.add(callback);
  }

  close(): void {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    for (const waiter of this.#waiters) {
      clearTimeout(waiter.timer);
      waiter.reject(new Error("The peer connection was closed."));
    }
    this.#waiters.clear();
    for (const track of this.#idleTracks.splice(0)) track.close();
    this.#peer.close();
  }
}

class NodeDataChannelTrack implements RtcVideoTrack {
  readonly #track: Track;
  readonly #rtpConfig: RtpPacketizationConfig;

  constructor(track: Track, rtpConfig: RtpPacketizationConfig) {
    this.#track = track;
    this.#rtpConfig = rtpConfig;
  }

  onOpen(callback: () => void): void {
    this.#track.onOpen(callback);
  }

  onClosed(callback: () => void): void {
    this.#track.onClosed(callback);
  }

  isOpen(): boolean {
    return this.#track.isOpen();
  }

  sendFrame(data: Uint8Array, timestamp90k: number): boolean {
    this.#rtpConfig.timestamp = timestamp90k;
    return this.#track.sendMessageBinary(Buffer.from(data.buffer, data.byteOffset, data.byteLength));
  }

  close(): void {
    this.#track.close();
  }
}
