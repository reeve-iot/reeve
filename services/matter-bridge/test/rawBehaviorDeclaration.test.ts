import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Endpoint, Environment } from "@matter/main";
import { afterAll, beforeAll, describe, expect, it } from "vitest";

import { OnOffLightDevice } from "@matter/main/devices/on-off-light";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";

import { MatterServer } from "../src/matter/MatterServer.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { StateFeed } from "../src/bridge/StateFeed.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import { type DeviceMapper, DeviceMapperRegistry } from "../src/matter/DeviceMapper.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { singleRef } from "../src/matter/identifiers.js";
import { loadConfig } from "../src/config.js";
import type {
  CanonicalCapabilityStateValue,
  CapabilityAvailability,
  DeviceType,
  MatterBridgeExposeDevice,
  MatterBridgeStateMessage,
} from "../src/protocol/index.js";
import { FakeCommandSink, createTestExposureStore,
} from "./fakes.js";

function cap(key: string, kind: CapabilityAvailability["kind"], tokens?: readonly string[]): CapabilityAvailability {
  return {
    key,
    kind,
    controllable: true,
    label: key,
    isCritical: false,
    ...(tokens ? { allowedTokens: [...tokens] } : {}),
  };
}

type Frame = Readonly<Record<string, CanonicalCapabilityStateValue>>;

function rawEntries(endpoint: Endpoint): ReadonlyArray<{ key: string; value: string }> {
  return (
    (endpoint.state as unknown as { reeveRaw?: { entries?: ReadonlyArray<{ key: string; value: string }> } }).reeveRaw
      ?.entries ?? []
  );
}

function rawValue(endpoint: Endpoint, key: string): string | undefined {
  return rawEntries(endpoint).find((e) => e.key === key)?.value;
}

function clusterAttr(endpoint: Endpoint, cluster: string, attr: string): unknown {
  return (endpoint.state as unknown as Record<string, Record<string, unknown> | undefined>)[cluster]?.[attr];
}

interface Case {
  readonly name: string;
  readonly deviceType: DeviceType;
  readonly caps: readonly CapabilityAvailability[];
  readonly initial: Frame;
  readonly frame: Frame;
  readonly expectStandard: readonly [cluster: string, attr: string, value: unknown][];
  readonly expectRaw: Readonly<Record<string, string>>;
}

