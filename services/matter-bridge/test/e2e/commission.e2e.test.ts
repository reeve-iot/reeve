import { afterAll, beforeAll, describe, expect, it } from "vitest";

import { connect } from "node:net";

import { MatterController } from "./MatterController.js";

type HarnessBackendInstance = InstanceType<typeof import("./HarnessBackend.js").HarnessBackend>;

const CLUSTER = {
  descriptor: 0x001d,
  onOff: 0x0006,
  levelControl: 0x0008,
  bridgedDeviceBasicInformation: 0x0039,
  doorLock: 0x0101,
  windowCovering: 0x0102,
  temperatureMeasurement: 0x0402,
  webRtcTransportProvider: 0x0553,
} as const;

const STREAM_USAGE_LIVE_VIEW = 3;
const END_REASON_USER_HANGUP = 2;
const CAMERA_FLEET_INDEX = 5;

const MATTER_PORT = Number(process.env.MATTER_E2E_MATTER_PORT ?? 5540);

const LARGE_PAYLOAD_CONTROLLER = process.env.MATTER_E2E_LARGE_PAYLOAD_CONTROLLER === "1";

const NAME = {
  light: "E2E On/Off Light",
  dimmable: "E2E Dimmable Light",
  sensor: "E2E Temperature Sensor",
  lock: "E2E Door Lock",
  cover: "E2E Window Cover",
  camera: "E2E Camera",
} as const;

const SKIP_REASON = process.env.MATTER_E2E_SKIP_REASON?.trim();
const describeOrSkip = SKIP_REASON ? describe.skip : describe;

if (SKIP_REASON) {
  console.warn(`\n[matter-e2e] SKIPPING commissioning harness: ${SKIP_REASON}\n`);
}

async function tcpAccepted(port: number, timeoutMs = 5_000): Promise<boolean> {
  return new Promise<boolean>((resolve) => {
    const socket = connect({ port, host: "127.0.0.1" });
    const settle = (accepted: boolean): void => {
      socket.destroy();
      resolve(accepted);
    };
    socket.setTimeout(timeoutMs, () => settle(false));
    socket.once("connect", () => settle(true));
    socket.once("error", () => settle(false));
  });
}

async function createRealOffer(): Promise<{ sdp: string; close: () => void }> {
  const { PeerConnection, Video } = await import("node-datachannel");
  const peer = new PeerConnection("e2e-media-offerer", { iceServers: [] });
  const media = new Video("video", "RecvOnly");
  media.addH264Codec(96);
  media.addSSRC(0x4545_0001, "e2e-media-offerer");
  peer.addTrack(media);

  const sdp = await new Promise<string>((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("no local offer within 10s")), 10_000);
    peer.onLocalDescription((value, type) => {
      if (type === "offer") {
        clearTimeout(timer);
        resolve(value);
      }
    });
    peer.setLocalDescription("offer");
  });
  return { sdp, close: () => peer.close() };
}

function firstWebRtcSessionId(value: unknown): number {
  const rows = Array.isArray(value) ? value : [];
  for (const row of rows) {
    if (typeof row === "number") {
      return row;
    }
    for (const [key, candidate] of Object.entries((row ?? {}) as Record<string, unknown>)) {
      if (/^(id|0)$/i.test(key) && typeof candidate === "number") {
        return candidate;
      }
    }
  }
  return -1;
}

function resolveEndpoints(node: unknown): Map<string, number> {
  const out = new Map<string, number>();
  const attributes = (node as { attributes?: Record<string, unknown> } | undefined)?.attributes ?? {};
  for (const [path, value] of Object.entries(attributes)) {
    const [ep, cluster, attr] = path.split("/");
    if (Number(cluster) === CLUSTER.bridgedDeviceBasicInformation && Number(attr) === 5) {
      if (typeof value === "string" && value.length > 0) {
        out.set(value, Number(ep));
      }
    }
  }
  return out;
}

