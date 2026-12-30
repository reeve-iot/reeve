import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Endpoint, Environment } from "@matter/main";
import { WindowCovering } from "@matter/main/clusters/window-covering";
import { Status } from "@matter/main/types";
import { afterAll, beforeAll, beforeEach, describe, expect, it } from "vitest";

import { StateFeed } from "../src/bridge/StateFeed.js";
import { loadConfig } from "../src/config.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { MatterServer } from "../src/matter/MatterServer.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import type {
  CanonicalCapabilityStateValue,
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";
import { FakeCommandSink, createTestExposureStore } from "./fakes.js";

type State = Record<string, CanonicalCapabilityStateValue>;

interface Covering {
  type: number;
  endProductType: number;
  currentPositionLiftPercent100ths: number | null;
  targetPositionLiftPercent100ths: number | null;
  currentPositionTiltPercent100ths?: number | null;
  targetPositionTiltPercent100ths?: number | null;
  operationalStatus: { global: number; lift: number; tilt?: number };
}

function cap(key: string, extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind: "Number", controllable: true, label: key, isCritical: false, ...extra };
}

const position = cap("cover.position");
const tiltPercent = cap("cover.tiltPercent");
const tiltAngle = cap("cover.tiltAngle", { min: 30, max: 210 });
const coverState = cap("cover.state", { kind: "Enum" });
const deviceClass = cap("cover.deviceClass", { kind: "Enum", controllable: false });

const num = (number: number): CanonicalCapabilityStateValue => ({ kind: "Number", number });
const token = (text: string): CanonicalCapabilityStateValue => ({ kind: "Enum", text });

let counter = 0;
function nextId(): string {
  counter += 1;
  return `c0c0${String(counter).padStart(4, "0")}-2222-3333-4444-555566667777`;
}

function cover(
  capabilities: CapabilityAvailability[],
  canonicalState?: State,
  logicalDeviceId = nextId(),
): MatterBridgeExposeDevice {
  return {
    logicalDeviceId,
    friendlyName: "Blind",
    deviceType: "Cover",
    availability: "Online",
    availabilityDescriptor: { deviceType: "Cover", capabilities },
    ...(canonicalState === undefined ? {} : { canonicalState }),
  };
}

function covering(endpoint: Endpoint): Covering {
  return (endpoint.state as unknown as { windowCovering: Covering }).windowCovering;
}

function features(endpoint: Endpoint): Record<string, boolean> {
  return (endpoint.type.behaviors as unknown as Record<string, { features: Record<string, boolean> }>)[
    "windowCovering"
  ]!.features;
}

async function command(endpoint: Endpoint, name: string, request?: unknown): Promise<void> {
  await endpoint.act(async (agent) => {
    const behavior = (agent as unknown as Record<string, Record<string, (r?: unknown) => unknown>>)["windowCovering"]!;
    await behavior[name]!(request);
  });
}

interface Bridge {
  server: MatterServer;
  factory: EndpointFactory;
  sink: FakeCommandSink;
  expose(device: MatterBridgeExposeDevice): Promise<Endpoint>;
  report(device: MatterBridgeExposeDevice, state: State): Promise<void>;
}

async function startBridge(storageDir: string): Promise<Bridge> {
  const env = Environment.default;
  env.vars.set("storage.path", storageDir);
  const server = await MatterServer.create({
    config: loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-tilt",
    }),
    environment: env,
  });
  const sink = new FakeCommandSink();
  const registry = createDefaultMapperRegistry();
  const factory = new EndpointFactory({
    aggregator: server.aggregator,
    exposureStore: createTestExposureStore(),
    registry,
    sink,
    fabricIndex: 1,
  });
  const descriptors = new Map<string, CapabilityAvailabilityDescriptor>();
  const feed = new StateFeed({ factory, registry, resolveDescriptor: (id) => descriptors.get(id) });
  let sequence = 0;
  return {
    server,
    factory,
    sink,
    async expose(device) {
      descriptors.set(device.logicalDeviceId, device.availabilityDescriptor);
      const [built] = await factory.exposeDevice(device);
      return built!.endpoint;
    },
    async report(device, canonicalState) {
      sequence += 1;
      await feed.apply({
        logicalDeviceId: device.logicalDeviceId,
        canonicalState,
        timestamp: new Date().toISOString(),
        sequenceNumber: sequence,
      });
    },
  };
}