const CASES: readonly Case[] = [
  {
    name: "Climate (AC): swingMode rides raw while the cooling setpoint lands",
    deviceType: "Climate",
    caps: [
      cap("climate.currentTemperature", "Number"),
      cap("climate.targetTemperature", "Number"),
      cap("climate.mode", "Enum", ["system_off", "cool", "heat", "dry", "fan_only", "auto"]),
      cap("climate.swingMode", "Enum", ["off", "on", "auto"]),
      cap("climate.swingHorizontalMode", "Enum", ["off", "on", "auto"]),
    ],
    initial: {
      "climate.currentTemperature": { kind: "Number", number: 27 },
      "climate.targetTemperature": { kind: "Number", number: 20 },
      "climate.mode": { kind: "Enum", text: "cool" },
      "climate.swingMode": { kind: "Enum", text: "on" },
    },
    frame: {
      "climate.currentTemperature": { kind: "Number", number: 26.5 },
      "climate.targetTemperature": { kind: "Number", number: 22 },
      "climate.mode": { kind: "Enum", text: "cool" },
      "climate.swingMode": { kind: "Enum", text: "auto" },
      "climate.swingHorizontalMode": { kind: "Enum", text: "on" },
    },
    expectStandard: [
      ["thermostat", "occupiedCoolingSetpoint", 2200],
      ["thermostat", "localTemperature", 2650],
    ],
    expectRaw: { swingMode: "auto", swingHorizontalMode: "on" },
  },
  {
    name: "Light (on/off only): effect rides raw while onOff lands",
    deviceType: "Light",
    caps: [cap("light.isOn", "Toggle"), cap("light.effect", "OpenEnum", ["none", "colorloop"])],
    initial: { "light.isOn": { kind: "Toggle", toggle: false } },
    frame: {
      "light.isOn": { kind: "Toggle", toggle: true },
      "light.effect": { kind: "OpenEnum", text: "colorloop" },
    },
    expectStandard: [["onOff", "onOff", true]],
    expectRaw: { effect: "colorloop" },
  },
  {
    name: "Cover: a range-less tiltAngle rides raw while the lift position lands",
    deviceType: "Cover",
    caps: [cap("cover.position", "Number"), cap("cover.tiltAngle", "Number")],
    initial: { "cover.position": { kind: "Number", number: 100 } },
    frame: {
      "cover.position": { kind: "Number", number: 40 },
      "cover.tiltAngle": { kind: "Number", number: 33 },
    },
    expectStandard: [["windowCovering", "currentPositionLiftPercent100ths", 6000]],
    expectRaw: { tiltAngle: "33" },
  },
  {
    name: "Lock: a jam mirrors on raw while lockState lands",
    deviceType: "Lock",
    caps: [cap("lock.lockState", "Enum", ["locked", "unlocked", "jammed"]), cap("lock.changedBy", "Text")],
    initial: { "lock.lockState": { kind: "Enum", text: "locked" } },
    frame: {
      "lock.lockState": { kind: "Enum", text: "jammed" },
      "lock.changedBy": { kind: "Text", text: "keypad" },
    },
    expectStandard: [["doorLock", "lockState", 0]],
    expectRaw: { lockState: "jammed", changedBy: "keypad" },
  },
  {
    name: "Fan: presetMode keeps its raw mirror while ModeSelect + onOff land",
    deviceType: "Fan",
    caps: [cap("fan.isOn", "Toggle"), cap("fan.presetMode", "OpenEnum", ["auto", "nature", "sleep"])],
    initial: { "fan.isOn": { kind: "Toggle", toggle: false } },
    frame: {
      "fan.isOn": { kind: "Toggle", toggle: true },
      "fan.presetMode": { kind: "OpenEnum", text: "nature" },
    },
    expectStandard: [
      ["onOff", "onOff", true],
      ["modeSelect", "currentMode", 1],
    ],
    expectRaw: { presetMode: "nature" },
  },
];

let canConstruct = true;
let probeRoot = "";
try {
  probeRoot = mkdtempSync(join(tmpdir(), "mb-raw-probe-"));
} catch {
  canConstruct = false;
}
const maybe = canConstruct ? describe : describe.skip;
if (!canConstruct) {
  // eslint-disable-next-line no-console
  console.warn("[rawBehaviorDeclaration] SKIPPED: cannot create temp storage dir");
}

