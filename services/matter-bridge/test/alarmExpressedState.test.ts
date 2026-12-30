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

describe("an alarm without a smoke channel on a live Matter node", () => {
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

  it.each([
    ["CO detector with no detection flag set", "SmokeCoDetector", "smokecodetector", ["coDetected"], "warning"],
    ["gas detector that has not flagged gas", "GasDetector", "gasdetector", ["gasDetected"], "alarm"],
    ["gas detector that only reports its alarm state", "GasDetector", "gasdetector", [], "alarm"],
  ] as const)("shows the alarm of a %s", async (_name, deviceType, prefix, flags, alarmState) => {
    const id = `a1a0${String(descriptors.size).padStart(4, "0")}-2222-3333-4444-555566667777`;
    const keys = [...flags, "alarmState"].map((key) => `${prefix}.${key}`);
    const descriptor: CapabilityAvailabilityDescriptor = {
      deviceType: deviceType as DeviceType,
      capabilities: keys.map((key) => ({ key, kind: "Enum", controllable: false, label: key, isCritical: false })),
    };
    descriptors.set(id, descriptor);
    const [built] = await factory.exposeDevice({
      logicalDeviceId: id,
      friendlyName: "Alarm",
      deviceType: deviceType as DeviceType,
      availability: "Online",
      availabilityDescriptor: descriptor,
    });

    await feed.apply({
      logicalDeviceId: id,
      canonicalState: {
        ...Object.fromEntries(flags.map((flag) => [`${prefix}.${flag}`, toggle(false)])),
        [`${prefix}.alarmState`]: token(alarmState),
      },
      timestamp: new Date().toISOString(),
      sequenceNumber: 1,
    });

    const state = built!.endpoint.state as unknown as { smokeCoAlarm: { expressedState: number } };
    expect(state.smokeCoAlarm.expressedState).toBe(SmokeCoAlarm.ExpressedState.CoAlarm);
  });
});
