import { afterEach, describe, expect, it, vi } from "vitest";

import type { CameraStreamHandle, CameraStreamPort } from "../src/bridge/BackendCameraStream.js";
import {
  WebRtcOfferUnsupportedError,
  type WebRtcSessionRef,
  type WebRtcSignalEgress,
} from "../src/bridge/WebRtcMediaPort.js";
import { NodeDataChannelMediaPort } from "../src/media/NodeDataChannelMediaPort.js";
import type {
  RtcBackend,
  RtcIdleMediaInit,
  RtcPeer,
  RtcVideoTrack,
  RtcVideoTrackInit,
} from "../src/media/rtcBackend.js";
import { avccSample, initSegment, mediaFragment } from "./fmp4Fixtures.js";

const SESSION: WebRtcSessionRef = {
  webRtcSessionId: 7,
  logicalDeviceId: "2f7c1e90-0000-4000-8000-000000000001",
  fabricIndex: 2,
  streamUsage: 4,
};

const OFFER = [
  "v=0",
  "o=- 1 1 IN IP4 0.0.0.0",
  "s=-",
  "t=0 0",
  "m=video 9 UDP/TLS/RTP/SAVPF 96 105 106",
  "a=mid:0",
  "a=rtpmap:96 AV1/90000",
  "a=rtpmap:105 H264/90000",
  "a=fmtp:105 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f",
  "a=rtpmap:106 H264/90000",
  "a=fmtp:106 level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42e01f",
  "a=recvonly",
  "m=audio 9 UDP/TLS/RTP/SAVPF 111",
  "a=mid:1",
  "a=rtpmap:111 opus/48000/2",
  "a=recvonly",
  "",
].join("\r\n");

function fakeEgress(): WebRtcSignalEgress & {
  offers: string[];
  answers: string[];
  candidates: unknown[][];
  ends: number[];
} {
  const record = {
    offers: [] as string[],
    answers: [] as string[],
    candidates: [] as unknown[][],
    ends: [] as number[],
    offer: async (sdp: string) => void record.offers.push(sdp),
    answer: async (sdp: string) => void record.answers.push(sdp),
    iceCandidates: async (c: readonly unknown[]) => void record.candidates.push([...c]),
    end: async (reason: number) => void record.ends.push(reason),
  };
  return record;
}

interface FakeTrack extends RtcVideoTrack {
  fire(): void;
  readonly sent: { data: Uint8Array; timestamp90k: number }[];
  refuse: boolean;
  open: boolean;
  closed: boolean;
}

interface FakePeer extends RtcPeer {
  readonly track: FakeTrack;
  readonly init: RtcVideoTrackInit;
  readonly idle: RtcIdleMediaInit[];
  readonly calls: string[];
  emitCandidate(candidate: string, mid: string): void;
  emitState(state: string): void;
  readonly remote: { sdp: string; type: string }[];
  readonly added: { candidate: string; mid: string }[];
  closed: boolean;
}

function fakeBackend(answerSdp = "v=0\r\nanswer") {
  const created: { name: string; config: unknown }[] = [];
  let peer: FakePeer | undefined;

  const backend: RtcBackend = {
    createPeer(name, config) {
      created.push({ name, config });
      let onCandidate: ((candidate: string, mid: string) => void) | undefined;
      let onOpen: (() => void) | undefined;
      let onClosed: (() => void) | undefined;
      let onState: ((state: string) => void) | undefined;
      const sent: { data: Uint8Array; timestamp90k: number }[] = [];
      const track: FakeTrack = {
        sent,
        refuse: false,
        open: true,
        closed: false,
        fire: () => onOpen?.(),
        onOpen: (cb) => {
          onOpen = cb;
        },
        onClosed: (cb) => {
          onClosed = cb;
        },
        isOpen: () => track.open,
        sendFrame: (data, timestamp90k) => {
          if (track.refuse) {
            return false;
          }
          sent.push({ data, timestamp90k });
          return true;
        },
        close: () => {
          track.closed = true;
          onClosed?.();
        },
      };
      const built: FakePeer = {
        track,
        init: undefined as unknown as RtcVideoTrackInit,
        idle: [],
        calls: [],
        remote: [],
        added: [],
        closed: false,
        emitCandidate: (candidate, mid) => onCandidate?.(candidate, mid),
        emitState: (state) => onState?.(state),
        addVideoTrack: (init) => {
          (built as { init: RtcVideoTrackInit }).init = init;
          built.calls.push(`video:${init.mid}`);
          return track;
        },
        addIdleMedia: (init) => {
          built.idle.push(init);
          built.calls.push(`idle:${init.mid}`);
        },
        setRemoteDescription: (sdp, type) => {
          built.remote.push({ sdp, type });
          built.calls.push(`remote:${type}`);
        },
        createLocalDescription: async () => answerSdp,
        addRemoteCandidate: (candidate, mid) => void built.added.push({ candidate, mid }),
        onLocalCandidate: (cb) => {
          onCandidate = cb;
        },
        onStateChange: (cb) => {
          onState = cb;
        },
        close: () => {
          built.closed = true;
        },
      };
      peer = built;
      return built;
    },
  };

  return {
    backend,
    created,
    get peer(): FakePeer {
      if (peer === undefined) {
        throw new Error("no peer was created");
      }
      return peer;
    },
  };
}

