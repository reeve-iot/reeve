import { createHash } from "node:crypto";

import { afterAll, afterEach, describe, expect, it, vi } from "vitest";
import { Audio, PeerConnection, RtcpReceivingSession, Video, cleanup, type Track } from "node-datachannel";

import type { CameraStreamHandle, CameraStreamPort } from "../src/bridge/BackendCameraStream.js";
import type { WebRtcSessionRef, WebRtcSignalEgress } from "../src/bridge/WebRtcMediaPort.js";
import { NodeDataChannelMediaPort } from "../src/media/NodeDataChannelMediaPort.js";
import { avcc, concat, initSegment, mediaFragment } from "./fmp4Fixtures.js";
import { AUDIO_THEN_VIDEO_FMP4, VIDEO_THEN_AUDIO_FMP4 } from "./twoTrackFmp4Fixtures.js";

const SESSION: WebRtcSessionRef = {
  webRtcSessionId: 1,
  logicalDeviceId: "2f7c1e90-0000-4000-8000-000000000001",
  fabricIndex: 1,
  streamUsage: 4,
};

const CONNECT_TIMEOUT_MS = 15_000;

function nalUnit(type: number, length: number, seed: number): Uint8Array {
  const out = new Uint8Array(length);
  out[0] = 0x60 | (type & 0x1f);
  for (let i = 1; i < length; i += 1) {
    out[i] = (seed + i * 31) & 0xff;
  }
  return out;
}

function rtpPayload(packet: Uint8Array): Uint8Array | undefined {
  if (packet.length < 12 || packet[0]! >>> 6 !== 2) {
    return undefined;
  }
  const hasPadding = (packet[0]! & 0x20) !== 0;
  const hasExtension = (packet[0]! & 0x10) !== 0;
  const csrcCount = packet[0]! & 0x0f;
  let at = 12 + csrcCount * 4;
  if (hasExtension) {
    if (at + 4 > packet.length) {
      return undefined;
    }
    at += 4 + ((packet[at + 2]! << 8) | packet[at + 3]!) * 4;
  }
  let end = packet.length;
  if (hasPadding) {
    end -= packet[packet.length - 1]!;
  }
  return at >= end ? undefined : packet.subarray(at, end);
}

function rtpPayloadType(packet: Uint8Array): number | undefined {
  if (packet.length < 12 || packet[0]! >>> 6 !== 2) {
    return undefined;
  }
  const type = packet[1]! & 0x7f;
  return type >= 72 && type <= 76 ? undefined : type;
}

class NalReassembler {
  readonly nals: Uint8Array[] = [];

  vclNals(): Uint8Array[] {
    return this.nals.filter((nal) => (nal[0]! & 0x1f) === 1 || (nal[0]! & 0x1f) === 5);
  }
  #fragment: Uint8Array[] | undefined;
  #fragmentHeader = 0;