describeOrSkip("matter-bridge e2e commissioning harness", () => {
  const controller = new MatterController(process.env.MATTER_E2E_CONTROLLER_URL || "ws://127.0.0.1:5580/ws");
  const controller2 = new MatterController(process.env.MATTER_E2E_CONTROLLER2_URL || "ws://127.0.0.1:5581/ws");
  let harness!: HarnessBackendInstance;

  let nodeId = -1;
  let endpoints = new Map<string, number>();
  let lastCode = "";

  beforeAll(async () => {
    const { HarnessBackend } = await import("./HarnessBackend.js");
    harness = new HarnessBackend();
    await harness.waitForReady();
    await controller.connect();
  }, 120_000);

  afterAll(() => {
    controller.close();
    controller2.close();
  });

  it("case 1: commissions the bridge with its initial manual pairing code", async () => {
    lastCode = await harness.openWindowAndGetCode();
    expect(lastCode).toMatch(/\d{11,}/);
    nodeId = await controller.commissionWithCode(lastCode);
    expect(nodeId).toBeGreaterThan(0);
    await harness.waitForFabricCount(1);

    const node = await controller.getNode(nodeId);
    endpoints = resolveEndpoints(node);
    for (const name of Object.values(NAME)) {
      expect(endpoints.has(name), `endpoint for "${name}" present`).toBe(true);
    }
  }, 180_000);

  it("case 2: OnOff round-trip (on/off light)", async () => {
    const ep = endpoints.get(NAME.light)!;
    await controller.sendDeviceCommand(nodeId, ep, CLUSTER.onOff, "On");
    const recorded = await harness.waitForRecorded((c) => JSON.stringify(c).includes("light.isOn"));
    expect(
      recorded.some((c) => JSON.stringify(c).includes("light.isOn")),
      "fake-backend recorded a light.isOn command",
    ).toBe(true);
    const val = await controller.readAttribute(nodeId, `${ep}/${CLUSTER.onOff}/0`);
    expect(val).toBe(true);
  }, 60_000);

  it("case 3: dimmable round-trip (LevelControl)", async () => {
    const ep = endpoints.get(NAME.dimmable)!;
    await controller.sendDeviceCommand(nodeId, ep, CLUSTER.levelControl, "MoveToLevelWithOnOff", {
      level: 191,
      transitionTime: 0,
      optionsMask: 0,
      optionsOverride: 0,
    });
    const recorded = await harness.waitForRecorded((c) => JSON.stringify(c).includes("light.brightness"));
    expect(
      recorded.some((c) => JSON.stringify(c).includes("light.brightness")),
      "fake-backend recorded a light.brightness command",
    ).toBe(true);
  }, 60_000);

  it("case 4: sensor read (TemperatureMeasurement)", async () => {
    const ep = endpoints.get(NAME.sensor)!;
    const val = (await controller.readAttribute(nodeId, `${ep}/${CLUSTER.temperatureMeasurement}/0`)) as number;
    expect(typeof val).toBe("number");
    expect(val).toBeGreaterThan(1500);
    expect(val).toBeLessThan(3000);
  }, 60_000);

  it("case 5: lock round-trip (DoorLock LockDoor/UnlockDoor)", async () => {
    const ep = endpoints.get(NAME.lock)!;
    await controller.sendDeviceCommand(nodeId, ep, CLUSTER.doorLock, "LockDoor", {}, 3000);
    let recorded = await harness.waitForRecorded((c) => JSON.stringify(c).includes('"locked"'));
    expect(recorded.some((c) => JSON.stringify(c).includes('"locked"'))).toBe(true);
    await controller.sendDeviceCommand(nodeId, ep, CLUSTER.doorLock, "UnlockDoor", {}, 3000);
    recorded = await harness.waitForRecorded((c) => JSON.stringify(c).includes('"unlocked"'));
    expect(recorded.some((c) => JSON.stringify(c).includes('"unlocked"'))).toBe(true);
  }, 60_000);

  it("case 6: cover round-trip (WindowCovering GoToLiftPercentage)", async () => {
    const ep = endpoints.get(NAME.cover)!;
    await controller.sendDeviceCommand(nodeId, ep, CLUSTER.windowCovering, "GoToLiftPercentage", {
      liftPercent100thsValue: 3000,
    });
    const recorded = await harness.waitForRecorded((c) => JSON.stringify(c).includes("cover.position"));
    expect(recorded.some((c) => JSON.stringify(c).includes("cover.position"))).toBe(true);
  }, 60_000);

  it("case 7: multi-admin — a 2nd controller joins via a FRESH ECM code", async () => {
    await controller2.connect();
    const freshCode = await harness.openWindowAndGetCode({ freshAfter: lastCode });
    expect(freshCode).not.toBe(lastCode);
    const node2 = await controller2.commissionWithCode(freshCode);
    expect(node2).toBeGreaterThan(0);
    await harness.waitForFabricCount(2);
    expect(harness.fabricCount()).toBe(2);
  }, 180_000);

  it("case 8: RemoveFabric — fabric/list shrinks back to 1", async () => {
    await harness.control({ action: "remove-fabric", fabricIndex: 2 });
    await harness.waitForFabricCount(1);
    expect(harness.fabricCount()).toBe(1);
  }, 90_000);

  it("case 9: reachability flip — Offline → BridgedDeviceBasicInformation.reachable=false", async () => {
    const ep = endpoints.get(NAME.light)!;
    const lightId = harness.deviceIds()[0];
    await harness.control({ action: "set-availability", logicalDeviceId: lightId, availability: "Offline" });
    let reachable = true;
    for (let i = 0; i < 20; i++) {
      reachable = (await controller.readAttribute(
        nodeId,
        `${ep}/${CLUSTER.bridgedDeviceBasicInformation}/17`,
      )) as boolean;
      if (reachable === false) {
        break;
      }
      await new Promise((r) => setTimeout(r, 500));
    }
    expect(reachable).toBe(false);
    await harness.control({ action: "set-availability", logicalDeviceId: lightId, availability: "Online" });
  }, 90_000);

  it("case 10: the camera endpoint is reachable for WebRTC signalling", async () => {
    const ep = endpoints.get(NAME.camera)!;

    const serverList = (await controller.readAttribute(nodeId, `${ep}/${CLUSTER.descriptor}/1`)) as number[];
    expect(serverList, "the camera endpoint composes WebRtcTransportProvider").toContain(
      CLUSTER.webRtcTransportProvider,
    );

    expect(
      await tcpAccepted(MATTER_PORT),
      `the sidecar accepts TCP on ${MATTER_PORT}, so a large-payload session is possible at all`,
    ).toBe(true);
  }, 60_000);

  it("case 11: media chain via ProvideOffer, pinned to this controller's limit", async () => {
    const ep = endpoints.get(NAME.camera)!;
    const cameraId = harness.deviceIds()[CAMERA_FLEET_INDEX]!;

    const offer = await createRealOffer();
    try {
      const invoke = controller.sendDeviceCommand(nodeId, ep, CLUSTER.webRtcTransportProvider, "ProvideOffer", {
        webRTCSessionID: null,
        sdp: offer.sdp,
        streamUsage: STREAM_USAGE_LIVE_VIEW,
        originatingEndpointID: 0,
        videoStreamID: null,
        audioStreamID: null,
      });

      if (!LARGE_PAYLOAD_CONTROLLER) {
        await expect(invoke).rejects.toThrow(/InvalidTransportType/);
        return;
      }

      await invoke;

      const media = await harness.waitForMedia((m) => m.streamRequests.some((s) => s.bytesServed > 0));
      const issued = media.ticketRequests[0];
      expect(issued, "the bridge asked the backend for a media ticket").toBeDefined();
      expect(issued!.logicalDeviceId).toBe(cameraId);

      const served = media.streamRequests[0];
      expect(served, "a request reached the backend's media route").toBeDefined();
      expect(served!.status).toBe(200);
      expect(served!.path).toBe("/media/matter-bridge/stream");
      expect(served!.ticketPresented).toBe(issued!.ticket);
      expect(served!.queryString).toBe("");
      expect(served!.bearerValid).toBe(true);
      expect(served!.logicalDeviceId).toBe(cameraId);
      expect(served!.bytesServed).toBeGreaterThan(0);

      const sessionId = firstWebRtcSessionId(
        await controller.readAttribute(nodeId, `${ep}/${CLUSTER.webRtcTransportProvider}/0`),
      );
      expect(sessionId, "the provider published a live session").toBeGreaterThan(0);
      await controller.sendDeviceCommand(nodeId, ep, CLUSTER.webRtcTransportProvider, "EndSession", {
        webRTCSessionID: sessionId,
        reason: END_REASON_USER_HANGUP,
      });

      const after = await harness.waitForMedia((m) => m.openStreams === 0);
      expect(after.openStreams, "the backend saw the media stream close").toBe(0);
      expect(after.streamRequests[0]!.closed).toBe(true);
    } finally {
      offer.close();
    }
  }, 120_000);
});
