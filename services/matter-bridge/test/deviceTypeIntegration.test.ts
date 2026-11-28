import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Endpoint, Environment } from "@matter/main";
import { afterAll, beforeAll, describe, expect, it } from "vitest";

import { MatterServer } from "../src/matter/MatterServer.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { buttonRef, singleRef } from "../src/matter/identifiers.js";
import { loadConfig } from "../src/config.js";
import { vacuumMapper } from "../src/matter/clusters/vacuumMapper.js";
import type { CapabilityAvailability, MatterBridgeExposeDevice } from "../src/protocol/index.js";
import { FakeCommandSink, FakeSceneSink, FakeSnapshotSource, createTestExposureStore,
} from "./fakes.js";

function cap(key: string, kind: CapabilityAvailability["kind"], controllable = true, allowedTokens?: readonly string[]): CapabilityAvailability {
  return { key, kind, controllable, label: key, ...(allowedTokens ? { allowedTokens } : {}), isCritical: false };
}

async function act(endpoint: Endpoint, fn: (agent: Record<string, Record<string, (...a: unknown[]) => Promise<void>>>) => Promise<void>): Promise<void> {
  await endpoint.act((agent) => fn(agent as unknown as Record<string, Record<string, (...a: unknown[]) => Promise<void>>>));
}

let canConstruct = true;
let probeRoot = "";
try {
  probeRoot = mkdtempSync(join(tmpdir(), "mb-pb-probe-"));
} catch {
  canConstruct = false;
}
const maybe = canConstruct ? describe : describe.skip;
if (!canConstruct) {
  // eslint-disable-next-line no-console
  console.warn("[deviceTypeIntegration] SKIPPED: cannot create temp storage dir");
}