function fakeStreams(
  chunks: readonly Uint8Array[] = [],
  options: { holdOpen?: boolean; failAfterChunks?: Error } = {},
): CameraStreamPort & {
  opens: { deviceId: string; fabricIndex: number }[];
  handle: CameraStreamHandle & { closed: boolean };
  failWith?: Error | undefined;
} {
  let abort: (error: Error) => void = () => undefined;
  const aborted = new Promise<never>((_resolve, reject) => {
    abort = reject;
  });
  aborted.catch(() => undefined);
  const handle = {
    closed: false,
    chunks: {
      async *[Symbol.asyncIterator](): AsyncIterator<Uint8Array> {
        for (const chunk of chunks) {
          yield chunk;
        }
        if (options.failAfterChunks !== undefined) throw options.failAfterChunks;
        if (options.holdOpen) await aborted;
      },
    },
    close: () => {
      handle.closed = true;
      abort(new DOMException("This operation was aborted", "AbortError"));
    },
  };
  const port = {
    opens: [] as { deviceId: string; fabricIndex: number }[],
    handle,
    failWith: undefined as Error | undefined,
    open: async (deviceId: string, fabricIndex: number): Promise<CameraStreamHandle> => {
      port.opens.push({ deviceId, fabricIndex });
      if (port.failWith !== undefined) {
        throw port.failWith;
      }
      return handle;
    },
  };
  return port;
}

const settle = async (): Promise<void> => {
  for (let i = 0; i < 20; i++) {
    await Promise.resolve();
    await new Promise((resolve) => setImmediate(resolve));
  }
};

