import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Environment } from "@matter/main";
import { afterAll, beforeAll, describe, expect, it } from "vitest";

import { MatterServer } from "../src/matter/MatterServer.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { loadConfig } from "../src/config.js";
import type { MatterBridgeExposeDevice } from "../src/protocol/index.js";
import { FakeCommandSink, createTestExposureStore,
} from "./fakes.js";

const SENSOR_ID = "3840fc32-50e1-42c0-852a-e9434bec97fa";
const CLIMATE_ID = "0472b07c-03a4-4707-976e-432075c95cbf";

function number(n: number) {
  return { kind: "Number" as const, number: n };
}

function thermometer(): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: SENSOR_ID,
    friendlyName: "Termometr Test",
    deviceType: "Sensor",
    availability: "Online",
    availabilityDescriptor: {
      deviceType: "Sensor",
      capabilities: [
        { key: "sensor.temperature", kind: "Number", controllable: false, label: "", isCritical: false },
        { key: "sensor.humidity", kind: "Number", controllable: false, label: "", isCritical: false },
        { key: "sensor.batteryLevel", kind: "Number", controllable: false, label: "", isCritical: false },
      ],
    },
    canonicalState: {
      "sensor.temperature": number(28),
      "sensor.humidity": number(53.7),
      "sensor.batteryLevel": number(100),
    },
  };
}

function thermostat(): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: CLIMATE_ID,
    friendlyName: "Termostat Test",
    deviceType: "Climate",
    availability: "Online",
    availabilityDescriptor: {
      deviceType: "Climate",
      capabilities: [
        { key: "climate.currentTemperature", kind: "Number", controllable: false, label: "", isCritical: false },
        { key: "climate.targetTemperature", kind: "Number", controllable: true, label: "", isCritical: false },
      ],
    },
    canonicalState: {
      "climate.currentTemperature": number(26.9),
      "climate.targetTemperature": number(22.5),
    },
  };
}

let canConstruct = true;
let probeRoot = "";
try {
  probeRoot = mkdtempSync(join(tmpdir(), "mb-seed-probe-"));
} catch {
  canConstruct = false;
}
const maybe = canConstruct ? describe : describe.skip;

maybe("EndpointFactory seeds the initial canonical state", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-seed-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-seed",
    });
    server = await MatterServer.create({ config, environment: env });
  });

  afterAll(async () => {
    await server?.close();
    resetEndpointRuntimes();
    for (const d of [storageDir, probeRoot]) {
      if (d) {
        try {
          rmSync(d, { recursive: true, force: true });
        } catch {
        }
      }
    }
  });

  function factory(): EndpointFactory {
    return new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: createDefaultMapperRegistry(),
      sink: new FakeCommandSink(),
      fabricIndex: 1,
    });
  }

  it("a sensor reports its known temperature/humidity immediately, not the 0 default", async () => {
    const f = factory();
    const built = await f.exposeDevice(thermometer());
    expect(built).toHaveLength(1);

    const state = built[0]!.endpoint.state as unknown as {
      temperatureMeasurement: { measuredValue: number };
      relativeHumidityMeasurement: { measuredValue: number };
      powerSource: { batPercentRemaining: number };
    };
    expect(state.temperatureMeasurement.measuredValue).toBe(2800);
    expect(state.relativeHumidityMeasurement.measuredValue).toBe(5370);
    expect(state.powerSource.batPercentRemaining).toBe(200);

    await f.unexposeDevice(SENSOR_ID);
  });

  it("a thermostat reports its known local temperature, not the 20 °C default", async () => {
    const f = factory();
    const built = await f.exposeDevice(thermostat());

    const state = built[0]!.endpoint.state as unknown as {
      thermostat: { localTemperature: number; occupiedHeatingSetpoint: number };
    };
    expect(state.thermostat.localTemperature).toBe(2690);
    expect(state.thermostat.occupiedHeatingSetpoint).toBe(2250);

    await f.unexposeDevice(CLIMATE_ID);
  });

  it("a device with a room carries it as a FixedLabel entry", async () => {
    const f = factory();
    const withRoom = { ...thermometer(), logicalDeviceId: "aaaa1111-2222-3333-4444-555566667777", roomName: "Sypialnia" };
    const built = await f.exposeDevice(withRoom);

    const state = built[0]!.endpoint.state as unknown as {
      fixedLabel: { labelList: Array<{ label: string; value: string }> };
    };
    expect(state.fixedLabel.labelList).toContainEqual({ label: "room", value: "Sypialnia" });

    await f.unexposeDevice(withRoom.logicalDeviceId);
  });

  it("a device with no room does not declare a FixedLabel cluster", async () => {
    const f = factory();
    const noRoom = { ...thermometer(), logicalDeviceId: "bbbb1111-2222-3333-4444-555566667777" };
    const built = await f.exposeDevice(noRoom);

    expect((built[0]!.endpoint.state as unknown as Record<string, unknown>)["fixedLabel"]).toBeUndefined();

    await f.unexposeDevice(noRoom.logicalDeviceId);
  });

  it("a device exposed without canonical state still builds on its defaults", async () => {
    const f = factory();
    const { canonicalState: _drop, ...noState } = thermometer();
    const bare = { ...noState, logicalDeviceId: "11111111-2222-3333-4444-555566667777" };
    const built = await f.exposeDevice(bare);

    const state = built[0]!.endpoint.state as unknown as {
      temperatureMeasurement: { measuredValue: number };
    };
    expect(state.temperatureMeasurement.measuredValue).toBe(0);

    await f.unexposeDevice(bare.logicalDeviceId);
  });
});
