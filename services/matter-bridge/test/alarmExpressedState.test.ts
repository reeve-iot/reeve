import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Environment } from "@matter/main";
import { SmokeCoAlarm } from "@matter/main/clusters/smoke-co-alarm";
import { afterAll, beforeAll, describe, expect, it } from "vitest";

import { StateFeed } from "../src/bridge/StateFeed.js";
import { loadConfig } from "../src/config.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { MatterServer } from "../src/matter/MatterServer.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import type {
  CanonicalCapabilityStateValue,
  CapabilityAvailabilityDescriptor,
  DeviceType,
} from "../src/protocol/index.js";
import { FakeCommandSink, createTestExposureStore } from "./fakes.js";

const toggle = (value: boolean): CanonicalCapabilityStateValue => ({ kind: "Toggle", toggle: value });
const token = (text: string): CanonicalCapabilityStateValue => ({ kind: "Enum", text });

describe("the expressed state of a detector on a live Matter node", () => {
  const storageDir = mkdtempSync(join(tmpdir(), "mb-alarm-"));
  const registry = createDefaultMapperRegistry();
  const descriptors = new Map<string, CapabilityAvailabilityDescriptor>();
  let server: MatterServer;
  let factory: EndpointFactory;
  let feed: StateFeed;

  beforeAll(async () => {
    const env = Environment.default;
    env.vars.set("storage.path", storageDir);
    server = await MatterServer.create({
      config: loadConfig({
        REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
        REEVE_WORKLOAD_TOKEN: "rwt_test",
        MATTER_BRIDGE_PORT: "0",
        MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-alarm",
      }),
      environment: env,
    });
    factory = new EndpointFactory({
      aggregator: server.aggregator,
      exposureStore: createTestExposureStore(),
      registry,
      sink: new FakeCommandSink(),
    });
    feed = new StateFeed({ factory, registry, resolveDescriptor: (id) => descriptors.get(id) });
  });

  afterAll(async () => {
    await server.close();
    resetEndpointRuntimes();
    rmSync(storageDir, { recursive: true, force: true });
  });

  let exposed = 0;

  async function expressedState(
    deviceType: DeviceType,
    prefix: string,
    flags: Record<string, boolean>,
    alarmState: string,
  ): Promise<number> {
    exposed += 1;
    const id = `a1a0${String(exposed).padStart(4, "0")}-2222-3333-4444-555566667777`;
    const keys = [...Object.keys(flags), "alarmState"].map((key) => `${prefix}.${key}`);
    const descriptor: CapabilityAvailabilityDescriptor = {
      deviceType,
      capabilities: keys.map((key) => ({ key, kind: "Enum", controllable: false, label: key, isCritical: false })),
    };
    descriptors.set(id, descriptor);
    const [built] = await factory.exposeDevice({
      logicalDeviceId: id,
      friendlyName: "Alarm",
      deviceType,
      availability: "Online",
      availabilityDescriptor: descriptor,
    });

    await feed.apply({
      logicalDeviceId: id,
      canonicalState: {
        ...Object.fromEntries(Object.entries(flags).map(([flag, on]) => [`${prefix}.${flag}`, toggle(on)])),
        [`${prefix}.alarmState`]: token(alarmState),
      },
      timestamp: new Date().toISOString(),
      sequenceNumber: 1,
    });

    const state = built!.endpoint.state as unknown as { smokeCoAlarm: { expressedState: number } };
    return state.smokeCoAlarm.expressedState;
  }

  const { Normal, SmokeAlarm, CoAlarm, HardwareFault, EndOfService } = SmokeCoAlarm.ExpressedState;

  it.each([
    ["CO detector with no detection flag set", "SmokeCoDetector", "smokecodetector", { coDetected: false }, "warning", CoAlarm],
    ["gas detector that has not flagged gas", "GasDetector", "gasdetector", { gasDetected: false }, "critical", CoAlarm],
    ["gas detector that only reports its alarm state", "GasDetector", "gasdetector", {}, "critical", CoAlarm],
    ["smoke detector at end of life", "SmokeCoDetector", "smokecodetector", { smokeDetected: false, endOfLife: true }, "warning", EndOfService],
    ["CO detector with a fault", "SmokeCoDetector", "smokecodetector", { coDetected: false, faultDetected: true }, "warning", HardwareFault],
    ["combined detector at end of life", "SmokeCoDetector", "smokecodetector", { smokeDetected: false, coDetected: false, endOfLife: true }, "warning", EndOfService],
    ["combined detector with a fault and at end of life", "SmokeCoDetector", "smokecodetector", { smokeDetected: false, coDetected: false, endOfLife: true, faultDetected: true }, "warning", HardwareFault],
    ["detector whose alarm state is normal but has a fault", "SmokeCoDetector", "smokecodetector", { smokeDetected: false, faultDetected: true }, "normal", HardwareFault],
    ["gas detector at end of life", "GasDetector", "gasdetector", { gasDetected: false, endOfLife: true }, "warning", EndOfService],
    ["gas detector with a fault", "GasDetector", "gasdetector", { gasDetected: false, faultDetected: true }, "warning", HardwareFault],
    ["smoke detector sensing smoke despite a fault", "SmokeCoDetector", "smokecodetector", { smokeDetected: true, faultDetected: true }, "critical", SmokeAlarm],
    ["CO detector sensing CO at end of life", "SmokeCoDetector", "smokecodetector", { coDetected: true, endOfLife: true }, "warning", CoAlarm],
    ["combined detector sensing CO despite a fault", "SmokeCoDetector", "smokecodetector", { smokeDetected: false, coDetected: true, faultDetected: true }, "critical", CoAlarm],
    ["gas detector sensing gas despite a fault", "GasDetector", "gasdetector", { gasDetected: true, faultDetected: true }, "critical", CoAlarm],
    ["gas detector without a detection flag whose critical alarm meets a fault", "GasDetector", "gasdetector", { faultDetected: true }, "critical", CoAlarm],
    ["healthy detector", "SmokeCoDetector", "smokecodetector", { smokeDetected: false, endOfLife: false, faultDetected: false }, "normal", Normal],
  ] as const)("expresses the condition of a %s", async (_name, deviceType, prefix, flags, alarmState, expected) => {
    expect(await expressedState(deviceType, prefix, flags, alarmState)).toBe(expected);
  });
});
