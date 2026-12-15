import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { DeviceTypeConformanceService, Endpoint, Environment } from "@matter/main";
import { miredsToXy } from "@matter/main/behaviors/color-control";
import { afterAll, beforeAll, beforeEach, describe, expect, it } from "vitest";

import { loadConfig } from "../src/config.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { MatterServer } from "../src/matter/MatterServer.js";
import { singleRef } from "../src/matter/identifiers.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import { matterToXy, rgbToXy } from "../src/matter/valueKinds.js";
import type {
  CanonicalCapabilityStateValue,
  CapabilityAvailability,
  ColorValue,
  DeviceType,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";
import { FakeCommandSink, FakeSceneSink, FakeSnapshotSource, createTestExposureStore } from "./fakes.js";

function cap(key: string, kind: CapabilityAvailability["kind"], extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind, controllable: true, label: key, isCritical: false, ...extra };
}

let serial = 0;
function device(deviceType: DeviceType, capabilities: CapabilityAvailability[], extra: Partial<MatterBridgeExposeDevice> = {}): MatterBridgeExposeDevice {
  serial += 1;
  return {
    logicalDeviceId: `c0f0${serial.toString(16).padStart(4, "0")}-2222-3333-4444-555566667777`,
    friendlyName: `${deviceType} ${serial}`,
    deviceType,
    availability: "Online",
    availabilityDescriptor: { deviceType, capabilities },
    ...extra,
  };
}

type Agent = Record<string, Record<string, (...a: unknown[]) => Promise<void>>>;
async function act(endpoint: Endpoint, fn: (agent: Agent) => Promise<void>): Promise<void> {
  await endpoint.act((agent) => fn(agent as unknown as Agent));
}

const ON_OFF = cap("light.isOn", "Toggle");
const BRIGHTNESS = cap("light.brightness", "Number");
const COLOR_TEMP = cap("light.colorTemperature", "Number", { unit: "kelvin", min: 2000, max: 6500 });
const COLOR = cap("light.color", "Color");
const COLOR_MODE = cap("light.colorMode", "OpenEnum", { allowedTokens: ["hs", "color_temp"] });
const WHILE_OFF = { optionsMask: { executeIfOff: true }, optionsOverride: { executeIfOff: true } };
const BATTERY = (prefix: string) => cap(`${prefix}.batteryLevel`, "Number");