describe("tilting covers on a live Matter node", () => {
  const storageDir = mkdtempSync(join(tmpdir(), "mb-tilt-"));
  let bridge: Bridge;

  beforeAll(async () => {
    bridge = await startBridge(storageDir);
  });

  beforeEach(() => {
    bridge.sink.awaited.length = 0;
    bridge.sink.nextResponse = { success: true };
  });

  afterAll(async () => {
    await bridge.server.close();
    resetEndpointRuntimes();
    rmSync(storageDir, { recursive: true, force: true });
  });

  it.each([
    ["tiltPercent", tiltPercent, { "cover.tiltPercent": num(20) }, 8000],
    ["ranged tiltAngle", tiltAngle, { "cover.tiltAngle": num(165) }, 2500],
  ])("shows both the reported lift and the reported %s", async (_name, tilt, tiltState, expected) => {
    const device = cover([position, tilt]);
    const endpoint = await bridge.expose(device);

    await bridge.report(device, { "cover.position": num(30), ...tiltState });

    expect(covering(endpoint).currentPositionLiftPercent100ths).toBe(7000);
    expect(covering(endpoint).currentPositionTiltPercent100ths).toBe(expected);
  });

  it("shows lift and tilt known already when the endpoint is built", async () => {
    const endpoint = await bridge.expose(
      cover([position, tiltPercent], { "cover.position": num(30), "cover.tiltPercent": num(20) }),
    );

    expect(covering(endpoint).currentPositionLiftPercent100ths).toBe(7000);
    expect(covering(endpoint).currentPositionTiltPercent100ths).toBe(8000);
  });

  it("keeps an unreported tilt unknown while lift follows Reeve", async () => {
    const device = cover([position, tiltPercent]);
    const endpoint = await bridge.expose(device);

    await bridge.report(device, { "cover.position": num(30) });

    expect(covering(endpoint).currentPositionLiftPercent100ths).toBe(7000);
    expect(covering(endpoint).currentPositionTiltPercent100ths).toBeNull();
  });

  const classes = ["blind", "garage", "curtain", "shade"].flatMap((name) => [
    [name, "with tilt", [tiltPercent]] as const,
    [name, "without tilt", []] as const,
  ]);

  it.each(classes)("accepts a %s %s reporting its class, movement and positions", async (name, _label, extra) => {
    const device = cover([position, coverState, deviceClass, ...extra]);
    const endpoint = await bridge.expose(device);

    await bridge.report(device, {
      "cover.position": num(30),
      "cover.tiltPercent": num(20),
      "cover.state": token("opening"),
      "cover.deviceClass": token(name),
    });

    expect(covering(endpoint).currentPositionLiftPercent100ths).toBe(7000);
    expect(covering(endpoint).operationalStatus.lift).toBe(WindowCovering.MovementStatus.Opening);
    if (extra.length > 0) {
      expect(covering(endpoint).currentPositionTiltPercent100ths).toBe(8000);
      expect(covering(endpoint).type).toBe(WindowCovering.WindowCoveringType.TiltBlindLift);
      expect(covering(endpoint).endProductType).toBe(WindowCovering.EndProductType.InteriorBlind);
    } else {
      expect(covering(endpoint).type).not.toBe(WindowCovering.WindowCoveringType.TiltBlindLift);
    }
  });

  it.each([
    ["no tilt capability", []],
    ["a tilt angle without a range", [cap("cover.tiltAngle")]],
    ["a tilt angle with an empty range", [cap("cover.tiltAngle", { min: 5, max: 5 })]],
  ])("offers only lift for a cover with %s", async (_name, extra) => {
    const endpoint = await bridge.expose(cover([position, ...extra]));

    expect(features(endpoint)).toMatchObject({ lift: true, positionAwareLift: true, tilt: false, positionAwareTilt: false });
  });

  it("publishes a tilt command as the open percentage", async () => {
    const endpoint = await bridge.expose(cover([position, tiltPercent]));

    await command(endpoint, "goToTiltPercentage", { tiltPercent100thsValue: 8000 });

    expect(bridge.sink.awaited.map((c) => c.request.values)).toEqual([
      [{ key: "cover.tiltPercent", kind: "Number", numberValue: 20 }],
    ]);
    expect(covering(endpoint).currentPositionTiltPercent100ths).toBe(8000);
  });

  it("publishes a tilt command as the angle that projects back to the same tilt", async () => {
    const device = cover([position, tiltAngle]);
    const endpoint = await bridge.expose(device);

    await command(endpoint, "goToTiltPercentage", { tiltPercent100thsValue: 2500 });
    const sent = bridge.sink.awaited[0]!.request.values[0]!;
    await bridge.report(device, { "cover.tiltAngle": num(sent.numberValue!) });

    expect(sent).toEqual({ key: "cover.tiltAngle", kind: "Number", numberValue: 165 });
    expect(covering(endpoint).currentPositionTiltPercent100ths).toBe(2500);
  });

  it("publishes a whole tilt angle", async () => {
    const endpoint = await bridge.expose(cover([position, cap("cover.tiltAngle", { min: 0, max: 180 })]));

    await command(endpoint, "goToTiltPercentage", { tiltPercent100thsValue: 3400 });

    expect(bridge.sink.awaited.map((c) => c.request.values)).toEqual([
      [{ key: "cover.tiltAngle", kind: "Number", numberValue: 119 }],
    ]);
  });

  it("refuses a tilt command for a read-only tilt", async () => {
    const endpoint = await bridge.expose(cover([position, cap("cover.tiltPercent", { controllable: false })]));

    await expect(command(endpoint, "goToTiltPercentage", { tiltPercent100thsValue: 8000 })).rejects.toMatchObject({
      code: Status.UnsupportedAccess,
    });

    expect(bridge.sink.awaited).toHaveLength(0);
  });

  it("leaves the tilt where it was when Reeve rejects a tilt command", async () => {
    const endpoint = await bridge.expose(cover([position, tiltPercent], { "cover.tiltPercent": num(20) }));
    bridge.sink.nextResponse = { success: false };

    await expect(command(endpoint, "goToTiltPercentage", { tiltPercent100thsValue: 1000 })).rejects.toMatchObject({
      code: Status.Failure,
    });

    expect(covering(endpoint).currentPositionTiltPercent100ths).toBe(8000);
  });

  const liftCommands = [
    ["goToLiftPercentage", { liftPercent100thsValue: 1000 }],
    ["upOrOpen", undefined],
    ["downOrClose", undefined],
    ["stopMotion", undefined],
  ] as const;

  it.each(liftCommands)("does not move the tilt on %s", async (name, request) => {
    const endpoint = await bridge.expose(
      cover([position, coverState, tiltPercent], { "cover.position": num(30), "cover.tiltPercent": num(20) }),
    );

    await command(endpoint, name, request);

    expect(covering(endpoint).currentPositionTiltPercent100ths).toBe(8000);
    expect(covering(endpoint).targetPositionTiltPercent100ths).toBe(8000);
    expect(covering(endpoint).operationalStatus.tilt).toBe(WindowCovering.MovementStatus.Stopped);
  });

  it.each(liftCommands)("leaves an unknown tilt unknown on %s", async (name, request) => {
    const endpoint = await bridge.expose(cover([position, coverState, tiltPercent]));

    await command(endpoint, name, request);

    expect(covering(endpoint).currentPositionTiltPercent100ths).toBeNull();
    expect(covering(endpoint).operationalStatus.tilt).toBe(WindowCovering.MovementStatus.Stopped);
  });

  it("does not move the lift on a tilt command", async () => {
    const endpoint = await bridge.expose(cover([position, tiltPercent], { "cover.position": num(30) }));

    await command(endpoint, "goToTiltPercentage", { tiltPercent100thsValue: 1000 });

    expect(covering(endpoint).currentPositionLiftPercent100ths).toBe(7000);
    expect(covering(endpoint).targetPositionLiftPercent100ths).toBe(7000);
  });
});