maybe("a mapper that writes Reeve Raw carries it on a LIVE endpoint", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;
  let factory: EndpointFactory;
  const registry = createDefaultMapperRegistry();

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-raw-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-raw",
    });
    server = await MatterServer.create({ config, environment: env });
    factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry,
      sink: new FakeCommandSink(),
      fabricIndex: 1,
    });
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

  const idFor = (i: number): string => `c8fcd783-98ff-4ddf-badf-a2aa34e5518${i}`;

  CASES.forEach((c, i) => {
    it(c.name, async () => {
      const logicalDeviceId = idFor(i);
      const device: MatterBridgeExposeDevice = {
        logicalDeviceId,
        friendlyName: `${c.deviceType} probe`,
        deviceType: c.deviceType,
        availability: "Online",
        availabilityDescriptor: { deviceType: c.deviceType, capabilities: [...c.caps] },
        canonicalState: c.initial,
      };

      const built = await factory.exposeDevice(device);
      expect(built.length, "the mapper must build at least one endpoint").toBeGreaterThan(0);
      const endpoint = factory.endpointFor(singleRef(logicalDeviceId))!;

      expect(
        Object.keys((endpoint.behaviors as unknown as { supported: Record<string, unknown> }).supported),
        `${c.deviceType}: the built endpoint must declare the reeveRaw behavior`,
      ).toContain("reeveRaw");

      const feed = new StateFeed({
        factory,
        registry,
        resolveDescriptor: () => device.availabilityDescriptor,
      });
      const message: MatterBridgeStateMessage = {
        logicalDeviceId,
        sequenceNumber: 7,
        timestamp: "2026-07-31T15:47:22.000Z",
        canonicalState: c.frame,
      };
      await expect(feed.apply(message)).resolves.toMatchObject({ applied: true });

      for (const [cluster, attr, value] of c.expectStandard) {
        expect(clusterAttr(endpoint, cluster, attr), `${c.deviceType}: ${cluster}.${attr}`).toEqual(value);
      }
      for (const [key, value] of Object.entries(c.expectRaw)) {
        expect(rawValue(endpoint, key), `${c.deviceType}: reeveRaw entry '${key}'`).toBe(value);
      }

      await factory.unexposeDevice(logicalDeviceId);
    });
  });

  it("a mapper that writes an UNDECLARED cluster is reported at BUILD time (rate-limited), keeping the endpoint", async () => {
    const errors: unknown[][] = [];
    const original = console.error;
    console.error = (...args: unknown[]) => {
      errors.push(args);
    };
    try {
      const logicalDeviceId = "c8fcd783-98ff-4ddf-badf-a2aa34e551ff";
      const brokenMapper: DeviceMapper = {
        deviceType: "Climate",
        matterEndpoints: (device) => [
          {
            type: OnOffLightDevice.with(BridgedDeviceBasicInformationServer),
            member: singleRef(device.logicalDeviceId),
            defaults: { onOff: { onOff: false } },
          },
        ],
        stateToAttributes: () => ({
          set: { onOff: { onOff: true }, reeveRaw: { entries: [{ key: "swingMode", value: "on" }] } },
          applied: [{ clusterId: "onOff", attributeName: "onOff", value: true }],
        }),
        wireCommands: () => {},
      };
      const factoryWithBroken = new EndpointFactory({
      exposureStore: createTestExposureStore(),
        aggregator: server.aggregator,
        registry: new DeviceMapperRegistry().register(brokenMapper),
        sink: new FakeCommandSink(),
        fabricIndex: 1,
      });

      const device: MatterBridgeExposeDevice = {
        logicalDeviceId,
        friendlyName: "Broken AC",
        deviceType: "Climate",
        availability: "Online",
        availabilityDescriptor: { deviceType: "Climate", capabilities: [...CASES[0]!.caps] },
        canonicalState: CASES[0]!.initial,
      };
      const built = await factoryWithBroken.exposeDevice(device);
      expect(built, "the endpoint must still be built").toHaveLength(1);

      for (let i = 0; i < 2; i++) {
        await factoryWithBroken.unexposeDevice(logicalDeviceId, true);
        await factoryWithBroken.exposeDevice(device);
      }
      const gaps = errors.filter((e) => String(e[0]).includes("bridge.endpoint_behavior_gap"));
      expect(gaps).toHaveLength(2);
      expect((gaps[0]![1] as { undeclaredClusters: string[] }).undeclaredClusters).toEqual(["reeveRaw"]);

      await factoryWithBroken.unexposeDevice(logicalDeviceId);
    } finally {
      console.error = original;
    }
  });

  it("the AC's expose seed carries its raw entries onto the newborn endpoint (born-correct)", async () => {
    const logicalDeviceId = "c8fcd783-98ff-4ddf-badf-a2aa34e5518f";
    const climate = CASES[0]!;
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId,
      friendlyName: "Klimatyzacja",
      deviceType: "Climate",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Climate", capabilities: [...climate.caps] },
      canonicalState: climate.initial,
    };
    await factory.exposeDevice(device);
    const endpoint = factory.endpointFor(singleRef(logicalDeviceId))!;

    expect(rawValue(endpoint, "swingMode")).toBe("on");
    expect(clusterAttr(endpoint, "thermostat", "localTemperature")).toBe(2700);
    expect(clusterAttr(endpoint, "thermostat", "occupiedCoolingSetpoint")).toBe(2000);

    await factory.unexposeDevice(logicalDeviceId);
  });
});
