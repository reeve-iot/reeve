import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Endpoint, Environment, SynchronousTransactionConflictError } from "@matter/main";
import { FabricIndex, Status, StatusResponseError } from "@matter/main/types";
import { FabricManager, type Fabric } from "@matter/protocol";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";

import { loadConfig } from "../src/config.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { getEndpointRuntime, resetEndpointRuntimes, setEndpointRuntime } from "../src/matter/EndpointRuntime.js";
import { MatterServer } from "../src/matter/MatterServer.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import { ReeveFullCameraServer } from "../src/matter/clusters/cameraAvStream.js";
import {
  closeAllWebRtcSessions,
  resetWebRtcSessions,
  restartWebRtcSessionIds,
  webRtcSessionCount,
  webRtcSignallingIdle,
} from "../src/matter/clusters/cameraWebRtc.js";
import type { CapabilityAvailability, MatterBridgeExposeDevice } from "../src/protocol/index.js";
import { BackendCameraStream } from "../src/bridge/BackendCameraStream.js";
import { WebRtcOfferUnsupportedError } from "../src/bridge/WebRtcMediaPort.js";
import { NodeDataChannelMediaPort } from "../src/media/NodeDataChannelMediaPort.js";
import type { RtcBackend } from "../src/media/rtcBackend.js";
import {
  FakeCommandSink,
  FakeRequestorSignaller,
  FakeSnapshotSource,
  FakeWebRtcMediaPort,
  type FakeWebRtcMediaSession,
  createTestExposureStore,
} from "./fakes.js";

const LIVE_VIEW = 3;
const H264 = 0;
const USER_HANGUP = 2;
const MEDIA_TIMEOUT = 9;

function cap(
  key: string,
  kind: CapabilityAvailability["kind"],
  controllable = true,
  allowedTokens?: readonly string[],
): CapabilityAvailability {
  return { key, kind, controllable, label: key, ...(allowedTokens ? { allowedTokens } : {}), isCritical: false };
}

function cameraDevice(logicalDeviceId: string): MatterBridgeExposeDevice {
  return {
    logicalDeviceId,
    friendlyName: "Front Door",
    deviceType: "Camera",
    availability: "Online",
    availabilityDescriptor: {
      deviceType: "Camera",
      capabilities: [cap("camera.streamState", "Enum", false, ["idle", "streaming", "unavailable"])],
    },
  };
}

async function invoke<T>(endpoint: Endpoint, cluster: string, command: string, request: unknown): Promise<T> {
  return (await endpoint.act((agent) =>
    (agent as unknown as Record<string, Record<string, (a: unknown) => Promise<unknown>>>)[cluster]![command]!(request),
  )) as T;
}

async function expectMatterStatus(run: Promise<unknown>, code: Status): Promise<void> {
  let thrown: unknown;
  try {
    await run;
  } catch (error) {
    thrown = error;
  }
  expect(thrown, `expected a Matter status ${Status[code]}, but nothing was thrown`).toBeDefined();
  expect(
    StatusResponseError.is(thrown, code),
    `expected Matter status ${Status[code]}, got ${(thrown as StatusResponseError)?.code ?? thrown}`,
  ).toBe(true);
}

function stateOf(endpoint: Endpoint, cluster: string): Record<string, unknown> {
  return (endpoint.state as unknown as Record<string, Record<string, unknown>>)[cluster] ?? {};
}

let canConstruct = true;
try {
  rmSync(mkdtempSync(join(tmpdir(), "mb-webrtc-probe-")), { recursive: true, force: true });
} catch {
  canConstruct = false;
}
const maybe = canConstruct ? describe : describe.skip;
if (!canConstruct) {
  // eslint-disable-next-line no-console
  console.warn("[cameraWebRtc] SKIPPED: cannot create temp storage dir");
}