describe("matter.js device-type validation of the bridged endpoints", () => {
  let storageDir: string;
  let server: MatterServer;
  let factory: EndpointFactory;
  let sink: FakeCommandSink;

  beforeAll(async () => {
    storageDir = mkdtempSync(join(tmpdir(), "mb-dtc-"));
    const env = Environment.default;
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-dtc",
    });
    server = await MatterServer.create({ config, environment: env });
    sink = new FakeCommandSink();
    factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: createDefaultMapperRegistry(),
      sink,
      sceneSink: new FakeSceneSink(),
      snapshotSource: new FakeSnapshotSource(),
      fabricIndex: 1,
      mapperConfig: { composeLcdFallback: true },
    });
  });

  afterAll(async () => {
    await server?.close();
    resetEndpointRuntimes();
    rmSync(storageDir, { recursive: true, force: true });
  });

  beforeEach(() => {
    sink.published.length = 0;
  });

  async function expose(d: MatterBridgeExposeDevice): Promise<Endpoint[]> {
    const built = await factory.exposeDevice(d);
    return built.map((b) => b.endpoint as Endpoint);
  }

  async function push(ep: Endpoint, d: MatterBridgeExposeDevice, state: Record<string, CanonicalCapabilityStateValue>) {
    const projection = createDefaultMapperRegistry()
      .forType(d.deviceType)!
      .stateToAttributes(singleRef(d.logicalDeviceId), state, d.availabilityDescriptor);
    await factory.translatorForEndpointId(ep.id)!.applyProjection(ep, projection);
  }

  function publishedColors(): ColorValue[] {
    return sink.published.flatMap((c) => c.request.values).filter((v) => v.key === "light.color").map((v) => v.colorValue!);
  }

  const shapes: Array<[string, MatterBridgeExposeDevice]> = [
    ["an on/off light", device("Light", [ON_OFF])],
    ["a dimmable light", device("Light", [ON_OFF, BRIGHTNESS])],
    ["a colour-temperature light", device("Light", [ON_OFF, BRIGHTNESS, COLOR_TEMP])],
    ["a colour light with colour temperature", device("Light", [ON_OFF, BRIGHTNESS, COLOR_TEMP, COLOR])],
    ["a colour light without colour temperature", device("Light", [ON_OFF, BRIGHTNESS, COLOR])],
    ["a siren with volume", device("Siren", [cap("siren.isOn", "Toggle"), cap("siren.volume", "Number")])],
    ["a humidifier", device("Humidifier", [cap("humidifier.isOn", "Toggle")])],
    ["a valve and its plug fallback", device("Valve", [cap("valve.isOpen", "Toggle")])],
    ["a media player and its plug fallback", device("MediaPlayer", [cap("mediaplayer.volume", "Number"), cap("mediaplayer.isMuted", "Toggle")])],
    ["a vacuum", device("Vacuum", [cap("vacuum.activity", "Enum"), cap("vacuum.command", "Enum")])],
    ["a battery smoke detector", device("SmokeCoDetector", [cap("smokecodetector.smokeDetected", "Toggle"), BATTERY("smokecodetector")])],
    [
      "a battery CO-only detector with a sensitivity",
      device("SmokeCoDetector", [cap("smokecodetector.coDetected", "Toggle"), cap("smokecodetector.sensitivity", "Enum"), BATTERY("smokecodetector")]),
    ],
    [
      "a battery gas detector with a sensitivity",
      device("GasDetector", [cap("gasdetector.gasDetected", "Toggle"), cap("gasdetector.sensitivity", "Enum"), BATTERY("gasdetector")]),
    ],
    [
      "a laundry washer with programmes, power and a countdown",
      device("Appliance", [
        cap("appliance.deviceClass", "Enum", { controllable: false, allowedTokens: ["laundry_washer"] }),
        cap("appliance.operationalState", "Enum", { controllable: false, allowedTokens: ["stopped", "running", "paused", "error"] }),
        cap("appliance.command", "Enum", { allowedTokens: ["start", "pause", "resume", "stop"] }),
        cap("appliance.mode", "OpenEnum", { allowedTokens: ["cotton", "delicates", "quick_wash"] }),
        cap("appliance.remainingTime", "Number", { controllable: false }),
        cap("appliance.isOn", "Toggle"),
      ]),
    ],
    [
      "a laundry dryer that only reports its state",
      device("Appliance", [
        cap("appliance.deviceClass", "Enum", { controllable: false, allowedTokens: ["laundry_dryer"] }),
        cap("appliance.operationalState", "Enum", { controllable: false, allowedTokens: ["stopped", "running", "paused", "error"] }),
      ]),
    ],
    [
      "a dishwasher with programmes and start and stop",
      device("Appliance", [
        cap("appliance.deviceClass", "Enum", { controllable: false, allowedTokens: ["dishwasher"] }),
        cap("appliance.command", "Enum", { allowedTokens: ["start", "stop"] }),
        cap("appliance.mode", "OpenEnum", { allowedTokens: ["eco", "intensive", "glass"] }),
      ]),
    ],
    ["a motion sensor", device("Sensor", [cap("sensor.motionDetected", "Toggle")])],
    ["a presence sensor", device("Sensor", [cap("sensor.presenceDetected", "Toggle")])],
    ["an occupancy sensor", device("Sensor", [cap("sensor.occupancyDetected", "Toggle")])],
    [
      "an exported scene",
      device("Unknown", [], { unmappedProperties: [{ key: "reeve.kind", currentValue: "scene", valueType: "String" } as never] }),
    ],
  ];

  it.each(shapes)("%s is built and meets its device type", async (_name, d) => {
    const endpoints = await expose(d);
    expect(endpoints.length).toBeGreaterThan(0);
    for (const ep of endpoints) {
      expect(ep.env.get(DeviceTypeConformanceService).violationsOf(ep).map((v) => `${v.deviceType} ${v.requirement}: ${v.detail}`)).toEqual([]);
    }
  });

  it("a reported colour reads back as the same chromaticity in XY", async () => {
    const d = device("Light", [ON_OFF, BRIGHTNESS, COLOR_TEMP, COLOR]);
    const [ep] = await expose(d);
    await push(ep!, d, { "light.color": { kind: "Color", color: { red: 255, green: 0, blue: 0, model: 0 } } });

    const cc = (ep!.state as unknown as { colorControl: { currentX: number; currentY: number } }).colorControl;
    const red = rgbToXy(255, 0, 0);
    expect(matterToXy(cc.currentX)).toBeCloseTo(red.x, 3);
    expect(matterToXy(cc.currentY)).toBeCloseTo(red.y, 3);
  });

  it("a light reporting colour-temperature mode reads back its white point in XY", async () => {
    const d = device("Light", [ON_OFF, COLOR_TEMP, COLOR, COLOR_MODE]);
    const [ep] = await expose(d);
    await push(ep!, d, {
      "light.colorTemperature": { kind: "Number", number: 2700 },
      "light.color": { kind: "Color", color: { red: 0, green: 0, blue: 255, model: 0 } },
      "light.colorMode": { kind: "OpenEnum", text: "color_temp" },
    });

    const cc = (ep!.state as unknown as { colorControl: { currentX: number; currentY: number; colorTemperatureMireds: number } })
      .colorControl;
    const [x, y] = miredsToXy(cc.colorTemperatureMireds)!;
    expect(matterToXy(cc.currentX)).toBeCloseTo(x, 3);
    expect(matterToXy(cc.currentY)).toBeCloseTo(y, 3);
  });

  it("an XY command reaches Reeve as an XY colour", async () => {
    const d = device("Light", [ON_OFF, COLOR]);
    const [ep] = await expose(d);
    const target = rgbToXy(0, 255, 0);
    await act(ep!, (a) =>
      a["colorControl"]!["moveToColor"]!({
        colorX: Math.round(target.x * 65535),
        colorY: Math.round(target.y * 65535),
        transitionTime: 0,
        ...WHILE_OFF,
      }),
    );

    const last = publishedColors().at(-1)!;
    expect(last.model).toBe(2);
    expect(last.x).toBeCloseTo(target.x, 3);
    expect(last.y).toBeCloseTo(target.y, 3);
    expect(last.green).toBeGreaterThan(last.red);
    expect(last.green).toBeGreaterThan(last.blue);
  });

  it("a hue command after an XY colour keeps that colour's saturation", async () => {
    const d = device("Light", [ON_OFF, COLOR]);
    const [ep] = await expose(d);
    const red = rgbToXy(255, 0, 0);
    await act(ep!, (a) =>
      a["colorControl"]!["moveToColor"]!({
        colorX: Math.round(red.x * 65535),
        colorY: Math.round(red.y * 65535),
        transitionTime: 0,
        ...WHILE_OFF,
      }),
    );
    sink.published.length = 0;
    await act(ep!, (a) =>
      a["colorControl"]!["moveToHue"]!({ hue: 170, direction: 0, transitionTime: 0, ...WHILE_OFF }),
    );

    const last = publishedColors().at(-1)!;
    expect(last.hue).toBeCloseTo(240, -1);
    expect(last.saturation).toBeGreaterThan(90);
  });

  it("a colour-temperature command on an RGB-only light reaches Reeve as that white point", async () => {
    const d = device("Light", [ON_OFF, COLOR]);
    const [ep] = await expose(d);
    await act(ep!, (a) =>
      a["colorControl"]!["moveToColorTemperature"]!({
        colorTemperatureMireds: 370,
        transitionTime: 0,
        ...WHILE_OFF,
      }),
    );

    const [x, y] = miredsToXy(370)!;
    const last = publishedColors().at(-1)!;
    expect(last.x).toBeCloseTo(x, 3);
    expect(last.y).toBeCloseTo(y, 3);
    expect(sink.published.flatMap((c) => c.request.values).some((v) => v.key === "light.colorTemperature")).toBe(false);
  });

  describe("a vacuum's OperationCompletion event", () => {
    const d = device("Vacuum", [cap("vacuum.activity", "Enum")]);
    let ep: Endpoint;
    const completions: unknown[] = [];

    beforeAll(async () => {
      [ep] = (await expose(d)) as [Endpoint];
      (ep.events as unknown as { rvcOperationalState: { operationCompletion: { on(cb: (p: unknown) => void): void } } })
        .rvcOperationalState.operationCompletion.on((payload) => completions.push(payload));
    });

    beforeEach(() => {
      completions.length = 0;
    });

    const activity = (text: string) => push(ep, d, { "vacuum.activity": { kind: "Enum", text } });

    it("fires once when a run ends by returning to the dock", async () => {
      await activity("cleaning");
      await activity("paused");
      await activity("returning");
      await activity("docked");
      expect(completions).toEqual([{ completionErrorCode: 0 }]);
    });

    it("does not fire when a run stops on an error it can resume from", async () => {
      await activity("cleaning");
      await activity("error");
      await activity("cleaning");
      expect(completions).toEqual([]);
      await activity("idle");
      expect(completions).toHaveLength(1);
    });
  });
});