  accept(packet: Uint8Array): void {
    const payload = rtpPayload(packet);
    if (payload === undefined || payload.length === 0) {
      return;
    }
    const type = payload[0]! & 0x1f;

    if (type === 28) {
      if (payload.length < 3) {
        return;
      }
      const fuHeader = payload[1]!;
      if ((fuHeader & 0x80) !== 0) {
        this.#fragmentHeader = (payload[0]! & 0xe0) | (fuHeader & 0x1f);
        this.#fragment = [];
      }
      if (this.#fragment === undefined) {
        return;
      }
      this.#fragment.push(payload.subarray(2));
      if ((fuHeader & 0x40) !== 0) {
        this.nals.push(concat(Uint8Array.from([this.#fragmentHeader]), ...this.#fragment));
        this.#fragment = undefined;
      }
      return;
    }

    if (type === 24) {
      let at = 1;
      while (at + 2 <= payload.length) {
        const length = (payload[at]! << 8) | payload[at + 1]!;
        at += 2;
        if (length === 0 || at + length > payload.length) {
          return;
        }
        this.nals.push(payload.slice(at, at + length));
        at += length;
      }
      return;
    }

    if (type >= 1 && type <= 23) {
      this.nals.push(payload.slice());
    }
  }
}

const FIXTURE_VIDEO_NALS = [
  { type: 5, length: 8933, sha256: "5f16f751926aa19169394eed88cfbf7c3e18da2d886fdd0fae60d22d6cbb9f0d" },
  { type: 1, length: 1506, sha256: "00d6f14e3b66c3b866d4b6666c874b9a161061a7aec555bda84439ebf9d72309" },
  { type: 1, length: 1168, sha256: "fc6a4494143ce3b005b22d7be0a7d992077291fefe020759e39173deb9024d2e" },
  { type: 5, length: 9324, sha256: "e5e15cac33df8f4ab44eaf29f062618d82d3b543e506e3f5f42a7872b7232194" },
  { type: 1, length: 799, sha256: "32a32d3ec34467d7e7e5225bfaf8d9c439b2f2f4726f86934014b5e445cc9224" },
  { type: 1, length: 843, sha256: "7fe0af7fa422244e14142c9c62b199c4709cff467bf159620cfdab0cc50050cb" },
] as const;

function describeNal(nal: Uint8Array): { type: number; length: number; sha256: string } {
  return { type: nal[0]! & 0x1f, length: nal.length, sha256: createHash("sha256").update(nal).digest("hex") };
}

function answerSection(sdp: string, mid: string): { kind: string; direction: string; formats: string[] } | undefined {
  for (const block of sdp.split(/\r?\nm=/).slice(1)) {
    const lines = block.split(/\r?\n/);
    if (!lines.includes(`a=mid:${mid}`)) continue;
    const [kind = "", , , ...formats] = lines[0]!.split(" ");
    const direction = lines.find((l) => /^a=(sendrecv|sendonly|recvonly|inactive)$/.test(l))?.slice(2) ?? "";
    return { kind, direction, formats };
  }
  return undefined;
}

function fakeStreams(chunks: readonly Uint8Array[]): CameraStreamPort {
  let release: () => void = () => {};
  const closed = new Promise<void>((resolve) => {
    release = resolve;
  });
  const handle: CameraStreamHandle = {
    chunks: {
      async *[Symbol.asyncIterator](): AsyncIterator<Uint8Array> {
        for (const chunk of chunks) {
          yield chunk;
          await new Promise((resolve) => setImmediate(resolve));
        }
        await closed;
      },
    },
    close: release,
  };
  return { open: async () => handle };
}

async function until(predicate: () => boolean, timeoutMs: number, what: string): Promise<void> {
  await vi.waitFor(
    () => {
      if (!predicate()) throw new Error(`timed out waiting for ${what}`);
    },
    { timeout: timeoutMs, interval: 25 },
  );
}

describe("the media plane, on a real peer connection", () => {
  const opened: { close(): void }[] = [];
  const kept: Track[] = [];

  afterAll(() => {
    kept.splice(0);
  });

  afterEach(() => {
    for (const item of opened.splice(0)) {
      try {
        item.close();
      } catch {
      }
    }
    cleanup();
  });

  async function connectPionLikeOfferer(stream: readonly Uint8Array[]) {
    const offerer = new PeerConnection("pion-like-offerer", { iceServers: [] });
    opened.push(offerer);
    const video = new Video("0", "RecvOnly");
    video.addAV1Codec(96);
    video.addVideoCodec(97, "VP9/90000", "profile-id=0");
    video.addVideoCodec(98, "VP9/90000", "profile-id=1");
    video.addVP8Codec(99);
    video.addH264Codec(105, "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f");
    video.addH264Codec(106, "level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42e01f");
    const audio = new Audio("1", "RecvOnly");
    audio.addOpusCodec(111, "minptime=10;useinbandfec=1;stereo=1;sprop-stereo=1");
    audio.addAudioCodec(9, "G722/8000");
    audio.addAudioCodec(0, "PCMU/8000");
    audio.addAudioCodec(8, "PCMA/8000");
    const spareVideo = new Video("2", "RecvOnly");
    spareVideo.addVP8Codec(100);
    const videoTrack = offerer.addTrack(video);
    const audioTrack = offerer.addTrack(audio);
    kept.push(videoTrack, audioTrack, offerer.addTrack(spareVideo));

    const videoPayloadTypes: number[] = [];
    const reassembler = new NalReassembler();
    videoTrack.setMediaHandler(new RtcpReceivingSession());
    videoTrack.onMessage((message) => {
      const packet = new Uint8Array(message);
      const type = rtpPayloadType(packet);
      if (type === undefined) return;
      videoPayloadTypes.push(type);
      reassembler.accept(packet);
    });
    let audioPackets = 0;
    audioTrack.setMediaHandler(new RtcpReceivingSession());
    audioTrack.onMessage((message) => {
      if (rtpPayloadType(new Uint8Array(message)) !== undefined) audioPackets += 1;
    });

    let offer: string | undefined;
    offerer.onLocalDescription((sdp, type) => {
      if (type === "offer") offer = sdp;
    });
    offerer.setLocalDescription("offer");
    await until(() => offer !== undefined, CONNECT_TIMEOUT_MS, "the offerer's offer");

    let answerApplied = false;
    const held: { candidate: string; mid: string }[] = [];
    const egress: WebRtcSignalEgress = {
      offer: async () => {},
      answer: async () => {},
      iceCandidates: async (candidates) => {
        for (const candidate of candidates) {
          if (candidate.candidate.length === 0) continue;
          const pending = { candidate: candidate.candidate, mid: candidate.sdpMid ?? "0" };
          if (answerApplied) offerer.addRemoteCandidate(pending.candidate, pending.mid);
          else held.push(pending);
        }
      },
      end: async () => {},
    };

    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(stream) });
    const session = await port.open(SESSION, egress);
    opened.push({ close: () => void session.close(2) });
    offerer.onLocalCandidate((candidate, mid) => {
      void session.addIceCandidates([{ candidate, sdpMid: mid, sdpmLineIndex: null }]);
    });

    const answer = await session.acceptOffer(offer!);
    offerer.setRemoteDescription(answer, "answer");
    answerApplied = true;
    for (const pending of held.splice(0)) offerer.addRemoteCandidate(pending.candidate, pending.mid);
    return { answer, reassembler, videoPayloadTypes, audioPackets: () => audioPackets };
  }

  it(
    "delivers every NAL unit intact, which is what AVCC read correctly looks like",
    { timeout: CONNECT_TIMEOUT_MS + 15_000 },
    async () => {
      const sent = [
        avcc(3, nalUnit(7, 24, 0x10), nalUnit(8, 12, 0x20), nalUnit(5, 4000, 0x30)),
        avcc(3, nalUnit(1, 2600, 0x40)),
        avcc(3, nalUnit(5, 3200, 0x50)),
      ];
      const stream = [
        initSegment({ timescale: 90_000 }),
        mediaFragment({ baseMediaDecodeTime: 0, samples: sent, sampleDurationTicks: 3000 }),
      ];

      const reassembler = new NalReassembler();
      let receiverTrack: Track | undefined;

      const receiver = new PeerConnection("loopback-receiver", { iceServers: [] });
      opened.push(receiver);
      receiver.onTrack((track) => {
        receiverTrack = track;
        kept.push(track);
        track.setMediaHandler(new RtcpReceivingSession());
        track.onMessage((message) => reassembler.accept(new Uint8Array(message)));
      });

      let receiverAnswer: string | undefined;
      receiver.onLocalDescription((sdp, type) => {
        if (type === "answer") {
          receiverAnswer = sdp;
        }
      });

      const egress: WebRtcSignalEgress = {
        offer: async () => {},
        answer: async () => {},
        iceCandidates: async (candidates) => {
          for (const candidate of candidates) {
            if (candidate.candidate.length > 0) {
              receiver.addRemoteCandidate(candidate.candidate, candidate.sdpMid ?? "0");
            }
          }
        },
        end: async () => {},
      };

      const port = new NodeDataChannelMediaPort({ streams: fakeStreams(stream) });
      const session = await port.open(SESSION, egress);
      opened.push({ close: () => void session.close(2) });

      const offer = await session.createOffer();
      receiver.setRemoteDescription(offer, "offer");
      receiver.onLocalCandidate((candidate, mid) => {
        void session.addIceCandidates([{ candidate, sdpMid: mid, sdpmLineIndex: null }]);
      });

      await until(() => receiverAnswer !== undefined, CONNECT_TIMEOUT_MS, "the receiver's answer");
      await session.acceptAnswer(receiverAnswer!);

      await until(
        () => receiverTrack?.isOpen() === true,
        CONNECT_TIMEOUT_MS,
        "the media track to open (ICE + DTLS over loopback)",
      );

      const expected = [
        nalUnit(7, 24, 0x10),
        nalUnit(8, 12, 0x20),
        nalUnit(5, 4000, 0x30),
        nalUnit(1, 2600, 0x40),
        nalUnit(5, 3200, 0x50),
      ];
      await until(
        () => reassembler.nals.length >= expected.length,
        CONNECT_TIMEOUT_MS,
        `${expected.length} NAL units (got ${reassembler.nals.length})`,
      );

      expect(reassembler.nals.slice(0, expected.length)).toEqual(expected);
    },
  );

  it(
    "a controller-made offer with pion's mids and payload types gets the video on the mid and type it offered",
    { timeout: CONNECT_TIMEOUT_MS + 15_000 },
    async () => {
      const sent = [avcc(3, nalUnit(7, 24, 0x11), nalUnit(8, 12, 0x21), nalUnit(5, 3000, 0x31))];
      const stream = [
        initSegment({ timescale: 90_000 }),
        mediaFragment({ baseMediaDecodeTime: 0, samples: sent, sampleDurationTicks: 3000 }),
      ];

      const { answer, reassembler, videoPayloadTypes, audioPackets } = await connectPionLikeOfferer(stream);
      expect(answerSection(answer, "0")).toMatchObject({ kind: "video", direction: "sendonly", formats: ["105"] });
      expect(answerSection(answer, "1")).toMatchObject({ kind: "audio", direction: "inactive" });
      expect(answerSection(answer, "2")).toMatchObject({ kind: "video", direction: "inactive" });

      await until(
        () => reassembler.nals.length >= 3,
        CONNECT_TIMEOUT_MS,
        `video RTP on the offerer's mid-0 track (got ${videoPayloadTypes.length} packets)`,
      );
      expect(new Set(videoPayloadTypes)).toEqual(new Set([105]));
      expect(reassembler.nals.slice(0, 3)).toEqual([
        nalUnit(7, 24, 0x11),
        nalUnit(8, 12, 0x21),
        nalUnit(5, 3000, 0x31),
      ]);
      expect(audioPackets()).toBe(0);
    },
  );

  for (const [order, fixture] of [
    ["video before audio", VIDEO_THEN_AUDIO_FMP4],
    ["audio before video", AUDIO_THEN_VIDEO_FMP4],
  ] as const) {
    it(
      `delivers the video of a High-profile fMP4 with ${order}, in 16 KB reads as a socket would`,
      { timeout: CONNECT_TIMEOUT_MS + 15_000 },
      async () => {
        const expectedCount = FIXTURE_VIDEO_NALS.length;
        const stream: Uint8Array[] = [];
        for (let at = 0; at < fixture.length; at += 16_384) {
          stream.push(fixture.subarray(at, at + 16_384));
        }
        const { reassembler, videoPayloadTypes } = await connectPionLikeOfferer(stream);

        await until(
          () => reassembler.vclNals().length >= expectedCount,
          CONNECT_TIMEOUT_MS,
          `${expectedCount} video NAL units (got ${reassembler.vclNals().length})`,
        );
        expect(new Set(videoPayloadTypes)).toEqual(new Set([105]));
        expect(reassembler.vclNals().slice(0, expectedCount).map(describeNal)).toEqual(FIXTURE_VIDEO_NALS);
      },
    );
  }
});