describe("NodeDataChannelMediaPort", () => {
  afterEach(() => vi.useRealTimers());

  it("builds a peer that talks to no STUN or TURN server", async () => {
    const rtc = fakeBackend();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });

    await port.open(SESSION, fakeEgress());

    expect(rtc.created).toHaveLength(1);
    expect(rtc.created[0]?.config).toMatchObject({ iceServers: [], enableIceUdpMux: true });
  });

  it("answers a controller's offer on the mid and H.264 type it offered, and claims the rest idle first", async () => {
    const rtc = fakeBackend();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });
    const session = await port.open(SESSION, fakeEgress());

    await session.acceptOffer(OFFER);

    expect(rtc.peer.init).toMatchObject({
      mid: "0",
      direction: "SendOnly",
      codec: "H264",
      payloadType: 105,
      fmtp: "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f",
    });
    expect(rtc.peer.idle).toEqual([
      { kind: "audio", mid: "1", payloadType: 111, encoding: "opus/48000/2", fmtp: undefined },
    ]);
    expect(rtc.peer.calls.at(-1)).toBe("remote:offer");
  });

  it("offers its own video on mid \"video\" under the configured payload type", async () => {
    const rtc = fakeBackend();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend, payloadType: 102 });
    const session = await port.open(SESSION, fakeEgress());

    await session.createOffer();

    expect(rtc.peer.init).toMatchObject({ mid: "video", payloadType: 102, direction: "SendOnly" });
    expect(rtc.peer.idle).toEqual([]);
  });

  it("refuses an offer with no usable H.264 without applying it or building a track", async () => {
    const rtc = fakeBackend();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });
    const session = await port.open(SESSION, fakeEgress());
    const vp8Only = OFFER.replace("96 105 106", "99").replace("a=rtpmap:96 AV1/90000", "a=rtpmap:99 VP8/90000");

    await expect(session.acceptOffer(vp8Only)).rejects.toBeInstanceOf(WebRtcOfferUnsupportedError);
    expect(rtc.peer.calls).toEqual([]);
  });

  it("dials the camera while opening, so a camera with no media is a Matter failure and not a dead session", async () => {
    const streams = fakeStreams();
    streams.failWith = new Error("This device has no camera media.");
    const port = new NodeDataChannelMediaPort({ streams, backend: fakeBackend().backend });

    await expect(port.open(SESSION, fakeEgress())).rejects.toThrow("This device has no camera media.");
    expect(streams.opens).toEqual([{ deviceId: SESSION.logicalDeviceId, fabricIndex: SESSION.fabricIndex }]);
  });

  it("closes the peer it had already built when the camera cannot be served", async () => {
    const rtc = fakeBackend();
    const streams = fakeStreams();
    streams.failWith = new Error("nope");
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });

    await expect(port.open(SESSION, fakeEgress())).rejects.toThrow();
    expect(rtc.peer.closed).toBe(true);
  });

  it("answers the controller's offer with the local description", async () => {
    const rtc = fakeBackend("v=0\r\nthe-answer");
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });
    const session = await port.open(SESSION, fakeEgress());

    await expect(session.acceptOffer(OFFER)).resolves.toBe("v=0\r\nthe-answer");
    expect(rtc.peer.remote).toEqual([{ sdp: OFFER, type: "offer" }]);
  });

  it("produces its own offer for the SolicitOffer flow and takes the answer back", async () => {
    const rtc = fakeBackend("v=0\r\nour-offer");
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });
    const session = await port.open(SESSION, fakeEgress());

    await expect(session.createOffer()).resolves.toBe("v=0\r\nour-offer");
    await session.acceptAnswer("v=0\r\ntheir-answer");

    expect(rtc.peer.remote).toEqual([{ sdp: "v=0\r\ntheir-answer", type: "answer" }]);
  });

  it("trickles locally gathered candidates back to the controller", async () => {
    const rtc = fakeBackend();
    const egress = fakeEgress();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });
    await port.open(SESSION, egress);

    rtc.peer.emitCandidate("candidate:1 1 udp 2122 192.0.2.5 5000 typ host", "0");
    await settle();

    expect(egress.candidates).toEqual([
      [{ candidate: "candidate:1 1 udp 2122 192.0.2.5 5000 typ host", sdpMid: "0", sdpmLineIndex: null }],
    ]);
  });

  it("adds the controller's candidates, and does not hand the library an end-of-gathering marker", async () => {
    const rtc = fakeBackend();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });
    const session = await port.open(SESSION, fakeEgress());
    await session.acceptOffer(OFFER);

    await session.addIceCandidates([
      { candidate: "candidate:2 1 udp 2122 192.0.2.9 5001 typ host", sdpMid: "0", sdpmLineIndex: 0 },
      { candidate: "", sdpMid: null, sdpmLineIndex: null },
    ]);

    expect(rtc.peer.added).toEqual([
      { candidate: "candidate:2 1 udp 2122 192.0.2.9 5001 typ host", mid: "0" },
    ]);
  });

  it("holds candidates that arrive before the remote description, then applies them", async () => {
    const rtc = fakeBackend();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });
    const session = await port.open(SESSION, fakeEgress());

    await session.addIceCandidates([
      { candidate: "candidate:1 1 udp 2122 192.0.2.9 5001 typ host", sdpMid: "0", sdpmLineIndex: 0 },
    ]);
    expect(rtc.peer.added).toEqual([]);

    await session.acceptOffer(OFFER);

    expect(rtc.peer.added).toEqual([
      { candidate: "candidate:1 1 udp 2122 192.0.2.9 5001 typ host", mid: "0" },
    ]);
  });

  it("does not let one unusable candidate fail the whole command", async () => {
    const rtc = fakeBackend();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });
    const session = await port.open(SESSION, fakeEgress());
    await session.acceptOffer(OFFER);

    const good = { candidate: "candidate:2 1 udp 2122 192.0.2.9 5002 typ host", sdpMid: "0", sdpmLineIndex: 0 };
    let first = true;
    const peer = rtc.peer as unknown as { addRemoteCandidate: (c: string, m: string) => void };
    const real = peer.addRemoteCandidate.bind(rtc.peer);
    peer.addRemoteCandidate = (c: string, m: string) => {
      if (first) {
        first = false;
        throw new Error("libdatachannel error while adding remote candidate");
      }
      real(c, m);
    };

    await expect(
      session.addIceCandidates([
        { candidate: "candidate:bad", sdpMid: "0", sdpmLineIndex: 0 },
        good,
      ]),
    ).resolves.toBeUndefined();
    expect(rtc.peer.added).toEqual([{ candidate: good.candidate, mid: "0" }]);
  });

  it("sends the camera's samples in AVCC once the track opens, on the 90 kHz RTP clock", async () => {
    const rtc = fakeBackend();
    const first = avccSample([0x65, 0xaa]);
    const second = avccSample([0x41, 0xbb]);
    const streams = fakeStreams([
      initSegment({ timescale: 1000 }),
      mediaFragment({ baseMediaDecodeTime: 0, samples: [first, second], sampleDurationTicks: 1000 }),
    ]);
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });

    await (await port.open(SESSION, fakeEgress())).createOffer();
    rtc.peer.track.fire();
    await settle();

    expect(rtc.peer.track.sent).toHaveLength(2);
    expect(rtc.peer.track.sent[0]?.data).toEqual(first);
    expect(rtc.peer.track.sent[1]?.timestamp90k - rtc.peer.track.sent[0]!.timestamp90k).toBe(90_000);
  });

  it("does not pull the camera before the track is open", async () => {
    const rtc = fakeBackend();
    const streams = fakeStreams([initSegment({ timescale: 1000 })]);
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });

    await (await port.open(SESSION, fakeEgress())).createOffer();
    await settle();

    expect(rtc.peer.track.sent).toHaveLength(0);
  });

  it("skips to the next key frame after a refused send, rather than sending orphaned P-frames", async () => {
    const rtc = fakeBackend();
    const key = avccSample([0x65, 0x01]);
    const inter = avccSample([0x41, 0x02]);
    const nextKey = avccSample([0x65, 0x03]);
    const later = avccSample([0x41, 0x04]);
    const streams = fakeStreams([
      initSegment({ timescale: 1000 }),
      mediaFragment({
        baseMediaDecodeTime: 0,
        samples: [key, inter, nextKey, later],
        sampleDurationTicks: 1000,
      }),
    ]);
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });

    await (await port.open(SESSION, fakeEgress())).createOffer();
    const track = rtc.peer.track;
    track.refuse = true;
    const sendFrame = track.sendFrame.bind(track);
    let attempts = 0;
    (track as { sendFrame: FakeTrack["sendFrame"] }).sendFrame = (data, timestamp90k) => {
      attempts += 1;
      if (attempts > 1) {
        track.refuse = false;
      }
      return sendFrame(data, timestamp90k);
    };
    track.fire();
    await settle();

    expect(track.sent.map((s) => s.data)).toEqual([nextKey, later]);
  });

  it("stops pulling the camera once the track is no longer open", async () => {
    const rtc = fakeBackend();
    const streams = fakeStreams([
      initSegment({ timescale: 1000 }),
      mediaFragment({
        baseMediaDecodeTime: 0,
        samples: [avccSample([0x65, 0x01])],
        sampleDurationTicks: 1000,
      }),
    ]);
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });

    await (await port.open(SESSION, fakeEgress())).createOffer();
    rtc.peer.track.open = false;
    rtc.peer.track.fire();
    await settle();

    expect(rtc.peer.track.sent).toHaveLength(0);
  });

  it("tells the controller the session ended when the camera stops sending", async () => {
    const rtc = fakeBackend();
    const egress = fakeEgress();
    const streams = fakeStreams([initSegment({ timescale: 1000 })]);
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });

    await (await port.open(SESSION, egress)).createOffer();
    rtc.peer.track.fire();
    await settle();

    expect(egress.ends).toHaveLength(1);
  });

  it("gives back the camera pull when the session closes, and closing twice is not an error", async () => {
    const rtc = fakeBackend();
    const streams = fakeStreams();
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
    const session = await port.open(SESSION, fakeEgress());

    await session.close(1);
    await session.close(1);

    expect(streams.handle.closed).toBe(true);
    expect(rtc.peer.closed).toBe(true);
  });

  it("does not send anything after the session was closed", async () => {
    const rtc = fakeBackend();
    const streams = fakeStreams([
      initSegment({ timescale: 1000 }),
      mediaFragment({
        baseMediaDecodeTime: 0,
        samples: [avccSample([0x65, 0x01])],
        sampleDurationTicks: 1000,
      }),
    ]);
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
    const session = await port.open(SESSION, fakeEgress());
    await session.createOffer();

    await session.close(1);
    rtc.peer.track.fire();
    await settle();

    expect(rtc.peer.track.sent).toHaveLength(0);
  });

  it("survives a camera whose body is not fMP4 at all", async () => {
    const rtc = fakeBackend();
    const egress = fakeEgress();
    const streams = fakeStreams([new TextEncoder().encode("<html>not a camera</html>")]);
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });

    await (await port.open(SESSION, egress)).createOffer();
    rtc.peer.track.fire();
    await settle();

    expect(rtc.peer.track.sent).toHaveLength(0);
    expect(egress.ends).toHaveLength(1);
  });

  it("keeps one peer per session rather than sharing one", async () => {
    const rtc = fakeBackend();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });

    await port.open(SESSION, fakeEgress());
    await port.open({ ...SESSION, webRtcSessionId: 8 }, fakeEgress());

    expect(rtc.created).toHaveLength(2);
  });

  it("closes a session when the camera stream ends", async () => {
    const rtc = fakeBackend();
    const streams = fakeStreams();
    const egress = fakeEgress();
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
    const session = await port.open(SESSION, egress);
    await session.createOffer();
    rtc.peer.track.fire();
    await settle();

    expect(streams.handle.closed).toBe(true);
    expect(rtc.peer.closed).toBe(true);
    expect(egress.ends).toHaveLength(1);
  });

  it("says so when the camera pull ends by itself, with the bytes it delivered", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      for (const chunks of [[], [initSegment({ timescale: 1000 })]]) {
        warn.mockClear();
        const rtc = fakeBackend();
        const port = new NodeDataChannelMediaPort({ streams: fakeStreams(chunks), backend: rtc.backend });
        await (await port.open(SESSION, fakeEgress())).createOffer();
        rtc.peer.track.fire();
        await settle();

        const call = warn.mock.calls.find(([message]) => message === "[matter-bridge] media.stream_ended_early");
        const expected = chunks.reduce((sum, chunk) => sum + chunk.length, 0);
        expect(call?.[1]).toMatchObject({ webRtcSessionId: SESSION.webRtcSessionId, bytes: expected });
      }
    } finally {
      warn.mockRestore();
    }
  });

  it("reports neither a failure nor an early end when the session itself closed a pending pull", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      const rtc = fakeBackend();
      const streams = fakeStreams([], { holdOpen: true });
      const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
      const session = await port.open(SESSION, fakeEgress());
      await session.createOffer();
      rtc.peer.track.fire();
      await settle();
      expect(streams.handle.closed).toBe(false);

      await session.close(1);
      await settle();

      expect(streams.handle.closed).toBe(true);
      expect(warn).not.toHaveBeenCalled();
    } finally {
      warn.mockRestore();
    }
  });

  it("logs a pull that failed once, as a failure and not also as an early end", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      const rtc = fakeBackend();
      const egress = fakeEgress();
      const streams = fakeStreams([], { failAfterChunks: new Error("camera went away") });
      const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
      await (await port.open(SESSION, egress)).createOffer();
      rtc.peer.track.fire();
      await settle();

      const pullLogs = warn.mock.calls.map(([message]) => message).filter((m) => String(m).includes("media.stream_"));
      expect(pullLogs).toEqual(["[matter-bridge] media.stream_failed"]);
      expect(egress.ends).toHaveLength(1);
    } finally {
      warn.mockRestore();
    }
  });

  it("closes on track or peer failure", async () => {
    for (const fail of ["track", "peer"] as const) {
      const rtc = fakeBackend();
      const streams = fakeStreams();
      const egress = fakeEgress();
      const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
      await (await port.open(SESSION, egress)).createOffer();
      if (fail === "track") rtc.peer.track.close();
      else rtc.peer.emitState("failed");
      await settle();

      expect(streams.handle.closed).toBe(true);
      expect(rtc.peer.closed).toBe(true);
      expect(egress.ends).toHaveLength(1);
    }
  });

  it("lets a transient disconnect recover and times out a peer that never connects", async () => {
    vi.useFakeTimers();
    const rtc = fakeBackend();
    const streams = fakeStreams();
    const egress = fakeEgress();
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
    const session = await port.open(SESSION, egress);
    await session.createOffer();
    rtc.peer.emitState("disconnected");
    await vi.advanceTimersByTimeAsync(15_000);
    rtc.peer.emitState("connected");
    await vi.advanceTimersByTimeAsync(30_000);
    expect(streams.handle.closed).toBe(false);

    rtc.peer.emitState("disconnected");
    await vi.advanceTimersByTimeAsync(30_000);
    expect(streams.handle.closed).toBe(true);
    expect(rtc.peer.closed).toBe(true);
    expect(egress.ends).toHaveLength(1);
  });

  it("gives each session its own SSRC", async () => {
    const rtc = fakeBackend();
    const port = new NodeDataChannelMediaPort({ streams: fakeStreams(), backend: rtc.backend });

    await (await port.open(SESSION, fakeEgress())).createOffer();
    const first = rtc.peer.init.ssrc;
    await (await port.open({ ...SESSION, webRtcSessionId: 8 }, fakeEgress())).createOffer();

    expect(rtc.peer.init.ssrc).not.toBe(first);
  });

  it("times out a peer that never connects after createOffer", async () => {
    vi.useFakeTimers();
    const rtc = fakeBackend();
    const streams = fakeStreams();
    const egress = fakeEgress();
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
    const session = await port.open(SESSION, egress);
    await session.createOffer();
    await vi.advanceTimersByTimeAsync(30_000);

    expect(streams.handle.closed).toBe(true);
    expect(rtc.peer.closed).toBe(true);
    expect(egress.ends).toHaveLength(1);
  });

  it.each(["acceptOffer", "acceptAnswer"] as const)("a peer that never connects after %s is closed by the 30 s timeout", async (method) => {
    vi.useFakeTimers();
    const rtc = fakeBackend();
    const streams = fakeStreams();
    const egress = fakeEgress();
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
    const session = await port.open(SESSION, egress);
    if (method === "acceptOffer") await session.acceptOffer(OFFER);
    else await session.acceptAnswer("v=0\r\n");
    await vi.advanceTimersByTimeAsync(29_000);
    expect(streams.handle.closed).toBe(false);
    await vi.advanceTimersByTimeAsync(1_000);

    expect(streams.handle.closed).toBe(true);
    expect(rtc.peer.closed).toBe(true);
    expect(egress.ends).toHaveLength(1);
  });

  it("renegotiation on connected session keeps it alive", async () => {
    vi.useFakeTimers();
    const rtc = fakeBackend();
    const streams = fakeStreams();
    const egress = fakeEgress();
    const port = new NodeDataChannelMediaPort({ streams, backend: rtc.backend });
    const session = await port.open(SESSION, egress);
    await session.createOffer();
    rtc.peer.emitState("connected");
    await session.acceptOffer("v=0\r\n");
    await vi.advanceTimersByTimeAsync(30_000);

    expect(streams.handle.closed).toBe(false);
  });
});