maybe("Camera — the full `camera` device type and its WebRTC signalling", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;
  let factory: EndpointFactory;
  let media: FakeWebRtcMediaPort;
  let signaller: FakeRequestorSignaller;
  let deviceSeq = 0;

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-webrtc-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-webrtc",
    });
    server = await MatterServer.create({ config, environment: env });
    media = new FakeWebRtcMediaPort();
    signaller = new FakeRequestorSignaller();
    factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: createDefaultMapperRegistry(),
      sink: new FakeCommandSink(),
      snapshotSource: new FakeSnapshotSource(),
      webRtcMediaPort: media,
      requestorSignaller: signaller,
      fabricIndex: 1,
    });
  }, 60_000);

  afterAll(async () => {
    await server?.close();
    resetEndpointRuntimes();
    resetWebRtcSessions();
    if (storageDir) {
      rmSync(storageDir, { recursive: true, force: true });
    }
  });

  beforeEach(async () => {
    await webRtcSignallingIdle();
    deviceSeq += 1;
  });

  async function exposeCamera(): Promise<{ device: MatterBridgeExposeDevice; endpoint: Endpoint }> {
    const device = cameraDevice(`ca110000-2222-3333-4444-${String(deviceSeq).padStart(12, "0")}`);
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    return { device, endpoint: built[0]!.endpoint };
  }

  it("composes a full `camera` endpoint carrying BOTH CameraAvStreamManagement and WebRtcTransportProvider", async () => {
    const { device, endpoint } = await exposeCamera();

    expect(stateOf(endpoint, "cameraAvStreamManagement")).not.toEqual({});
    expect(stateOf(endpoint, "webRtcTransportProvider")).not.toEqual({});

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("falls back to a snapshot-camera when the deployment has no media plane", async () => {
    const plainFactory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: createDefaultMapperRegistry(),
      sink: new FakeCommandSink(),
      snapshotSource: new FakeSnapshotSource(),
      fabricIndex: 1,
    });
    const device = cameraDevice("ca110000-2222-3333-4444-ffffffffffff");
    const built = await plainFactory.exposeDevice(device);
    expect(built).toHaveLength(1);

    expect(stateOf(built[0]!.endpoint, "cameraAvStreamManagement")).not.toEqual({});
    expect(stateOf(built[0]!.endpoint, "webRtcTransportProvider")).toEqual({});

    const features = stateOf(built[0]!.endpoint, "cameraAvStreamManagement")["featureMap"] as Record<string, boolean>;
    expect(features["snapshot"]).toBe(true);
    expect(features["video"]).toBe(false);
    expect(features["audio"]).toBe(false);

    await plainFactory.unexposeDevice(device.logicalDeviceId);
  });

  it("the full camera advertises Video, Audio and Snapshot — the type marks all three mandatory", async () => {
    const { device, endpoint } = await exposeCamera();

    const features = stateOf(endpoint, "cameraAvStreamManagement")["featureMap"] as Record<string, boolean>;
    expect(features["video"]).toBe(true);
    expect(features["audio"]).toBe(true);
    expect(features["snapshot"]).toBe(true);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("audioStreamAllocate hands out an id and lists it; deallocate removes it", async () => {
    const { device, endpoint } = await exposeCamera();
    const request = { streamUsage: LIVE_VIEW, audioCodec: 0, channelCount: 1, sampleRate: 48_000, bitRate: 64_000, bitDepth: 16 };

    const allocated = await invoke<{ audioStreamId: number }>(endpoint, "cameraAvStreamManagement", "audioStreamAllocate", request);
    expect(allocated.audioStreamId).toBeGreaterThan(0);
    expect(stateOf(endpoint, "cameraAvStreamManagement")["allocatedAudioStreams"]).toHaveLength(1);

    await invoke(endpoint, "cameraAvStreamManagement", "audioStreamDeallocate", { audioStreamId: allocated.audioStreamId });
    expect(stateOf(endpoint, "cameraAvStreamManagement")["allocatedAudioStreams"]).toHaveLength(0);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("videoStreamAllocate hands out a stream id and lists it in allocatedVideoStreams", async () => {
    const { device, endpoint } = await exposeCamera();

    const allocated = await invoke<{ videoStreamId: number }>(endpoint, "cameraAvStreamManagement", "videoStreamAllocate", {
      streamUsage: LIVE_VIEW,
      videoCodec: H264,
      minFrameRate: 1,
      maxFrameRate: 30,
      minResolution: { width: 320, height: 180 },
      maxResolution: { width: 1920, height: 1080 },
      minBitRate: 64_000,
      maxBitRate: 4_000_000,
      keyFrameInterval: 2000,
    });

    expect(allocated.videoStreamId).toBeGreaterThan(0);
    const streams = stateOf(endpoint, "cameraAvStreamManagement")["allocatedVideoStreams"] as Array<Record<string, unknown>>;
    expect(streams).toHaveLength(1);
    expect(streams[0]!["videoStreamId"]).toBe(allocated.videoStreamId);
    expect(streams[0]!["videoCodec"]).toBe(H264);
    expect(streams[0]!["referenceCount"]).toBe(1);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("videoStreamDeallocate drops the stream once the last reference is released", async () => {
    const { device, endpoint } = await exposeCamera();
    const request = {
      streamUsage: LIVE_VIEW,
      videoCodec: H264,
      minFrameRate: 1,
      maxFrameRate: 30,
      minResolution: { width: 320, height: 180 },
      maxResolution: { width: 1920, height: 1080 },
      minBitRate: 64_000,
      maxBitRate: 4_000_000,
      keyFrameInterval: 2000,
    };
    const first = await invoke<{ videoStreamId: number }>(endpoint, "cameraAvStreamManagement", "videoStreamAllocate", request);
    const second = await invoke<{ videoStreamId: number }>(endpoint, "cameraAvStreamManagement", "videoStreamAllocate", request);
    expect(second.videoStreamId).toBe(first.videoStreamId);

    await invoke(endpoint, "cameraAvStreamManagement", "videoStreamDeallocate", { videoStreamId: first.videoStreamId });
    expect(stateOf(endpoint, "cameraAvStreamManagement")["allocatedVideoStreams"]).toHaveLength(1);

    await invoke(endpoint, "cameraAvStreamManagement", "videoStreamDeallocate", { videoStreamId: first.videoStreamId });
    expect(stateOf(endpoint, "cameraAvStreamManagement")["allocatedVideoStreams"]).toHaveLength(0);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("videoStreamDeallocate for an unknown stream id is a Matter failure, not a silent OK", async () => {
    const { device, endpoint } = await exposeCamera();

    await expectMatterStatus(
      invoke(endpoint, "cameraAvStreamManagement", "videoStreamDeallocate", { videoStreamId: 4242 }),
      Status.NotFound,
    );

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("setStreamPriorities writes the controller's order into streamUsagePriorities", async () => {
    const { device, endpoint } = await exposeCamera();

    await invoke(endpoint, "cameraAvStreamManagement", "setStreamPriorities", { streamPriorities: [LIVE_VIEW] });

    expect(stateOf(endpoint, "cameraAvStreamManagement")["streamUsagePriorities"]).toEqual([LIVE_VIEW]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("setStreamPriorities refuses a usage the endpoint does not advertise", async () => {
    const { device, endpoint } = await exposeCamera();

    await expectMatterStatus(
      invoke(endpoint, "cameraAvStreamManagement", "setStreamPriorities", { streamPriorities: [1, 2, LIVE_VIEW] }),
      Status.ConstraintError,
    );
    expect(stateOf(endpoint, "cameraAvStreamManagement")["streamUsagePriorities"]).toEqual([LIVE_VIEW]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("setStreamPriorities refuses an empty list rather than wiping a mandatory attribute", async () => {
    const { device, endpoint } = await exposeCamera();

    await expectMatterStatus(
      invoke(endpoint, "cameraAvStreamManagement", "setStreamPriorities", { streamPriorities: [] }),
      Status.ConstraintError,
    );
    expect(stateOf(endpoint, "cameraAvStreamManagement")["streamUsagePriorities"]).toEqual([LIVE_VIEW]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("setStreamPriorities refuses to re-rank while a stream is allocated", async () => {
    const { device, endpoint } = await exposeCamera();
    await invoke(endpoint, "cameraAvStreamManagement", "videoStreamAllocate", {
      streamUsage: LIVE_VIEW,
      videoCodec: H264,
      minFrameRate: 1,
      maxFrameRate: 30,
      minResolution: { width: 320, height: 180 },
      maxResolution: { width: 1920, height: 1080 },
      minBitRate: 64_000,
      maxBitRate: 4_000_000,
      keyFrameInterval: 2000,
    });

    await expectMatterStatus(
      invoke(endpoint, "cameraAvStreamManagement", "setStreamPriorities", { streamPriorities: [LIVE_VIEW] }),
      Status.InvalidInState,
    );

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("a ProvideOffer that fails after the session is registered leaves no peer connection behind", async () => {
    const { device, endpoint } = await exposeCamera();
    media.acceptOfferError = "the offered codec is not one this camera serves";
    try {
      await expect(
        invoke(endpoint, "webRtcTransportProvider", "provideOffer", {
          webRtcSessionId: null,
          sdp: "v=0\r\n",
          streamUsage: LIVE_VIEW,
          originatingEndpointId: 7,
        }),
      ).rejects.toThrow();
    } finally {
      media.acceptOfferError = undefined;
    }

    expect(webRtcSessionCount(endpoint.id)).toBe(0);
    const orphan = media.sessions.filter((s) => s.ref.logicalDeviceId === device.logicalDeviceId);
    expect(orphan).toHaveLength(1);
    expect(orphan[0]!.closedWith).toBeDefined();

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("captureSnapshot still answers with JPEG bytes on the full camera type", async () => {
    const { device, endpoint } = await exposeCamera();

    const response = await invoke<{ data: Uint8Array }>(endpoint, "cameraAvStreamManagement", "captureSnapshot", {
      snapshotStreamId: 0,
      requestedResolution: { width: 640, height: 360 },
    });

    expect([response.data[0], response.data[1]]).toEqual([0xff, 0xd8]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("provideOffer opens a media session, records it in currentSessions and answers over the Requestor", async () => {
    const { device, endpoint } = await exposeCamera();

    const response = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
      webRtcSessionId: null,
      sdp: "v=0\r\no=- 1 0 IN IP4 0.0.0.0\r\ns=controller-offer\r\n",
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 7,
    });

    expect(response.webRtcSessionId).toBeGreaterThan(0);

    const opened = media.sessionFor(device.logicalDeviceId, response.webRtcSessionId);
    expect(opened).toBeDefined();
    expect(opened!.ref.logicalDeviceId).toBe(device.logicalDeviceId);
    expect(opened!.remoteOffers).toHaveLength(1);

    await webRtcSignallingIdle();
    expect(signaller.answers).toHaveLength(1);
    expect(signaller.answers[0]!.target.webRtcSessionId).toBe(response.webRtcSessionId);
    expect(signaller.answers[0]!.target.peerEndpointId).toBe(7);
    expect(signaller.answers[0]!.sdp).toContain("reeve-answer");

    const sessions = stateOf(endpoint, "webRtcTransportProvider")["currentSessions"] as Array<Record<string, unknown>>;
    expect(sessions).toHaveLength(1);
    expect(sessions[0]!["id"]).toBe(response.webRtcSessionId);
    expect(sessions[0]!["streamUsage"]).toBe(LIVE_VIEW);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("two cameras on one bridge never hold the same session id, even when both open at once", async () => {
    const first = await exposeCamera();
    deviceSeq += 1;
    const second = await exposeCamera();
    const offer = (endpoint: Endpoint) =>
      invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
        webRtcSessionId: null,
        sdp: "v=0\r\n",
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 7,
      });

    const opened = await Promise.all([offer(first.endpoint), offer(second.endpoint)]);
    opened.push(...(await Promise.all([offer(first.endpoint), offer(second.endpoint)])));

    const ids = opened.map((response) => response.webRtcSessionId);
    expect(new Set(ids).size).toBe(ids.length);

    restartWebRtcSessionIds(200);
    const held = (await offer(first.endpoint)).webRtcSessionId;
    restartWebRtcSessionIds(held);
    expect((await offer(second.endpoint)).webRtcSessionId).not.toBe(held);

    restartWebRtcSessionIds(300);
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    let opens = 0;
    media.openHook = async () => {
      opens += 1;
      if (opens === 1) await gate;
    };
    try {
      const opening = offer(first.endpoint);
      await vi.waitFor(() => expect(opens).toBe(1));
      restartWebRtcSessionIds(300);
      const other = (await offer(second.endpoint)).webRtcSessionId;
      release();
      expect(other).not.toBe((await opening).webRtcSessionId);
    } finally {
      media.openHook = undefined;
      release();
    }
    await webRtcSignallingIdle();

    await factory.unexposeDevice(first.device.logicalDeviceId);
    await factory.unexposeDevice(second.device.logicalDeviceId);
  });

  it("never hands the id a camera just freed to another camera", async () => {
    const first = await exposeCamera();
    deviceSeq += 1;
    const second = await exposeCamera();
    const offer = (endpoint: Endpoint) =>
      invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
        webRtcSessionId: null,
        sdp: "v=0\r\n",
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 7,
      });

    const freed = (await offer(first.endpoint)).webRtcSessionId;
    await invoke(first.endpoint, "webRtcTransportProvider", "endSession", { webRtcSessionId: freed, reason: USER_HANGUP });
    const next = (await offer(second.endpoint)).webRtcSessionId;
    await webRtcSignallingIdle();

    expect(next).not.toBe(freed);

    await factory.unexposeDevice(first.device.logicalDeviceId);
    await factory.unexposeDevice(second.device.logicalDeviceId);
  });

  it("tells the signaller its session ended when the camera is unexposed or the controller ends it", async () => {
    const { device, endpoint } = await exposeCamera();
    const before = signaller.endedSignals.length;
    const open = () =>
      invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
        webRtcSessionId: null,
        sdp: "v=0\r\n",
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 7,
      });

    const hungUp = await open();
    await open();
    await webRtcSignallingIdle();
    const [hungUpSignal, unexposedSignal] = signaller.endedSignals.slice(before);
    expect(hungUpSignal!.aborted).toBe(false);
    expect(unexposedSignal!.aborted).toBe(false);

    await invoke(endpoint, "webRtcTransportProvider", "endSession", {
      webRtcSessionId: hungUp.webRtcSessionId,
      reason: USER_HANGUP,
    });
    expect(hungUpSignal!.aborted).toBe(true);
    expect(unexposedSignal!.aborted).toBe(false);

    await factory.unexposeDevice(device.logicalDeviceId);
    expect(unexposedSignal!.aborted).toBe(true);
  });

  it("provideOffer naming an unknown session id answers NOT_FOUND", async () => {
    const { device, endpoint } = await exposeCamera();

    await expectMatterStatus(
      invoke(endpoint, "webRtcTransportProvider", "provideOffer", {
        webRtcSessionId: 9999,
        sdp: "v=0\r\n",
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 7,
      }),
    Status.NotFound,
    );

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("solicitOffer allocates a session and pushes OUR offer to the controller's Requestor", async () => {
    const { device, endpoint } = await exposeCamera();

    const response = await invoke<{ webRtcSessionId: number; deferredOffer: boolean }>(
      endpoint,
      "webRtcTransportProvider",
      "solicitOffer",
      { streamUsage: LIVE_VIEW, originatingEndpointId: 9 },
    );

    expect(response.webRtcSessionId).toBeGreaterThan(0);
    expect(response.deferredOffer).toBe(false);

    await webRtcSignallingIdle();
    expect(signaller.offers).toHaveLength(1);
    expect(signaller.offers[0]!.target.webRtcSessionId).toBe(response.webRtcSessionId);
    expect(signaller.offers[0]!.target.peerEndpointId).toBe(9);
    expect(signaller.offers[0]!.sdp).toContain("reeve-offer");

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("provideAnswer hands the controller's SDP to the media session it belongs to", async () => {
    const { device, endpoint } = await exposeCamera();
    const solicited = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "solicitOffer", {
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 9,
    });

    await invoke(endpoint, "webRtcTransportProvider", "provideAnswer", {
      webRtcSessionId: solicited.webRtcSessionId,
      sdp: "v=0\r\ns=controller-answer\r\n",
    });

    expect(media.sessionFor(device.logicalDeviceId, solicited.webRtcSessionId)!.remoteAnswers).toEqual(["v=0\r\ns=controller-answer\r\n"]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("provideAnswer for an unknown session answers NOT_FOUND", async () => {
    const { device, endpoint } = await exposeCamera();

    await expectMatterStatus(
      invoke(endpoint, "webRtcTransportProvider", "provideAnswer", { webRtcSessionId: 9999, sdp: "v=0\r\n" }),
    Status.NotFound,
    );

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("provideIceCandidates forwards the controller's candidates to the media session", async () => {
    const { device, endpoint } = await exposeCamera();
    const session = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
      webRtcSessionId: null,
      sdp: "v=0\r\n",
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 7,
    });

    await invoke(endpoint, "webRtcTransportProvider", "provideIceCandidates", {
      webRtcSessionId: session.webRtcSessionId,
      iceCandidates: [{ candidate: "candidate:1 1 UDP 2130706431 192.0.2.10 50000 typ host", sdpMid: "0", sdpmLineIndex: 0 }],
    });

    const remote = media.sessionFor(device.logicalDeviceId, session.webRtcSessionId)!.remoteCandidates;
    expect(remote).toHaveLength(1);
    expect(remote[0]!.candidate).toContain("192.0.2.10");

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("a local ICE candidate from the media plane reaches the controller's Requestor", async () => {
    const { device, endpoint } = await exposeCamera();
    const session = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
      webRtcSessionId: null,
      sdp: "v=0\r\n",
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 7,
    });

    await media.sessionFor(device.logicalDeviceId, session.webRtcSessionId)!.egress.iceCandidates([
      { candidate: "candidate:2 1 UDP 2130706431 192.0.2.20 50001 typ host", sdpMid: "0", sdpmLineIndex: 0 },
    ]);

    expect(signaller.candidates).toHaveLength(1);
    expect(signaller.candidates[0]!.target.webRtcSessionId).toBe(session.webRtcSessionId);
    expect(signaller.candidates[0]!.candidates[0]!.candidate).toContain("192.0.2.20");

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  function holdPushes(): { started: Promise<void>; release: () => void } {
    let release!: () => void;
    let markStarted!: () => void;
    const held = new Promise<void>((resolve) => (release = resolve));
    const started = new Promise<void>((resolve) => (markStarted = resolve));
    signaller.beforePush = async () => {
      markStarted();
      await held;
    };
    signaller.log.splice(0);
    return { started, release };
  }

  const candidate = (host: string) => ({
    candidate: `candidate:1 1 UDP 2130706431 ${host} 50000 typ host`,
    sdpMid: "0",
    sdpmLineIndex: 0,
  });

  it("local candidates gathered while the offer is accepted reach the controller only after the answer, in order", async () => {
    const { device, endpoint } = await exposeCamera();
    const pushes = holdPushes();
    media.acceptOfferHook = (session) => {
      void session.egress.iceCandidates([candidate("192.0.2.1")]);
      void session.egress.iceCandidates([candidate("192.0.2.2")]);
    };
    try {
      const response = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
        webRtcSessionId: null,
        sdp: "v=0\r\n",
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 7,
      });
      const peer = media.sessionFor(device.logicalDeviceId, response.webRtcSessionId)!;
      await pushes.started;
      void peer.egress.iceCandidates([candidate("192.0.2.3")]);
      await new Promise((resolve) => setImmediate(resolve));
      expect(signaller.log).toEqual([]);

      pushes.release();
      await webRtcSignallingIdle();
      expect(signaller.log).toEqual([
        "answer",
        `candidates:${candidate("192.0.2.1").candidate}`,
        `candidates:${candidate("192.0.2.2").candidate}`,
        `candidates:${candidate("192.0.2.3").candidate}`,
      ]);

      await peer.egress.iceCandidates([candidate("192.0.2.4")]);
      expect(signaller.log.at(-1)).toBe(`candidates:${candidate("192.0.2.4").candidate}`);
    } finally {
      pushes.release();
      signaller.beforePush = undefined;
      media.acceptOfferHook = undefined;
    }

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("local candidates gathered before the bridge's own offer is delivered follow the offer", async () => {
    const { device, endpoint } = await exposeCamera();
    const pushes = holdPushes();
    try {
      const response = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "solicitOffer", {
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 9,
      });
      const peer = media.sessionFor(device.logicalDeviceId, response.webRtcSessionId)!;
      await pushes.started;
      void peer.egress.iceCandidates([candidate("192.0.2.5")]);
      await new Promise((resolve) => setImmediate(resolve));
      expect(signaller.log).toEqual([]);

      pushes.release();
      await webRtcSignallingIdle();
      expect(signaller.log).toEqual(["offer", `candidates:${candidate("192.0.2.5").candidate}`]);
    } finally {
      pushes.release();
      signaller.beforePush = undefined;
    }

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("drops the held candidates when the answer never reaches the controller", async () => {
    const { device, endpoint } = await exposeCamera();
    signaller.nextAnswerError = "requestor unavailable";
    signaller.log.splice(0);
    let held: Promise<void> | undefined;
    media.acceptOfferHook = (session) => {
      held = session.egress.iceCandidates([candidate("192.0.2.6")]);
    };
    try {
      await invoke(endpoint, "webRtcTransportProvider", "provideOffer", {
        webRtcSessionId: null,
        sdp: "v=0\r\n",
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 7,
      });
      await webRtcSignallingIdle();

      expect(signaller.log).toEqual([]);
      await expect(held).resolves.toBeUndefined();
    } finally {
      media.acceptOfferHook = undefined;
    }

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("a session ended while its answer is in flight never trickles its held candidates", async () => {
    const { device, endpoint } = await exposeCamera();
    const pushes = holdPushes();
    media.acceptOfferHook = (session) => {
      void session.egress.iceCandidates([candidate("192.0.2.7")]);
    };
    try {
      const response = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
        webRtcSessionId: null,
        sdp: "v=0\r\n",
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 7,
      });
      await pushes.started;
      await invoke(endpoint, "webRtcTransportProvider", "endSession", {
        webRtcSessionId: response.webRtcSessionId,
        reason: USER_HANGUP,
      });

      pushes.release();
      await webRtcSignallingIdle();
      expect(signaller.log).toEqual(["answer"]);
    } finally {
      pushes.release();
      signaller.beforePush = undefined;
      media.acceptOfferHook = undefined;
    }

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("an unexposed camera whose answer is in flight never trickles its held candidates", async () => {
    const { device, endpoint } = await exposeCamera();
    const pushes = holdPushes();
    media.acceptOfferHook = (session) => {
      void session.egress.iceCandidates([candidate("192.0.2.8")]);
    };
    try {
      await invoke(endpoint, "webRtcTransportProvider", "provideOffer", {
        webRtcSessionId: null,
        sdp: "v=0\r\n",
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 7,
      });
      await pushes.started;
      await factory.unexposeDevice(device.logicalDeviceId);

      pushes.release();
      await webRtcSignallingIdle();
      expect(signaller.log).toEqual(["answer"]);
    } finally {
      pushes.release();
      signaller.beforePush = undefined;
      media.acceptOfferHook = undefined;
    }
  });

  it("refuses an offer with no H.264 the camera can send as DYNAMIC_CONSTRAINT_ERROR, leaving no session", async () => {
    const { device, endpoint } = await exposeCamera();
    const answersBefore = signaller.answers.length;
    media.acceptOfferHook = () => {
      throw new WebRtcOfferUnsupportedError("The offer carries no receivable H.264 video.");
    };
    try {
      await expectMatterStatus(
        invoke(endpoint, "webRtcTransportProvider", "provideOffer", {
          webRtcSessionId: null,
          sdp: "v=0\r\n",
          streamUsage: LIVE_VIEW,
          originatingEndpointId: 7,
        }),
        Status.DynamicConstraintError,
      );
    } finally {
      media.acceptOfferHook = undefined;
    }

    await webRtcSignallingIdle();
    expect(webRtcSessionCount(endpoint.id)).toBe(0);
    const opened = media.sessions.filter((s) => s.ref.logicalDeviceId === device.logicalDeviceId);
    expect(opened).toHaveLength(1);
    expect(opened[0]!.closedWith).toBeDefined();
    expect(signaller.answers).toHaveLength(answersBefore);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("endSession closes the media session and drops it from currentSessions", async () => {
    const { device, endpoint } = await exposeCamera();
    const session = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
      webRtcSessionId: null,
      sdp: "v=0\r\n",
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 7,
    });

    await invoke(endpoint, "webRtcTransportProvider", "endSession", {
      webRtcSessionId: session.webRtcSessionId,
      reason: USER_HANGUP,
    });
    await webRtcSignallingIdle();

    expect(media.sessionFor(device.logicalDeviceId, session.webRtcSessionId)!.closedWith).toBe(USER_HANGUP);
    expect(stateOf(endpoint, "webRtcTransportProvider")["currentSessions"]).toHaveLength(0);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("removes a session when its media peer ends independently", async () => {
    const { device, endpoint } = await exposeCamera();
    const session = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
      webRtcSessionId: null,
      sdp: "v=0\r\n",
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 7,
    });

    media.sessionFor(device.logicalDeviceId, session.webRtcSessionId)!.endUnexpectedly(USER_HANGUP);
    await webRtcSignallingIdle();

    expect(webRtcSessionCount(endpoint.id)).toBe(0);
    expect(stateOf(endpoint, "webRtcTransportProvider")["currentSessions"]).toHaveLength(0);
    expect(stateOf(endpoint, "cameraAvStreamManagement")["allocatedVideoStreams"]).toHaveLength(0);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("closes media and releases the stream immediately when the deferred offer push fails", async () => {
    const { device, endpoint } = await exposeCamera();
    signaller.nextOfferError = "requestor unavailable";
    const session = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "solicitOffer", {
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 7,
    });

    await webRtcSignallingIdle();

    expect(media.sessionFor(device.logicalDeviceId, session.webRtcSessionId)!.closedWith).toBeDefined();
    expect(webRtcSessionCount(endpoint.id)).toBe(0);
    expect(stateOf(endpoint, "webRtcTransportProvider")["currentSessions"]).toHaveLength(0);
    expect(stateOf(endpoint, "cameraAvStreamManagement")["allocatedVideoStreams"]).toHaveLength(0);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("closes media and releases the stream immediately when the deferred answer push fails", async () => {
    const { device, endpoint } = await exposeCamera();
    signaller.nextAnswerError = "requestor unavailable";
    const session = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
      webRtcSessionId: null,
      sdp: "v=0\r\n",
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 7,
    });

    await webRtcSignallingIdle();

    expect(media.sessionFor(device.logicalDeviceId, session.webRtcSessionId)!.closedWith).toBeDefined();
    expect(webRtcSessionCount(endpoint.id)).toBe(0);
    expect(stateOf(endpoint, "webRtcTransportProvider")["currentSessions"]).toHaveLength(0);
    expect(stateOf(endpoint, "cameraAvStreamManagement")["allocatedVideoStreams"]).toHaveLength(0);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("a session opened on one fabric is NOT_FOUND to another", async () => {
    const { device, endpoint } = await exposeCamera();
    const session = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
      webRtcSessionId: null,
      sdp: "v=0\r\n",
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 7,
    });

    const runtime = getEndpointRuntime(endpoint.id)!;
    setEndpointRuntime(endpoint.id, { ...runtime, fabricIndex: 7 });

    await expectMatterStatus(
      invoke(endpoint, "webRtcTransportProvider", "provideAnswer", {
        webRtcSessionId: session.webRtcSessionId,
        sdp: "v=0\r\ns=other-fabric\r\n",
      }),
    Status.NotFound,
    );

    await expectMatterStatus(
      invoke(endpoint, "webRtcTransportProvider", "endSession", {
        webRtcSessionId: session.webRtcSessionId,
        reason: USER_HANGUP,
      }),
    Status.NotFound,
    );

    expect(media.sessionFor(device.logicalDeviceId, session.webRtcSessionId)!.remoteAnswers).toHaveLength(0);
    expect(media.sessionFor(device.logicalDeviceId, session.webRtcSessionId)!.closedWith).toBeUndefined();

    setEndpointRuntime(endpoint.id, runtime);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("endSession for an unknown session answers NOT_FOUND", async () => {
    const { device, endpoint } = await exposeCamera();

    await expectMatterStatus(
      invoke(endpoint, "webRtcTransportProvider", "endSession", { webRtcSessionId: 9999, reason: USER_HANGUP }),
    Status.NotFound,
    );

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("un-exposing a camera tears down the WebRTC sessions it still holds", async () => {
    const { device, endpoint } = await exposeCamera();
    const session = await invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
      webRtcSessionId: null,
      sdp: "v=0\r\n",
      streamUsage: LIVE_VIEW,
      originatingEndpointId: 7,
    });

    await factory.unexposeDevice(device.logicalDeviceId);

    expect(media.sessionFor(device.logicalDeviceId, session.webRtcSessionId)!.closedWith).toBeDefined();
  });
  describe("session teardown", () => {
    interface StateFault {
      readonly label: string;
      readonly sites: ReadonlyArray<"deallocate" | "publish">;
      readonly error: () => Error;
    }
    const conflict = (): Error => new SynchronousTransactionConflictError("resource is locked by another transaction");
    const notFound = (): Error => new StatusResponseError("gone", Status.NotFound);
    const FAULTS: readonly StateFault[] = [
      { label: "stream deallocate hits a lock conflict", sites: ["deallocate"], error: conflict },
      { label: "session publish hits a lock conflict", sites: ["publish"], error: conflict },
      { label: "session publish answers NOT_FOUND", sites: ["publish"], error: notFound },
      { label: "deallocate and publish both conflict", sites: ["deallocate", "publish"], error: conflict },
    ];

    const provideOffer = (endpoint: Endpoint, originatingEndpointId = 7, videoStreams?: number[]) =>
      invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "provideOffer", {
        webRtcSessionId: null,
        sdp: "v=0\r\n",
        streamUsage: LIVE_VIEW,
        originatingEndpointId,
        ...(videoStreams === undefined ? {} : { videoStreams }),
      });
    const solicitOffer = (endpoint: Endpoint) =>
      invoke<{ webRtcSessionId: number }>(endpoint, "webRtcTransportProvider", "solicitOffer", {
        streamUsage: LIVE_VIEW,
        originatingEndpointId: 7,
      });
    const endSession = (endpoint: Endpoint, webRtcSessionId: number) =>
      invoke(endpoint, "webRtcTransportProvider", "endSession", { webRtcSessionId, reason: USER_HANGUP });
    const sessionIds = (endpoint: Endpoint): number[] =>
      (stateOf(endpoint, "webRtcTransportProvider")["currentSessions"] as Array<{ id: number }>).map((s) => s.id);
    const streamRefs = (endpoint: Endpoint): number[] =>
      (stateOf(endpoint, "cameraAvStreamManagement")["allocatedVideoStreams"] as Array<{ referenceCount: number }>).map(
        (s) => s.referenceCount,
      );
    const mediaFor = (device: MatterBridgeExposeDevice, id: number): FakeWebRtcMediaSession =>
      media.sessionFor(device.logicalDeviceId, id)!;

    const removedFabric = () => ({ fabricIndex: FabricIndex(1) }) as Fabric;

    it("revokes both offer paths on fabric leave and preserves the other fabric's viewer", async () => {
      const { device, endpoint } = await exposeCamera();
      try {
        const a = await solicitOffer(endpoint);
        const b = await provideOffer(endpoint);
        const runtime = getEndpointRuntime(endpoint.id)!;
        setEndpointRuntime(endpoint.id, { ...runtime, fabricIndex: 7 });
        const kept = await provideOffer(endpoint, 8);
        setEndpointRuntime(endpoint.id, runtime);
        await webRtcSignallingIdle();
        expect(streamRefs(endpoint)).toEqual([3]);

        const fabrics = server.server.env.get(FabricManager);
        const fabric = removedFabric();
        fabrics.events.leaving.emit(fabric);
        expect(mediaFor(device, a.webRtcSessionId).closeCalls).toBe(1);
        await fabrics.events.deleting.emit(fabric);

        expect(mediaFor(device, a.webRtcSessionId).closeCalls).toBe(1);
        expect(mediaFor(device, b.webRtcSessionId).closeCalls).toBe(1);
        expect(mediaFor(device, kept.webRtcSessionId).closeCalls).toBe(0);
        expect(sessionIds(endpoint)).toEqual([kept.webRtcSessionId]);
        expect(streamRefs(endpoint)).toEqual([1]);
        await expectMatterStatus(endSession(endpoint, a.webRtcSessionId), Status.NotFound);
      } finally {
        await factory.unexposeDevice(device.logicalDeviceId);
      }
    });

    async function useRealMediaPort(endpoint: Endpoint) {
      const openTracks: Array<() => void> = [];
      const rtc: RtcBackend = {
        createPeer: () => ({
          addVideoTrack: () => {
            let opened: (() => void) | undefined;
            openTracks.push(() => opened?.());
            return {
              onOpen: (callback) => void (opened = callback),
              onClosed: () => undefined,
              isOpen: () => true,
              sendFrame: () => true,
              close: () => undefined,
            };
          },
          addIdleMedia: () => undefined,
          setRemoteDescription: () => undefined,
          createLocalDescription: async () => "v=0\r\n",
          addRemoteCandidate: () => undefined,
          onLocalCandidate: () => undefined,
          onStateChange: () => undefined,
          close: () => undefined,
        }),
      };
      const streams = new BackendCameraStream({
        tickets: { request: async () => ({ ticket: "t", streamPath: "/stream", expiresAtUtc: undefined }) },
        backendUrl: "http://192.0.2.10:8080",
        gatewayToken: "rwt_test",
        fetchImpl: (async (_url: string, init: RequestInit) =>
          new Response(
            new ReadableStream<Uint8Array>({
              start(controller) {
                init.signal?.addEventListener("abort", () => controller.error(init.signal?.reason), { once: true });
              },
            }),
            { status: 200 },
          )) as unknown as typeof fetch,
      });
      const real = new NodeDataChannelMediaPort({ streams, backend: rtc });
      const closeReasons: number[] = [];
      const recording = {
        open: async (...args: Parameters<NodeDataChannelMediaPort["open"]>) => {
          const opened = await real.open(...args);
          const close = opened.close.bind(opened);
          opened.close = async (reason: number) => {
            closeReasons.push(reason);
            await close(reason);
          };
          return opened;
        },
      };
      const runtime = getEndpointRuntime(endpoint.id)!;
      setEndpointRuntime(endpoint.id, { ...runtime, webRtcMediaPort: recording });
      return {
        closeReasons,
        startPumps: () => openTracks.forEach((open) => open()),
      };
    }

    async function expectCleanClose(
      endpoint: Endpoint,
      end: () => unknown,
    ): Promise<void> {
      const real = await useRealMediaPort(endpoint);
      const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
      try {
        await solicitOffer(endpoint);
        await solicitOffer(endpoint);
        await solicitOffer(endpoint);
        real.startPumps();
        await webRtcSignallingIdle();

        await end();
        await webRtcSignallingIdle();
        await new Promise((resolve) => setImmediate(resolve));

        expect(real.closeReasons).toEqual([USER_HANGUP, USER_HANGUP, USER_HANGUP]);
        expect(signaller.ends.filter((entry) => entry.reason === MEDIA_TIMEOUT)).toEqual([]);
        expect(warn.mock.calls.filter(([message]) => message === "[matter-bridge] media.stream_failed")).toEqual([]);
      } finally {
        warn.mockRestore();
      }
    }

    it("closes every viewer of a removed fabric with the given reason and reports no stream failure", async () => {
      const { device, endpoint } = await exposeCamera();
      try {
        await expectCleanClose(endpoint, () => server.server.env.get(FabricManager).events.deleting.emit(removedFabric()));
        expect(sessionIds(endpoint)).toEqual([]);
      } finally {
        await factory.unexposeDevice(device.logicalDeviceId);
      }
    });

    it("closes every viewer of an unexposed camera with the given reason and reports no stream failure", async () => {
      const { device, endpoint } = await exposeCamera();
      await expectCleanClose(endpoint, () => factory.unexposeDevice(device.logicalDeviceId));
    });

    describe("remote invocations", () => {
      const REMOTE_FABRIC = 4;
      const remoteProvideOffer = (endpoint: Endpoint) =>
        endpoint.act(async (local) => {
          const remote = Object.create(local.context, {
            session: { value: { peerAddress: { fabricIndex: FabricIndex(REMOTE_FABRIC), nodeId: 5n } } },
          });
          const agent = endpoint.agentFor(remote) as unknown as Record<
            string,
            Record<string, (request: unknown) => Promise<{ webRtcSessionId: number }>>
          >;
          return agent.webRtcTransportProvider!.provideOffer!({
            webRtcSessionId: null,
            sdp: "v=0\r\n",
            streamUsage: LIVE_VIEW,
            originatingEndpointId: 7,
          });
        }) as Promise<{ webRtcSessionId: number }>;

      const knowFabric = (fabric: Fabric | undefined) => {
        const fabrics = server.server.env.get(FabricManager);
        vi.spyOn(fabrics, "maybeFor").mockImplementation((index) =>
          index === REMOTE_FABRIC ? fabric : undefined,
        );
        vi.spyOn(fabrics, "has").mockImplementation((index) => index === REMOTE_FABRIC && fabric !== undefined);
        return fabrics;
      };

      afterEach(() => vi.restoreAllMocks());

      it("accepts a session from a fabric the node still holds", async () => {
        const { device, endpoint } = await exposeCamera();
        try {
          knowFabric({ fabricIndex: FabricIndex(REMOTE_FABRIC) } as Fabric);

          const session = await remoteProvideOffer(endpoint);

          expect(sessionIds(endpoint)).toEqual([session.webRtcSessionId]);
        } finally {
          await factory.unexposeDevice(device.logicalDeviceId);
        }
      });

      it("refuses a session from a fabric the node no longer holds", async () => {
        const { device, endpoint } = await exposeCamera();
        try {
          knowFabric(undefined);

          await expectMatterStatus(remoteProvideOffer(endpoint), Status.UnsupportedAccess);

          expect(sessionIds(endpoint)).toEqual([]);
          expect(media.sessions.filter((s) => s.ref.logicalDeviceId === device.logicalDeviceId)).toEqual([]);
        } finally {
          await factory.unexposeDevice(device.logicalDeviceId);
        }
      });

      it("refuses a session from a fabric that is leaving", async () => {
        const { device, endpoint } = await exposeCamera();
        try {
          const fabric = { fabricIndex: FabricIndex(REMOTE_FABRIC) } as Fabric;
          const fabrics = knowFabric(fabric);
          fabrics.events.leaving.emit(fabric);

          await expectMatterStatus(remoteProvideOffer(endpoint), Status.UnsupportedAccess);

          expect(sessionIds(endpoint)).toEqual([]);
        } finally {
          await factory.unexposeDevice(device.logicalDeviceId);
        }
      });
    });

    it("closes a handle returned after fabric deletion without activating it", async () => {
      const { device, endpoint } = await exposeCamera();
      let entered!: () => void;
      let resume!: () => void;
      const started = new Promise<void>((resolve) => (entered = resolve));
      const held = new Promise<void>((resolve) => (resume = resolve));
      media.openHook = () => {
        entered();
        return held;
      };
      const outcome = expectMatterStatus(provideOffer(endpoint), Status.UnsupportedAccess);
      try {
        await started;
        await server.server.env.get(FabricManager).events.deleting.emit(removedFabric());
        expect(signaller.endedSignals.at(-1)?.aborted).toBe(true);
        resume();
        await outcome;

        const late = media.sessions.find((session) => session.ref.logicalDeviceId === device.logicalDeviceId);
        expect(late?.closeCalls).toBe(1);
        expect(late?.remoteOffers).toEqual([]);
        expect(webRtcSessionCount(endpoint.id)).toBe(0);
        expect(sessionIds(endpoint)).toEqual([]);
        expect(streamRefs(endpoint)).toEqual([]);
      } finally {
        resume();
        media.openHook = undefined;
        await factory.unexposeDevice(device.logicalDeviceId);
      }
    });

    function probeState(endpoint: Endpoint) {
      const events: string[] = [];
      let fault: StateFault | undefined;
      const realDeallocate = ReeveFullCameraServer.prototype.videoStreamDeallocate;
      vi.spyOn(ReeveFullCameraServer.prototype, "videoStreamDeallocate").mockImplementation(function (this: ReeveFullCameraServer, request) {
        events.push("deallocate");
        if (fault?.sites.includes("deallocate")) throw fault.error();
        return realDeallocate.call(this, request);
      });
      const changing = (endpoint.events as unknown as Record<string, Record<string, { on(f: () => void): void; off(f: () => void): void }>>)[
        "webRtcTransportProvider"
      ]!["currentSessions$Changing"]!;
      const onPublish = () => {
        events.push("publish");
        if (fault?.sites.includes("publish")) throw fault.error();
      };
      changing.on(onPublish);
      media.onClose = () => events.push("close");
      return {
        events,
        arm(next: StateFault) {
          events.length = 0;
          fault = next;
        },
        disarm() {
          fault = undefined;
        },
        dispose() {
          changing.off(onPublish);
          media.onClose = undefined;
        },
      };
    }

    afterEach(() => {
      vi.restoreAllMocks();
      signaller.nextOfferError = undefined;
      signaller.nextAnswerError = undefined;
      signaller.onPushFailure = undefined;
      signaller.beforePush = undefined;
      media.acceptOfferHook = undefined;
    });

    interface PathContext {
      readonly endpoint: Endpoint;
      readonly device: MatterBridgeExposeDevice;
      readonly arm: () => void;
    }
    interface EndingPath {
      readonly name: string;
      readonly run: (ctx: PathContext) => Promise<number>;
      readonly repairable: boolean;
    }
    const openIdle = async (ctx: PathContext): Promise<number> => {
      const session = await provideOffer(ctx.endpoint);
      await webRtcSignallingIdle();
      return session.webRtcSessionId;
    };
    const PATHS: readonly EndingPath[] = [
      {
        name: "EndSession command",
        repairable: true,
        run: async (ctx) => {
          const id = await openIdle(ctx);
          ctx.arm();
          await expect(endSession(ctx.endpoint, id)).resolves.toBeUndefined();
          return id;
        },
      },
      {
        name: "media peer ended on its own",
        repairable: true,
        run: async (ctx) => {
          const id = await openIdle(ctx);
          ctx.arm();
          mediaFor(ctx.device, id).endUnexpectedly(USER_HANGUP);
          return id;
        },
      },
      {
        name: "30 s media timeout",
        repairable: true,
        run: async (ctx) => {
          const id = await openIdle(ctx);
          ctx.arm();
          mediaFor(ctx.device, id).endUnexpectedly(MEDIA_TIMEOUT);
          return id;
        },
      },
      {
        name: "offer push failed",
        repairable: true,
        run: async (ctx) => {
          signaller.nextOfferError = "requestor unavailable";
          signaller.onPushFailure = ctx.arm;
          return (await solicitOffer(ctx.endpoint)).webRtcSessionId;
        },
      },
      {
        name: "answer push failed",
        repairable: true,
        run: async (ctx) => {
          signaller.nextAnswerError = "requestor unavailable";
          signaller.onPushFailure = ctx.arm;
          return (await provideOffer(ctx.endpoint)).webRtcSessionId;
        },
      },
      {
        name: "endpoint shutdown",
        repairable: false,
        run: async (ctx) => {
          const id = await openIdle(ctx);
          ctx.arm();
          await factory.unexposeDevice(ctx.device.logicalDeviceId);
          return id;
        },
      },
      {
        name: "bridge shutdown",
        repairable: false,
        run: async (ctx) => {
          const id = await openIdle(ctx);
          ctx.arm();
          await closeAllWebRtcSessions();
          return id;
        },
      },
    ];

    for (const path of PATHS) {
      for (const fault of FAULTS) {
        it(`${path.name}: closes the media first and repairs state when ${fault.label}`, async () => {
          vi.spyOn(console, "warn").mockImplementation(() => undefined);
          vi.spyOn(console, "debug").mockImplementation(() => undefined);
          const { device, endpoint } = await exposeCamera();
          const probe = probeState(endpoint);
          try {
            const id = await path.run({ endpoint, device, arm: () => probe.arm(fault) });
            await webRtcSignallingIdle();

            const ended = mediaFor(device, id);
            expect(ended.closeCalls).toBe(1);
            const closedAt = probe.events.indexOf("close");
            expect(closedAt).toBeGreaterThanOrEqual(0);
            expect(probe.events.slice(0, closedAt)).toEqual([]);
            expect(webRtcSessionCount(endpoint.id)).toBe(0);

            if (path.repairable) {
              probe.disarm();
              const next = await provideOffer(endpoint, 8);
              await webRtcSignallingIdle();
              expect(sessionIds(endpoint)).toEqual([next.webRtcSessionId]);
              expect(streamRefs(endpoint)).toEqual([1]);
              await endSession(endpoint, next.webRtcSessionId);
              await webRtcSignallingIdle();
              expect(sessionIds(endpoint)).toEqual([]);
              expect(streamRefs(endpoint)).toEqual([]);
            }
          } finally {
            probe.dispose();
            signaller.onPushFailure = undefined;
            await factory.unexposeDevice(device.logicalDeviceId);
          }
        });
      }
    }

    it("EndSession on a session whose stream the controller already deallocated still answers success", async () => {
      vi.spyOn(console, "debug").mockImplementation(() => undefined);
      const { device, endpoint } = await exposeCamera();
      const session = await provideOffer(endpoint);
      await webRtcSignallingIdle();
      const streamId = (stateOf(endpoint, "cameraAvStreamManagement")["allocatedVideoStreams"] as Array<{ videoStreamId: number }>)[0]!.videoStreamId;
      await invoke(endpoint, "cameraAvStreamManagement", "videoStreamDeallocate", { videoStreamId: streamId });

      await expect(endSession(endpoint, session.webRtcSessionId)).resolves.toBeUndefined();
      await webRtcSignallingIdle();

      expect(mediaFor(device, session.webRtcSessionId).closeCalls).toBe(1);
      expect(sessionIds(endpoint)).toEqual([]);
      expect(streamRefs(endpoint)).toEqual([]);
      await expectMatterStatus(endSession(endpoint, session.webRtcSessionId), Status.NotFound);
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("two viewers share the auto-allocated stream and each ending gives back exactly its own reference", async () => {
      const { device, endpoint } = await exposeCamera();
      const a = await provideOffer(endpoint, 7);
      const b = await provideOffer(endpoint, 8);
      await webRtcSignallingIdle();
      expect(streamRefs(endpoint)).toEqual([2]);

      await endSession(endpoint, a.webRtcSessionId);
      await webRtcSignallingIdle();
      expect(streamRefs(endpoint)).toEqual([1]);
      expect(sessionIds(endpoint)).toEqual([b.webRtcSessionId]);

      await endSession(endpoint, b.webRtcSessionId);
      await webRtcSignallingIdle();
      expect(streamRefs(endpoint)).toEqual([]);
      expect(sessionIds(endpoint)).toEqual([]);
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("a stream the controller allocated itself is never released by a session ending", async () => {
      const { device, endpoint } = await exposeCamera();
      const allocated = await invoke<{ videoStreamId: number }>(endpoint, "cameraAvStreamManagement", "videoStreamAllocate", {
        streamUsage: LIVE_VIEW,
        videoCodec: H264,
        minFrameRate: 1,
        maxFrameRate: 30,
        minResolution: { width: 320, height: 180 },
        maxResolution: { width: 1920, height: 1080 },
        minBitRate: 64_000,
        maxBitRate: 4_000_000,
        keyFrameInterval: 2000,
      });
      const session = await provideOffer(endpoint, 7, [allocated.videoStreamId]);
      await webRtcSignallingIdle();
      expect(streamRefs(endpoint)).toEqual([1]);

      await endSession(endpoint, session.webRtcSessionId);
      await webRtcSignallingIdle();
      expect(sessionIds(endpoint)).toEqual([]);
      expect(streamRefs(endpoint)).toEqual([1]);
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("a late end from session A leaves the live session B alone", async () => {
      const { device, endpoint } = await exposeCamera();
      const a = await provideOffer(endpoint, 7);
      const mediaA = mediaFor(device, a.webRtcSessionId);
      await endSession(endpoint, a.webRtcSessionId);
      await webRtcSignallingIdle();
      const b = await provideOffer(endpoint, 8);
      const mediaB = mediaFor(device, b.webRtcSessionId);
      expect(b.webRtcSessionId).not.toBe(a.webRtcSessionId);

      mediaA.endUnexpectedly(MEDIA_TIMEOUT);
      await webRtcSignallingIdle();

      expect(mediaA.closeCalls).toBe(1);
      expect(mediaB.closeCalls).toBe(0);
      expect(webRtcSessionCount(endpoint.id)).toBe(1);
      expect(sessionIds(endpoint)).toEqual([b.webRtcSessionId]);
      await expect(endSession(endpoint, b.webRtcSessionId)).resolves.toBeUndefined();
      await webRtcSignallingIdle();
      expect(mediaB.closeCalls).toBe(1);
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("a late end from A does not take down B when a wrapped id counter hands B A's session id", async () => {
      const { device, endpoint } = await exposeCamera();
      resetWebRtcSessions();
      const a = await provideOffer(endpoint, 7);
      const mediaA = mediaFor(device, a.webRtcSessionId);
      await factory.unexposeDevice(device.logicalDeviceId);
      resetWebRtcSessions();
      const rebuilt = await factory.exposeDevice(device);
      const endpointAgain = rebuilt[0]!.endpoint;
      const b = await provideOffer(endpointAgain, 8);
      expect(endpointAgain.id).toBe(endpoint.id);
      expect(b.webRtcSessionId).toBe(a.webRtcSessionId);
      const mediaB = media.sessions.filter((s) => s.ref.logicalDeviceId === device.logicalDeviceId).at(-1)!;
      expect(mediaB).not.toBe(mediaA);

      mediaA.endUnexpectedly(MEDIA_TIMEOUT);
      await webRtcSignallingIdle();

      expect(mediaB.closeCalls).toBe(0);
      expect(webRtcSessionCount(endpointAgain.id)).toBe(1);
      expect(sessionIds(endpointAgain)).toEqual([b.webRtcSessionId]);
      await expect(endSession(endpointAgain, b.webRtcSessionId)).resolves.toBeUndefined();
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("keeps the original push error in the log when the endpoint is already gone", async () => {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
      const { device, endpoint } = await exposeCamera();
      signaller.nextOfferError = "requestor unavailable";
      signaller.onPushFailure = () => {
        vi.spyOn(endpoint, "act").mockImplementation(() => {
          throw new Error("endpoint is closed");
        });
      };
      const session = await solicitOffer(endpoint);
      await webRtcSignallingIdle();
      vi.restoreAllMocks();

      expect(mediaFor(device, session.webRtcSessionId).closeCalls).toBe(1);
      const failures = warn.mock.calls.filter((call) => call[0] === "[matter-bridge] bridge.webrtc_signal_failed");
      expect(failures).toHaveLength(1);
      expect(failures[0]![1]).toEqual({ error: "requestor unavailable" });
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    const latestMedia = (device: MatterBridgeExposeDevice): FakeWebRtcMediaSession =>
      media.sessions.filter((s) => s.ref.logicalDeviceId === device.logicalDeviceId).at(-1)!;

    it("EndSession racing a failed offer push releases the shared stream once", async () => {
      vi.spyOn(console, "warn").mockImplementation(() => undefined);
      const { device, endpoint } = await exposeCamera();
      const b = await provideOffer(endpoint, 8);
      await webRtcSignallingIdle();
      signaller.nextOfferError = "requestor answers NOT_FOUND";
      signaller.beforePush = async () => {
        signaller.beforePush = undefined;
        await endSession(endpoint, latestMedia(device).ref.webRtcSessionId);
      };
      const a = await solicitOffer(endpoint);
      await webRtcSignallingIdle();

      expect(sessionIds(endpoint)).toEqual([b.webRtcSessionId]);
      expect(mediaFor(device, a.webRtcSessionId).closeCalls).toBe(1);
      expect(streamRefs(endpoint)).toEqual([1]);
      await endSession(endpoint, b.webRtcSessionId);
      await webRtcSignallingIdle();
      expect(streamRefs(endpoint)).toEqual([]);
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("the peer ending on its own racing a failed offer push releases the shared stream once", async () => {
      vi.spyOn(console, "warn").mockImplementation(() => undefined);
      const { device, endpoint } = await exposeCamera();
      const b = await provideOffer(endpoint, 8);
      await webRtcSignallingIdle();
      signaller.nextOfferError = "requestor answers NOT_FOUND";
      signaller.onPushFailure = () => latestMedia(device).endUnexpectedly(USER_HANGUP);
      const a = await solicitOffer(endpoint);
      await webRtcSignallingIdle();

      expect(sessionIds(endpoint)).toEqual([b.webRtcSessionId]);
      expect(mediaFor(device, a.webRtcSessionId).closeCalls).toBe(1);
      expect(streamRefs(endpoint)).toEqual([1]);
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("a ProvideOffer that fails late leaves no session in currentSessions when the controller named its stream", async () => {
      vi.spyOn(console, "warn").mockImplementation(() => undefined);
      const { device, endpoint } = await exposeCamera();
      const allocated = await invoke<{ videoStreamId: number }>(endpoint, "cameraAvStreamManagement", "videoStreamAllocate", {
        streamUsage: LIVE_VIEW,
        videoCodec: H264,
        minFrameRate: 1,
        maxFrameRate: 30,
        minResolution: { width: 320, height: 180 },
        maxResolution: { width: 1920, height: 1080 },
        minBitRate: 64_000,
        maxBitRate: 4_000_000,
        keyFrameInterval: 2000,
      });
      let fail!: () => void;
      const gate = new Promise<void>((resolve) => (fail = resolve));
      media.acceptOfferHook = async () => {
        await gate;
        throw new Error("gathering failed");
      };
      const offered = provideOffer(endpoint, 7, [allocated.videoStreamId]);
      const outcome = expect(offered).rejects.toThrow();
      await webRtcSignallingIdle();
      expect(sessionIds(endpoint)).toEqual([]);
      fail();
      await outcome;
      await webRtcSignallingIdle();

      expect(webRtcSessionCount(endpoint.id)).toBe(0);
      expect(sessionIds(endpoint)).toEqual([]);
      expect(streamRefs(endpoint)).toEqual([1]);
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("a peer ending during a failing ProvideOffer does not release the rolled-back allocation", async () => {
      vi.spyOn(console, "warn").mockImplementation(() => undefined);
      const { device, endpoint } = await exposeCamera();
      const b = await provideOffer(endpoint, 8);
      await webRtcSignallingIdle();
      media.acceptOfferHook = async (session) => {
        session.endUnexpectedly(USER_HANGUP);
        await new Promise((resolve) => setImmediate(resolve));
        throw new Error("gathering failed");
      };
      await expect(provideOffer(endpoint, 7)).rejects.toThrow();
      await webRtcSignallingIdle();

      expect(sessionIds(endpoint)).toEqual([b.webRtcSessionId]);
      expect(latestMedia(device).closeCalls).toBe(1);
      expect(streamRefs(endpoint)).toEqual([1]);
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("a SolicitOffer that collides with a reconcile commit fails cleanly and a retry succeeds", async () => {
      vi.spyOn(console, "warn").mockImplementation(() => undefined);
      const { device, endpoint } = await exposeCamera();
      const a = await provideOffer(endpoint, 7);
      await webRtcSignallingIdle();

      let release!: () => void;
      const held = new Promise<void>((resolve) => (release = resolve));
      let bodyRan!: () => void;
      const ran = new Promise<void>((resolve) => (bodyRan = resolve));
      const realAct = endpoint.act.bind(endpoint) as (actor: (agent: unknown) => unknown) => Promise<unknown>;
      vi.spyOn(endpoint, "act").mockImplementationOnce(((actor: (agent: unknown) => unknown) =>
        realAct(async (agent) => {
          const result = await actor(agent);
          bodyRan();
          await held;
          return result;
        })) as never);

      mediaFor(device, a.webRtcSessionId).endUnexpectedly(USER_HANGUP);
      await ran;
      const during = await solicitOffer(endpoint).then(
        (r) => r,
        (e: unknown) => e,
      );
      expect(during).toBeInstanceOf(SynchronousTransactionConflictError);
      release();
      await webRtcSignallingIdle();
      expect(webRtcSessionCount(endpoint.id)).toBe(0);
      expect(sessionIds(endpoint)).toEqual([]);
      expect(streamRefs(endpoint)).toEqual([]);
      const retry = await solicitOffer(endpoint);
      await webRtcSignallingIdle();
      expect(sessionIds(endpoint)).toEqual([retry.webRtcSessionId]);
      expect(streamRefs(endpoint)).toEqual([1]);
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("a burst of endings is reconciled in one write", async () => {
      const { device, endpoint } = await exposeCamera();
      const opened: number[] = [];
      for (let viewer = 0; viewer < 5; viewer += 1) {
        opened.push((await provideOffer(endpoint, 10 + viewer)).webRtcSessionId);
      }
      await webRtcSignallingIdle();
      const probe = probeState(endpoint);
      const act = vi.spyOn(endpoint, "act");
      probe.arm({ label: "recording only", sites: [], error: conflict });

      for (const id of opened) mediaFor(device, id).endUnexpectedly(USER_HANGUP);
      await webRtcSignallingIdle();

      expect(act.mock.calls.length).toBeGreaterThanOrEqual(1);
      expect(act.mock.calls.length).toBeLessThanOrEqual(2);
      expect(probe.events.filter((e) => e === "publish").length).toBeLessThanOrEqual(2);
      expect(sessionIds(endpoint)).toEqual([]);
      expect(streamRefs(endpoint)).toEqual([]);
      probe.dispose();
      await factory.unexposeDevice(device.logicalDeviceId);
    });

    it("an ending that arrives while a reconcile is running is not lost", async () => {
      const { device, endpoint } = await exposeCamera();
      const a = await provideOffer(endpoint, 7);
      const b = await provideOffer(endpoint, 8);
      await webRtcSignallingIdle();

      let release!: () => void;
      const held = new Promise<void>((resolve) => (release = resolve));
      let bodyRan!: () => void;
      const ran = new Promise<void>((resolve) => (bodyRan = resolve));
      const realAct = endpoint.act.bind(endpoint) as (actor: (agent: unknown) => unknown) => Promise<unknown>;
      vi.spyOn(endpoint, "act").mockImplementationOnce(((actor: (agent: unknown) => unknown) =>
        realAct(async (agent) => {
          const result = await actor(agent);
          bodyRan();
          return result;
        }).then(async (value) => {
          await held;
          return value;
        })) as never);

      mediaFor(device, a.webRtcSessionId).endUnexpectedly(USER_HANGUP);
      await ran;
      mediaFor(device, b.webRtcSessionId).endUnexpectedly(USER_HANGUP);
      await new Promise((resolve) => setImmediate(resolve));
      release();
      await webRtcSignallingIdle();

      expect(sessionIds(endpoint)).toEqual([]);
      expect(streamRefs(endpoint)).toEqual([]);
      await factory.unexposeDevice(device.logicalDeviceId);
    });
  });
});