maybe("remaining mappers — live construction + Direction B", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;
  let factory: EndpointFactory;
  let sink: FakeCommandSink;
  let sceneSink: FakeSceneSink;
  let snapshots: FakeSnapshotSource;

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-pb-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1", REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-pb",
    });
    server = await MatterServer.create({ config, environment: env });
    sink = new FakeCommandSink();
    sceneSink = new FakeSceneSink();
    snapshots = new FakeSnapshotSource();
    factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: createDefaultMapperRegistry(),
      sink,
      sceneSink,
      snapshotSource: snapshots,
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

  function reset(): void {
    sink.published.length = 0;
    sink.awaited.length = 0;
    sink.nextResponse = { success: true };
    sceneSink.activations.length = 0;
  }

  it("SmokeCoDetector: constructs a Smoke CO Alarm; a state push sets SmokeState/CoState on the live endpoint", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "10110000-2222-3333-4444-555566667777",
      friendlyName: "Smoke+CO",
      deviceType: "SmokeCoDetector",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "SmokeCoDetector",
        capabilities: [cap("smokecodetector.smokeDetected", "Toggle", false), cap("smokecodetector.coDetected", "Toggle", false), cap("smokecodetector.alarmState", "Enum", false), cap("smokecodetector.coPpm", "Number", false)],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;
    const translator = factory.translatorForEndpointId(ep.id)!;
    const proj = createDefaultMapperRegistry().forType("SmokeCoDetector")!.stateToAttributes(
      singleRef(device.logicalDeviceId),
      { "smokecodetector.smokeDetected": { kind: "Toggle", toggle: true }, "smokecodetector.alarmState": { kind: "Enum", text: "critical" }, "smokecodetector.coPpm": { kind: "Number", number: 40 } },
      device.availabilityDescriptor,
    );
    await translator.applyProjection(ep, proj);
    const s = ep.state as unknown as { smokeCoAlarm: { smokeState: number; expressedState: number }; carbonMonoxideConcentrationMeasurement: { measuredValue: number } };
    expect(s.smokeCoAlarm.smokeState).toBe(2);
    expect(s.carbonMonoxideConcentrationMeasurement.measuredValue).toBe(40);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Valve: constructs a Water Valve; Open(targetLevel) publishes valve.isOpen+valve.position and awaits the command", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "12110000-2222-3333-4444-555566667777",
      friendlyName: "Garden Valve",
      deviceType: "Valve",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Valve", capabilities: [cap("valve.isOpen", "Toggle"), cap("valve.position", "Number")] },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["valveConfigurationAndControl"]!["open"]!({ targetLevel: 75 })).catch(() => undefined);
    expect(sink.awaited).toHaveLength(1);
    expect(sink.awaited[0]!.request.values).toEqual([
      { key: "valve.isOpen", kind: "Toggle", boolValue: true },
      { key: "valve.position", kind: "Number", numberValue: 75 },
    ]);

    reset();
    await act(ep, (a) => a["valveConfigurationAndControl"]!["close"]!()).catch(() => undefined);
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "valve.isOpen", kind: "Toggle", boolValue: false }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Siren: constructs an OnOff+LevelControl siren; OnOff is an awaited command on siren.isOn", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "14110000-2222-3333-4444-555566667777",
      friendlyName: "Siren",
      deviceType: "Siren",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Siren", capabilities: [cap("siren.isOn", "Toggle"), cap("siren.volume", "Number")] },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["onOff"]!["on"]!());
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "siren.isOn", kind: "Toggle", boolValue: true }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Humidifier: constructs OnOff+Humidity; a state push sets RelativeHumidity on the live endpoint", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "15110000-2222-3333-4444-555566667777",
      friendlyName: "Humidifier",
      deviceType: "Humidifier",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Humidifier", capabilities: [cap("humidifier.isOn", "Toggle"), cap("humidifier.currentHumidity", "Number", false)] },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["onOff"]!["on"]!());
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "humidifier.isOn", kind: "Toggle", boolValue: true }]);

    const translator = factory.translatorForEndpointId(ep.id)!;
    const proj = createDefaultMapperRegistry().forType("Humidifier")!.stateToAttributes(singleRef(device.logicalDeviceId), { "humidifier.currentHumidity": { kind: "Number", number: 55 } }, device.availabilityDescriptor);
    await translator.applyProjection(ep, proj);
    expect((ep.state as unknown as { relativeHumidityMeasurement: { measuredValue: number } }).relativeHumidityMeasurement.measuredValue).toBe(5500);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("WaterHeater: constructs a native Water Heater `0x050F`; a setpoint write publishes waterheater.targetTemperature", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "16110000-2222-3333-4444-555566667777",
      friendlyName: "Boiler",
      deviceType: "WaterHeater",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "WaterHeater",
        capabilities: [cap("waterheater.isOn", "Toggle"), cap("waterheater.currentTemperature", "Number", false), cap("waterheater.targetTemperature", "Number"), cap("waterheater.mode", "OpenEnum", true, ["eco", "boost"])],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await (ep as unknown as { set(v: unknown): Promise<void> }).set({ thermostat: { occupiedHeatingSetpoint: 6000 } });
    const cmd = sink.published.find((c) => c.request.values.some((v) => v.key === "waterheater.targetTemperature"));
    expect(cmd).toBeDefined();
    expect(cmd!.request.values[0]!.numberValue).toBe(60);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Vacuum: constructs an RVC; an RvcRunMode change to Cleaning publishes vacuum.command=start", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "17110000-2222-3333-4444-555566667777",
      friendlyName: "Robovac",
      deviceType: "Vacuum",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Vacuum",
        capabilities: [cap("vacuum.activity", "Enum", false), cap("vacuum.command", "Enum", true, ["start", "pause", "stop", "return_to_base"]), cap("vacuum.fanSpeed", "OpenEnum", true, ["quiet", "turbo"])],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["rvcRunMode"]!["changeToMode"]!({ newMode: 1 }));
    expect(sink.published.some((c) => c.request.values.some((v) => v.key === "vacuum.command" && v.tokenValue === "start"))).toBe(true);

    reset();
    await act(ep, (a) => a["rvcOperationalState"]!["pause"]!());
    expect(sink.published.some((c) => c.request.values.some((v) => v.key === "vacuum.command" && v.tokenValue === "pause"))).toBe(true);

    reset();
    await act(ep, (a) => a["rvcCleanMode"]!["changeToMode"]!({ newMode: 1 }));
    expect(sink.published.some((c) => c.request.values.some((v) => v.key === "vacuum.fanSpeed" && v.textValue === "turbo"))).toBe(true);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Vacuum: a stored clean mode that is no longer supported comes up as the first mode, not a failed build", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "17110000-2222-3333-4444-5555aaaa0001",
      friendlyName: "Robovac",
      deviceType: "Vacuum",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Vacuum",
        capabilities: [{
          ...cap("vacuum.fanSpeed", "OpenEnum", true, ["quiet", "turbo"]),
          options: [{ token: "quiet", sourceId: "1" }, { token: "turbo", sourceId: "2" }],
        }],
      },
    };
    const plan = vacuumMapper.matterEndpoints(device)[0]!;
    const defaults = plan.defaults as Record<string, Record<string, unknown>>;
    const endpoint = new Endpoint(plan.type as never, {
      id: "vacuum-stored-clean-mode",
      ...defaults,
      rvcCleanMode: { ...defaults["rvcCleanMode"], currentMode: 0 },
      bridgedDeviceBasicInformation: { nodeLabel: "Robovac", uniqueId: "vacuum-stored-clean-mode", reachable: true },
    } as never);
    try {
      await (server.aggregator as Endpoint & { add(e: Endpoint): Promise<void> }).add(endpoint);
      expect((endpoint.state as unknown as { rvcCleanMode: { currentMode: number } }).rvcCleanMode.currentMode).toBe(1);
    } finally {
      await endpoint.close().catch(() => undefined);
    }
  });

  it("Vacuum: constructs a ServiceArea from the room tokens, and SelectAreas publishes the room NAMES back", async () => {
    const rooms = ["Łazienka", "Sypialnia", "Korytarz"];
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "17110000-2222-3333-4444-5555eeeeffff",
      friendlyName: "Robovac",
      deviceType: "Vacuum",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Vacuum",
        capabilities: [
          cap("vacuum.command", "Enum", true, ["start", "stop"]),
          cap("vacuum.selectedAreas", "TokenSet", true, rooms),
          cap("vacuum.currentArea", "OpenEnum", false, rooms),
        ],
      },
      canonicalState: { "vacuum.currentArea": { kind: "OpenEnum", text: "Sypialnia" } },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    const state = (ep.state as unknown as {
      serviceArea: { supportedAreas: Array<{ areaId: number; areaInfo: { locationInfo: { locationName: string } | null } }>; currentArea: number | null };
    }).serviceArea;
    expect(state.supportedAreas.map((a) => a.areaInfo.locationInfo?.locationName)).toEqual(rooms);
    expect((ep.state as unknown as { serviceArea: { featureMap: { maps: boolean } } }).serviceArea.featureMap.maps).toBe(false);
    const sypialnia = state.supportedAreas.find((a) => a.areaInfo.locationInfo?.locationName === "Sypialnia")!.areaId;
    expect(state.currentArea).toBe(sypialnia);

    const translator = factory.translatorForEndpointId(ep.id)!;
    const proj = createDefaultMapperRegistry().forType("Vacuum")!.stateToAttributes(
      singleRef(device.logicalDeviceId),
      { "vacuum.selectedAreas": { kind: "TokenSet", tokens: ["Łazienka", "Strych"] } },
      device.availabilityDescriptor,
    );
    await translator.applyProjection(ep, proj);
    const lazienka = state.supportedAreas.find((a) => a.areaInfo.locationInfo?.locationName === "Łazienka")!.areaId;
    expect((ep.state as unknown as { serviceArea: { selectedAreas: number[] } }).serviceArea.selectedAreas).toEqual([lazienka]);

    reset();
    const korytarz = state.supportedAreas.find((a) => a.areaInfo.locationInfo?.locationName === "Korytarz")!.areaId;
    await act(ep, (a) => a["serviceArea"]!["selectAreas"]!({ newAreas: [korytarz, sypialnia] }));
    const published = sink.published.find((c) => c.request.values.some((v) => v.key === "vacuum.selectedAreas"));
    expect(published!.request.values[0]!.tokensValue).toEqual(["Korytarz", "Sypialnia"]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Vacuum: area labels construct live, show as the area names, and SelectAreas still commands back by token", async () => {
    const rooms = ["Kuchnia", "Salon", "Hol"];
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "17110000-2222-3333-4444-5555aaaa1abe",
      friendlyName: "Robovac",
      deviceType: "Vacuum",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Vacuum",
        capabilities: [
          cap("vacuum.command", "Enum", true, ["start", "stop"]),
          cap("vacuum.selectedAreas", "TokenSet", true, rooms),
        ],
      },
      areaLabels: { Kuchnia: "Kitchen", Salon: "ł".repeat(65), Hol: "Salon" },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    const areas = (ep.state as unknown as {
      serviceArea: { supportedAreas: Array<{ areaId: number; areaInfo: { locationInfo: { locationName: string } | null } }> };
    }).serviceArea.supportedAreas;
    expect(areas.map((a) => a.areaInfo.locationInfo?.locationName)).toEqual(["Kitchen", "Salon", "Hol"]);

    reset();
    await act(ep, (a) => a["serviceArea"]!["selectAreas"]!({ newAreas: [areas[0]!.areaId] }));
    const published = sink.published.find((c) => c.request.values.some((v) => v.key === "vacuum.selectedAreas"));
    expect(published!.request.values[0]!.tokensValue).toEqual(["Kuchnia"]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Vacuum: vendor AreaIds and non-contiguous vendor mode numbers construct live and command back by name", async () => {
    const rooms = ["Kuchnia", "Salon"];
    const roomOptions = [{ token: "Kuchnia", sourceId: "3" }, { token: "Salon", sourceId: "11" }];
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "17110000-2222-3333-4444-5555abcdabcd",
      friendlyName: "Robovac",
      deviceType: "Vacuum",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Vacuum",
        capabilities: [
          cap("vacuum.command", "Enum", true, ["start", "stop"]),
          { ...cap("vacuum.fanSpeed", "OpenEnum", true, ["Vacuum", "Mop"]), options: [{ token: "Vacuum", sourceId: "1", semantics: ["vacuum"] }, { token: "Mop", sourceId: "7", semantics: ["mop", "quiet"] }] },
          { ...cap("vacuum.selectedAreas", "TokenSet", true, rooms), options: roomOptions },
          { ...cap("vacuum.currentArea", "OpenEnum", false, rooms), options: roomOptions },
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    const state = ep.state as unknown as {
      serviceArea: { supportedAreas: Array<{ areaId: number }> };
      rvcCleanMode: { supportedModes: Array<{ mode: number }>; currentMode: number };
    };
    expect(state.serviceArea.supportedAreas.map((a) => a.areaId)).toEqual([3, 11]);
    expect(state.rvcCleanMode.supportedModes.map((m) => m.mode)).toEqual([1, 7]);
    expect(state.rvcCleanMode.currentMode).toBe(1);

    reset();
    await act(ep, (a) => a["rvcCleanMode"]!["changeToMode"]!({ newMode: 7 }));
    expect(sink.published.some((c) => c.request.values.some((v) => v.key === "vacuum.fanSpeed" && v.textValue === "Mop"))).toBe(true);

    reset();
    await act(ep, (a) => a["serviceArea"]!["selectAreas"]!({ newAreas: [11] }));
    const published = sink.published.find((c) => c.request.values.some((v) => v.key === "vacuum.selectedAreas"));
    expect(published!.request.values[0]!.tokensValue).toEqual(["Salon"]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("a device whose mapper yields no endpoint is counted, and stops being counted once it is unexposed", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "17110000-2222-3333-4444-5555aaaabbbb",
      friendlyName: "Hub",
      deviceType: "Coordinator",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Coordinator", capabilities: [] },
    };
    const before = factory.devicesWithoutEndpointsCount;

    expect(await factory.exposeDevice(device)).toHaveLength(0);
    expect(factory.devicesWithoutEndpointsCount).toBe(before + 1);

    await factory.unexposeDevice(device.logicalDeviceId);
    expect(factory.devicesWithoutEndpointsCount).toBe(before);
  });

  it("a device that DOES build is never counted as endpoint-less", async () => {
    const before = factory.devicesWithoutEndpointsCount;
    const { device } = await exposeLocatableVacuum("17110000-2222-3333-4444-5555ccccdddd");
    expect(factory.devicesWithoutEndpointsCount).toBe(before);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  async function exposeLocatableVacuum(logicalDeviceId: string): Promise<{ ep: Endpoint; device: MatterBridgeExposeDevice }> {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId,
      friendlyName: "Robovac",
      deviceType: "Vacuum",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Vacuum",
        capabilities: [cap("vacuum.command", "Enum", true, ["start", "pause", "stop", "return_to_base", "locate"])],
      },
    };
    const built = await factory.exposeDevice(device);
    return { ep: built[0]!.endpoint as Endpoint, device };
  }

  it("Vacuum: Identify publishes vacuum.command=locate", async () => {
    const { ep, device } = await exposeLocatableVacuum("17110000-2222-3333-4444-555566668888");
    reset();
    await act(ep, (a) => a["identify"]!["identify"]!({ identifyTime: 10 }));
    expect(sink.published.some((c) => c.request.values.some((v) => v.key === "vacuum.command" && v.tokenValue === "locate"))).toBe(true);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Vacuum: Identify with identifyTime 0 — STOP identifying — publishes nothing", async () => {
    const { ep, device } = await exposeLocatableVacuum("17110000-2222-3333-4444-555566669999");
    reset();
    await act(ep, (a) => a["identify"]!["identify"]!({ identifyTime: 0 }));
    expect(sink.published).toHaveLength(0);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("MediaPlayer: constructs a Casting Video Player; Play publishes mediaplayer.command=play; mute OnOff is an awaited command", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "18110000-2222-3333-4444-555566667777",
      friendlyName: "Speaker",
      deviceType: "MediaPlayer",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "MediaPlayer",
        capabilities: [cap("mediaplayer.volume", "Number"), cap("mediaplayer.isMuted", "Toggle"), cap("mediaplayer.command", "Enum", true, ["play", "pause", "stop", "next", "previous"]), cap("mediaplayer.state", "Enum", false)],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["mediaPlayback"]!["play"]!());
    expect(sink.published.some((c) => c.request.values.some((v) => v.key === "mediaplayer.command" && v.tokenValue === "play"))).toBe(true);

    reset();
    await act(ep, (a) => a["onOff"]!["off"]!());
    expect(sink.awaited.some((c) => c.request.values.some((v) => v.key === "mediaplayer.isMuted" && v.boolValue === true))).toBe(true);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("AlarmControlPanel: constructs ModeSelect+BooleanState; ChangeToMode publishes alarmcontrolpanel.state target", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "19110000-2222-3333-4444-555566667777",
      friendlyName: "Alarm Panel",
      deviceType: "AlarmControlPanel",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "AlarmControlPanel",
        capabilities: [cap("alarmcontrolpanel.state", "Enum", true, ["disarmed", "armed_home", "armed_away", "triggered"])],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["modeSelect"]!["changeToMode"]!({ newMode: 2 }));
    expect(sink.published).toHaveLength(1);
    expect(sink.published[0]!.request.values).toEqual([{ key: "alarmcontrolpanel.state", kind: "Enum", tokenValue: "armed_away" }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("SceneController: a 3-button remote constructs 3 Generic Switch endpoints (-b{n} fan-out)", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "16210000-2222-3333-4444-555566667777",
      friendlyName: "Remote",
      deviceType: "SceneController",
      availability: "Online",
      availabilityDescriptor: { deviceType: "SceneController", capabilities: [] },
      unmappedProperties: [{ key: "buttonCount", valueType: "Number", currentValue: "3", writable: false }],
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(3);
    expect(factory.endpointFor(buttonRef(device.logicalDeviceId, 0))).toBeDefined();
    expect(factory.endpointFor(buttonRef(device.logicalDeviceId, 2))).toBeDefined();

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Reeve Scene: a scene pseudo-device constructs an activator; On() publishes MatterBridgeSceneActivate", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "5cene000-2222-3333-4444-555566667777",
      friendlyName: "Movie Night",
      deviceType: "Unknown",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Unknown", capabilities: [] },
      unmappedProperties: [
        { key: "reeve.kind", valueType: "String", currentValue: "scene", writable: false },
        { key: "reeve.sceneId", valueType: "String", currentValue: "movie-night-scene", writable: false },
      ],
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["onOff"]!["on"]!());
    expect(sceneSink.activations).toEqual([{ sceneId: "movie-night-scene", fabricIndex: 1 }]);
    expect((ep.state as unknown as { onOff: { onOff: boolean } }).onOff.onOff).toBe(false);

    sceneSink.activations.length = 0;
    await act(ep, (a) => a["onOff"]!["off"]!());
    expect(sceneSink.activations).toEqual([]);
    expect((ep.state as unknown as { onOff: { onOff: boolean } }).onOff.onOff).toBe(false);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Unknown (raw): a raw-bearing Unknown device constructs a raw-only Bridged Node seeding the raw entries", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "12340000-2222-3333-4444-555566667777",
      friendlyName: "Mystery",
      deviceType: "Unknown",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Unknown", capabilities: [] },
      unmappedProperties: [{ key: "vendorBlob", valueType: "String", currentValue: "xyz", writable: false }],
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;
    const entries = (ep.state as unknown as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "vendorBlob", value: "xyz" });

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Coordinator: a coordinator with NO diagnostic keys yields no endpoints (excluded from default set)", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "c0010000-2222-3333-4444-555566667777",
      friendlyName: "Hub",
      deviceType: "Coordinator",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Coordinator", capabilities: [] },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(0);
  });

  it("Camera: composes a snapshot-camera carrying CameraAvStreamManagement, and CaptureSnapshot answers with JPEG bytes", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "ca110000-2222-3333-4444-555566667777",
      friendlyName: "Front Door",
      deviceType: "Camera",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Camera",
        capabilities: [cap("camera.streamState", "Enum", false, ["idle", "streaming", "unavailable"])],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    expect((ep.state as unknown as Record<string, unknown>)["cameraAvStreamManagement"]).toBeDefined();

    const response = await ep.act((agent) =>
      (agent as unknown as Record<string, Record<string, (a: unknown) => Promise<unknown>>>)
        ["cameraAvStreamManagement"]!["captureSnapshot"]!({ snapshotStreamId: 0, requestedResolution: { width: 640, height: 360 } }),
    ) as { data?: Uint8Array; imageCodec?: number };

    expect(response.data).toBeInstanceOf(Uint8Array);
    expect(response.data!.length).toBeGreaterThan(0);
    expect([response.data![0], response.data![1]]).toEqual([0xff, 0xd8]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });
});