describe("a cover whose tilt appears or disappears over persisted storage", () => {
  const storageDir = mkdtempSync(join(tmpdir(), "mb-tilt-upgrade-"));

  afterAll(() => {
    resetEndpointRuntimes();
    rmSync(storageDir, { recursive: true, force: true });
  });

  async function onFreshStart(body: (bridge: Bridge) => Promise<void>): Promise<void> {
    const bridge = await startBridge(storageDir);
    try {
      await body(bridge);
    } finally {
      await bridge.server.close();
      resetEndpointRuntimes();
    }
  }

  it("keeps the endpoint number and loads the new feature set, in both directions", async () => {
    const id = nextId();
    const state = { "cover.position": num(30), "cover.tiltPercent": num(20) };
    const liftOnly = cover([position], { "cover.position": num(30) }, id);
    const tilting = cover([position, tiltPercent], state, id);
    let number: number | undefined;

    await onFreshStart(async (bridge) => {
      const endpoint = await bridge.expose(liftOnly);
      await command(endpoint, "goToLiftPercentage", { liftPercent100thsValue: 7000 });
      number = endpoint.number;
    });
    await onFreshStart(async (bridge) => {
      const endpoint = await bridge.expose(tilting);
      expect(endpoint.number).toBe(number);
      expect(features(endpoint)).toMatchObject({ tilt: true, positionAwareTilt: true });
      expect(covering(endpoint).currentPositionTiltPercent100ths).toBe(8000);
      expect(covering(endpoint).type).toBe(WindowCovering.WindowCoveringType.TiltBlindLift);
      await command(endpoint, "goToTiltPercentage", { tiltPercent100thsValue: 8000 });
    });
    await onFreshStart(async (bridge) => {
      const endpoint = await bridge.expose(liftOnly);
      expect(endpoint.number).toBe(number);
      expect(features(endpoint)).toMatchObject({ tilt: false, positionAwareTilt: false });
      expect(covering(endpoint).currentPositionLiftPercent100ths).toBe(7000);
      expect(covering(endpoint).type).toBe(WindowCovering.WindowCoveringType.Rollershade);
    });
  }, 60_000);

  it("rebuilds a running endpoint when the descriptor gains tilt", async () => {
    await onFreshStart(async (bridge) => {
      const id = nextId();
      const before = await bridge.expose(cover([position], undefined, id));
      const number = before.number;

      await bridge.factory.unexposeDevice(id, true);
      const after = await bridge.expose(cover([position, tiltPercent], { "cover.tiltPercent": num(20) }, id));

      expect(after.number).toBe(number);
      expect(covering(after).currentPositionTiltPercent100ths).toBe(8000);
    });
  }, 60_000);
});
