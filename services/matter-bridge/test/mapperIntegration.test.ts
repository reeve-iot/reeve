import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Endpoint, Environment } from "@matter/main";
import { DescriptorServer } from "@matter/main/behaviors/descriptor";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { BasicInformationServer } from "@matter/main/behaviors/basic-information";
import { afterAll, beforeAll, describe, expect, it, vi } from "vitest";

import { MatterServer } from "../src/matter/MatterServer.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { channelRef, singleRef } from "../src/matter/identifiers.js";
import { loadConfig } from "../src/config.js";
import type { CapabilityAvailability, MatterBridgeExposeDevice } from "../src/protocol/index.js";
import { FakeCommandSink } from "./fakes.js";
import { ExposureStore, InMemoryExposurePersistence } from "../src/bridge/ExposureStore.js";

function cap(key: string, kind: CapabilityAvailability["kind"], controllable = true): CapabilityAvailability {
  return { key, kind, controllable, label: key, isCritical: false };
}

async function act(endpoint: Endpoint, fn: (agent: Record<string, Record<string, (...a: unknown[]) => Promise<void>>>) => Promise<void>): Promise<void> {
  await endpoint.act((agent) => fn(agent as unknown as Record<string, Record<string, (...a: unknown[]) => Promise<void>>>));
}

let canConstruct = true;
let probeRoot = "";
try {
  probeRoot = mkdtempSync(join(tmpdir(), "mb-map-probe-"));
} catch {
  canConstruct = false;
}
const maybe = canConstruct ? describe : describe.skip;
if (!canConstruct) {
  // eslint-disable-next-line no-console
  console.warn("[mapperIntegration] SKIPPED: cannot create temp storage dir");
}

maybe("mappers — live construction + Direction B", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;
  let factory: EndpointFactory;
  let sink: FakeCommandSink;
  let exposureStore: ExposureStore;

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-map-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1", REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-map",
    });
    server = await MatterServer.create({ config, environment: env });
    sink = new FakeCommandSink();
    exposureStore = new ExposureStore(new InMemoryExposurePersistence());
    await exposureStore.load();
    factory = new EndpointFactory({
      aggregator: server.aggregator,
      exposureStore,
      registry: createDefaultMapperRegistry(),
      sink,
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
  }

  function version(state: { configurationVersion?: number }): number {
    return state.configurationVersion ?? 0;
  }

  async function configValues(endpoint: Endpoint): Promise<{ bridged: number; root: number }> {
    const bridged = endpoint.stateOf(BridgedDeviceBasicInformationServer) as { configurationVersion?: number };
    const root = (server.server as unknown as Endpoint).stateOf(BasicInformationServer) as { configurationVersion?: number };
    return { bridged: version(bridged), root: version(root) };
  }

  function rootVersion(): number {
    const root = (server.server as unknown as Endpoint).stateOf(BasicInformationServer) as { configurationVersion?: number };
    return version(root);
  }

  function singleSwitch(id: string, onOffKind?: "light" | "plug" | "switch"): MatterBridgeExposeDevice {
    return {
      logicalDeviceId: id, friendlyName: "Versioned", deviceType: "Switch", availability: "Online",
      ...(onOffKind ? { onOffKind } : {}),
      availabilityDescriptor: { deviceType: "Switch", capabilities: [capChannels("switch", [{ index: 0, label: "A" }])] },
    };
  }

  it("starts each bridged node with ConfigurationVersion enabled", async () => {
    const device = singleSwitch("e3010000-2222-3333-4444-555566667777");
    const [{ endpoint }] = await factory.exposeDevice(device);
    expect((await configValues(endpoint)).bridged).toBeGreaterThan(0);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("increases bridged and root ConfigurationVersion when a retained endpoint changes type list", async () => {
    const device = singleSwitch("e3020000-2222-3333-4444-555566667777");
    let [{ endpoint }] = await factory.exposeDevice(device);
    const before = await configValues(endpoint);
    await factory.unexposeDevice(device.logicalDeviceId, true);
    [{ endpoint }] = await factory.exposeDevice(singleSwitch(device.logicalDeviceId, "plug"));
    const after = await configValues(endpoint);
    expect(after.bridged).toBeGreaterThan(before.bridged);
    expect(after.root).toBeGreaterThan(before.root);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("does not increase ConfigurationVersion when a retained endpoint keeps its type list", async () => {
    const device = singleSwitch("e3030000-2222-3333-4444-555566667777");
    let [{ endpoint }] = await factory.exposeDevice(device);
    const before = await configValues(endpoint);
    await factory.unexposeDevice(device.logicalDeviceId, true);
    [{ endpoint }] = await factory.exposeDevice(device);
    expect(await configValues(endpoint)).toEqual(before);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("bumps ConfigurationVersion when only a device-type revision changes", async () => {
    const device = singleSwitch("e3070000-2222-3333-4444-555566667777");
    const endpointId = "dev-e3070000222233334444555566667777-ch0";
    await exposureStore.recordDeviceTypeList(endpointId, [
      { deviceType: 0x0100, revision: 2 },
      { deviceType: 0x0013, revision: 3 },
    ]);
    const rootBefore = rootVersion();
    const [{ endpoint }] = await factory.exposeDevice(device);
    expect((endpoint.stateOf(BridgedDeviceBasicInformationServer) as { configurationVersion: number }).configurationVersion).toBe(2);
    expect(rootVersion()).toBe(rootBefore + 1);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("builds every gang when a ConfigurationVersion bump throws", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "e3080000-2222-3333-4444-555566667777", friendlyName: "Two gangs", deviceType: "Switch", availability: "Online",
      availabilityDescriptor: { deviceType: "Switch", capabilities: [capChannels("switch", [{ index: 0, label: "A" }, { index: 1, label: "B" }])] },
    };
    const firstEndpointId = "dev-e3080000222233334444555566667777-ch0";
    await exposureStore.recordDeviceTypeList(firstEndpointId, [
      { deviceType: 0x010a, revision: 4 },
      { deviceType: 0x0013, revision: 3 },
    ]);
    const aggregator = server.aggregator as unknown as { add(endpoint: Endpoint): Promise<void> };
    const originalAdd = aggregator.add.bind(aggregator);
    const addSpy = vi.spyOn(aggregator, "add").mockImplementation(async (endpoint) => {
      await originalAdd(endpoint);
      if (endpoint.id === firstEndpointId) {
        vi.spyOn(endpoint, "act").mockRejectedValue(new Error("configuration bump unavailable"));
      }
    });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      const built = await factory.exposeDevice(device);
      expect(built).toHaveLength(2);
      expect(factory.endpointFor(channelRef(device.logicalDeviceId, 0))).toBeDefined();
      expect(factory.endpointFor(channelRef(device.logicalDeviceId, 1))).toBeDefined();
      expect(warn).toHaveBeenCalledWith("[matter-bridge] bridge.configuration_version_bump_failed", expect.objectContaining({ endpointId: firstEndpointId }));
      await factory.unexposeDevice(device.logicalDeviceId);
    } finally {
      addSpy.mockRestore();
      warn.mockRestore();
      vi.restoreAllMocks();
    }
  });

  it("bumps versions for a changed persisted list during the pre-start boot rebuild", async () => {
    const device = singleSwitch("e3040000-2222-3333-4444-555566667777");
    const endpointId = "dev-e3040000222233334444555566667777-ch0";
    await exposureStore.recordDeviceTypeList(endpointId, [{ deviceType: 0x010a, revision: 4 }, { deviceType: 0x0013, revision: 1 }]);
    const rootBefore = rootVersion();
    const [{ endpoint }] = await factory.exposeDevice(device);
    const values = await configValues(endpoint);
    expect(values.bridged).toBeGreaterThan(1);
    expect(values.root).toBe(rootBefore + 1);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("records a first boot list without increasing versions or throwing", async () => {
    const device = singleSwitch("e3050000-2222-3333-4444-555566667777");
    const [{ endpoint }] = await factory.exposeDevice(device);
    expect((await configValues(endpoint)).bridged).toBe(1);
    expect(exposureStore.deviceTypeList("dev-e3050000222233334444555566667777-ch0")).toBeDefined();
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("drops the prior list when endpoint storage is erased before re-exposure", async () => {
    const device = singleSwitch("e3060000-2222-3333-4444-555566667777");
    const [{ endpoint }] = await factory.exposeDevice(device);
    await factory.unexposeDevice(device.logicalDeviceId);
    expect(exposureStore.deviceTypeList(endpoint.id)).toBeUndefined();
    const [{ endpoint: fresh }] = await factory.exposeDevice(singleSwitch(device.logicalDeviceId, "plug"));
    expect((await configValues(fresh)).bridged).toBe(1);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("a Switch without an override builds the ordered mounted-control, plug, BridgedNode list on every gang", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "e1110000-2222-3333-4444-555566667777", friendlyName: "Wall", deviceType: "Switch", availability: "Online",
      availabilityDescriptor: { deviceType: "Switch", capabilities: [capChannels("switch", [{ index: 0, label: "A" }, { index: 1, label: "B" }])] },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(2);
    for (const { endpoint } of built) {
      const { deviceTypeList } = endpoint.stateOf(DescriptorServer) as { deviceTypeList: readonly { deviceType: number; revision: number }[] };
      expect(deviceTypeList.map(({ deviceType, revision }) => ({ deviceType, revision }))).toEqual([
        { deviceType: 0x010f, revision: 2 },
        { deviceType: 0x010a, revision: 4 },
        { deviceType: 0x0013, revision: 3 },
      ]);
      expect(deviceTypeList.some((entry) => entry.deviceType === 0x0100)).toBe(false);
    }
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("a Switch with an explicit light override builds the On/Off Light, BridgedNode list", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "e1120000-2222-3333-4444-555566667777", friendlyName: "Wall", deviceType: "Switch", availability: "Online", onOffKind: "light",
      availabilityDescriptor: { deviceType: "Switch", capabilities: [capChannels("switch", [{ index: 0, label: "A" }])] },
    };
    const [{ endpoint }] = await factory.exposeDevice(device);
    const { deviceTypeList } = endpoint.stateOf(DescriptorServer) as { deviceTypeList: readonly { deviceType: number }[] };
    expect(deviceTypeList.map((entry) => entry.deviceType)).toEqual([0x0100, 0x0013]);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("switch override builds the ordered mounted-control, plug, BridgedNode list on every Outlet gang", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "e2220000-2222-3333-4444-555566667777", friendlyName: "Outlets", deviceType: "Outlet", availability: "Online", onOffKind: "switch",
      availabilityDescriptor: { deviceType: "Outlet", capabilities: [capChannels("outlet", [{ index: 0, label: "A" }, { index: 1, label: "B" }])] },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(2);
    for (const { endpoint } of built) {
      const { deviceTypeList } = endpoint.stateOf(DescriptorServer) as { deviceTypeList: readonly { deviceType: number; revision: number }[] };
      expect(deviceTypeList.map(({ deviceType, revision }) => ({ deviceType, revision }))).toEqual([
        { deviceType: 0x010f, revision: 2 },
        { deviceType: 0x010a, revision: 4 },
        { deviceType: 0x0013, revision: 3 },
      ]);
      expect(deviceTypeList.some((entry) => entry.deviceType === 0x0100)).toBe(false);
    }
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Switch: a 3-gang switch constructs 3 endpoints; a command on ch1 publishes switch.channels[1].isOn", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "aa110000-2222-3333-4444-555566667777",
      friendlyName: "Triple Switch",
      deviceType: "Switch",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Switch",
        capabilities: [
          { ...cap("switch.channels", "Channel"), channels: [
            { number: 0, label: "Left", controllable: true },
            { number: 1, label: "Middle", controllable: true },
            { number: 2, label: "Right", controllable: true },
          ] },
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(3);

    reset();
    const ch1 = factory.endpointFor(channelRef(device.logicalDeviceId, 1))!;
    await act(ch1, (a) => a["onOff"]!["on"]!());
    expect(sink.awaited).toHaveLength(1);
    expect(sink.awaited[0]!.request.values).toEqual([
      { key: "switch.channels[1].isOn", kind: "Toggle", boolValue: true },
    ]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  function capChannels(root: "switch" | "outlet", labels: readonly { index: number; label: string }[]): CapabilityAvailability {
    return { key: `${root}.channels`, kind: "Channel", controllable: true, label: "Channels", channels: labels.map(({ index, label }) => ({ number: index, label, controllable: true })), isCritical: false };
  }

  it("Outlet: the aggregate outlet.channels descriptor fans out per declaration and each gang COMMANDS", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "a3deaf28-4248-48ab-9729-780b16e5d03c",
      friendlyName: "Gniazdko Balkon",
      deviceType: "Outlet",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Outlet",
        capabilities: [
          capChannels("outlet", [
            { index: 1, label: "Lampki balkon" },
            { index: 2, label: "Choinka" },
          ]),
          cap("outlet.power.power", "Number", false),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(2);

    reset();
    const ch2 = factory.endpointFor(channelRef(device.logicalDeviceId, 2))!;
    await act(ch2, (a) => a["onOff"]!["on"]!());
    expect(sink.awaited).toHaveLength(1);
    expect(sink.awaited[0]!.request.values).toEqual([
      { key: "outlet.channels[2].isOn", kind: "Toggle", boolValue: true },
    ]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Switch: a single 1-based gang from the aggregate switch.channels descriptor COMMANDS", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "021b85ca-5dcd-4fd5-9a04-372a9b91cdc6",
      friendlyName: "Światło Korytarz",
      deviceType: "Switch",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Switch",
        capabilities: [{ ...cap("switch.channels", "Channel"), channelLabels: [{ index: 1, label: "State" }] }],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);

    reset();
    const ch1 = factory.endpointFor(channelRef(device.logicalDeviceId, 1))!;
    await act(ch1, (a) => a["onOff"]!["off"]!());
    expect(sink.awaited).toHaveLength(1);
    expect(sink.awaited[0]!.request.values).toEqual([
      { key: "switch.channels[1].isOn", kind: "Toggle", boolValue: false },
    ]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Switch: aggregate switch.channels accepts and publishes a writable gang", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "0c100000-2222-3333-4444-555566667777",
      friendlyName: "Writable sibling",
      deviceType: "Switch",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Switch",
        capabilities: [{ key: "switch.channels", kind: "Channel", controllable: true, label: "Channels", isCritical: false,
          channels: [
            { number: 1, sourceId: "a", label: "Writable", controllable: true },
            { number: 2, sourceId: "b", label: "Read only", controllable: false },
          ] }],
      },
    };
    await factory.exposeDevice(device);
    reset();
    const ch1 = factory.endpointFor(channelRef(device.logicalDeviceId, 1))!;
    await act(ch1, (a) => a["onOff"]!["on"]!());
    expect(sink.awaited).toHaveLength(1);
    expect(sink.awaited[0]!.request.values).toEqual([
      { key: "switch.channels[1].isOn", kind: "Toggle", boolValue: true },
    ]);
    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Switch: a NON-controllable aggregate switch.channels still rejects the gang command", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "0c110000-2222-3333-4444-555566667777",
      friendlyName: "Read-only gang",
      deviceType: "Switch",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Switch",
        capabilities: [
          { key: "switch.channels", kind: "Channel", controllable: false, label: "Channels", channels: [{ number: 1, label: "State", controllable: true }], isCritical: false },
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);

    reset();
    const ch1 = factory.endpointFor(channelRef(device.logicalDeviceId, 1))!;
    await expect(act(ch1, (a) => a["onOff"]!["on"]!())).rejects.toThrow(/not controllable/);
    await expect(act(ch1, (a) => a["onOff"]!["onWithTimedOff"]!({
      onOffControl: { acceptOnlyWhenOn: false }, onTime: 30, offWaitTime: 0,
    }))).rejects.toThrow(/not controllable/);
    expect(sink.awaited).toHaveLength(0);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Switch: a read-only declared gang rejects a command under a controllable aggregate", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "0c120000-2222-3333-4444-555566667777",
      friendlyName: "Mixed gangs",
      deviceType: "Switch",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Switch",
        capabilities: [{ key: "switch.channels", kind: "Channel", controllable: true, label: "Channels", isCritical: false,
          channels: [
            { number: 2, sourceId: "a", label: "Writable", controllable: true },
            { number: 9, sourceId: "b", label: "Read only", controllable: false },
          ] }],
      },
    };
    const built = await factory.exposeDevice(device);
    const ch9 = factory.endpointFor(channelRef(device.logicalDeviceId, 9))!;
    await expect(act(ch9, (a) => a["onOff"]!["on"]!())).rejects.toThrow(/not controllable/);
    expect(sink.awaited).toHaveLength(0);
    await factory.unexposeDevice(device.logicalDeviceId);
    expect(built).toHaveLength(2);
  });

  it("Switch: powerOnBehavior writes StartUpOnOff on the live endpoint (OnOff Lighting feature enabled)", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "ad110000-2222-3333-4444-555566667777",
      friendlyName: "Switch w/ power-on",
      deviceType: "Switch",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Switch",
        capabilities: [cap("switch.channels[0].isOn", "Toggle"), cap("switch.powerOnBehavior", "Enum")],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;
    const translator = factory.translatorForEndpointId(ep.id)!;
    const proj = createDefaultMapperRegistry()
      .forType("Switch")!
      .stateToAttributes(channelRef(device.logicalDeviceId, 0), { "switch.powerOnBehavior": { kind: "Enum", text: "turn_on" } }, device.availabilityDescriptor);
    await translator.applyProjection(ep, proj);
    expect((ep.state as unknown as { onOff: { startUpOnOff: number | null } }).onOff.startUpOnOff).toBe(1);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Cover: constructs a Window Covering; goToLiftPercentage publishes cover.position (inverted) and awaits the command", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "bb110000-2222-3333-4444-555566667777",
      friendlyName: "Blind",
      deviceType: "Cover",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Cover", capabilities: [cap("cover.position", "Number"), cap("cover.state", "Enum")] },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);

    reset();
    const ep = built[0]!.endpoint as Endpoint;
    await act(ep, (a) => a["windowCovering"]!["goToLiftPercentage"]!({ liftPercent100thsValue: 7000 }));
    expect(sink.awaited).toHaveLength(1);
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "cover.position", kind: "Number", numberValue: 30 }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Lock: constructs a Door Lock; LockDoor publishes lock.lockState=locked and awaits; a REJECT rolls back", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "cc110000-2222-3333-4444-555566667777",
      friendlyName: "Door",
      deviceType: "Lock",
      availability: "Online",
      availabilityDescriptor: { deviceType: "Lock", capabilities: [cap("lock.lockState", "Enum")] },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["doorLock"]!["lockDoor"]!({})).catch(() => undefined);
    expect(sink.awaited).toHaveLength(1);
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "lock.lockState", kind: "Enum", tokenValue: "locked" }]);

    reset();
    sink.nextResponse = { success: false, status: "Rejected" };
    await expect(act(ep, (a) => a["doorLock"]!["unlockDoor"]!({}))).rejects.toBeTruthy();
    expect(sink.awaited).toHaveLength(1);
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "lock.lockState", kind: "Enum", tokenValue: "unlocked" }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Lock: a lock that cannot unlatch omits Unbolting and UnlockDoor is a plain unlock", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "cc120000-2222-3333-4444-555566667777",
      friendlyName: "Door",
      deviceType: "Lock",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Lock",
        capabilities: [{ ...cap("lock.lockState", "Enum"), allowedTokens: ["locked", "unlocked", "jammed"] }],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;
    const features = (ep.state as unknown as { doorLock: { featureMap: Record<string, boolean> } }).doorLock.featureMap;
    expect(features.unbolting).toBe(false);

    reset();
    await act(ep, (a) => a["doorLock"]!["unlockDoor"]!({})).catch(() => undefined);
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "lock.lockState", kind: "Enum", tokenValue: "unlocked" }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Lock: a lock that can unlatch composes Unbolting; UnlockDoor pulls the latch and UnboltDoor only unlocks", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "cc130000-2222-3333-4444-555566667777",
      friendlyName: "Door",
      deviceType: "Lock",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Lock",
        capabilities: [
          { ...cap("lock.lockState", "Enum"), allowedTokens: ["locked", "unlocked", "unlatched"] },
          cap("lock.doorState", "Enum", false),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;
    const features = (ep.state as unknown as { doorLock: { featureMap: Record<string, boolean> } }).doorLock.featureMap;
    expect(features).toMatchObject({ unbolting: true, doorPositionSensor: true });

    reset();
    await act(ep, (a) => a["doorLock"]!["unlockDoor"]!({})).catch(() => undefined);
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "lock.lockState", kind: "Enum", tokenValue: "unlatched" }]);

    reset();
    await act(ep, (a) => a["doorLock"]!["unboltDoor"]!({})).catch(() => undefined);
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "lock.lockState", kind: "Enum", tokenValue: "unlocked" }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Fan: constructs a Fan; OnOff is an awaited command, a percentSetting write publishes fan.percent (optimistic)", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "dd110000-2222-3333-4444-555566667777",
      friendlyName: "Fan",
      deviceType: "Fan",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Fan",
        capabilities: [cap("fan.isOn", "Toggle"), cap("fan.percent", "Number")],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["onOff"]!["on"]!());
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "fan.isOn", kind: "Toggle", boolValue: true }]);

    reset();
    await (ep as unknown as { set(v: unknown): Promise<void> }).set({ fanControl: { percentSetting: 60 } });
    expect(sink.published).toHaveLength(1);
    expect(sink.published[0]!.request.values).toEqual([{ key: "fan.percent", kind: "Number", numberValue: 60 }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Climate: constructs a Thermostat; a systemMode write publishes climate.mode", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "ee110000-2222-3333-4444-555566667777",
      friendlyName: "Thermostat",
      deviceType: "Climate",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Climate",
        capabilities: [cap("climate.currentTemperature", "Number"), cap("climate.mode", "Enum"), cap("climate.heatingSetpoint", "Number")],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    const translator = factory.translatorForEndpointId(ep.id)!;
    const proj = createDefaultMapperRegistry()
      .forType("Climate")!
      .stateToAttributes(
        singleRef(device.logicalDeviceId),
        {
          "climate.currentTemperature": { kind: "Number", number: 21 },
          "climate.mode": { kind: "Enum", text: "heat" },
          "climate.heatingSetpoint": { kind: "Number", number: 22 },
        },
        device.availabilityDescriptor,
      );
    await translator.applyProjection(ep, proj);
    const t = ep.state as unknown as { thermostat: { localTemperature: number; systemMode: number; occupiedHeatingSetpoint: number } };
    expect(t.thermostat.localTemperature).toBe(2100);
    expect(t.thermostat.systemMode).toBe(4);
    expect(t.thermostat.occupiedHeatingSetpoint).toBe(2200);

    reset();
    await (ep as unknown as { set(v: unknown): Promise<void> }).set({ thermostat: { systemMode: 3 } });
    expect(sink.published.some((c) => c.request.values.some((v) => v.key === "climate.mode" && v.tokenValue === "cool"))).toBe(true);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Climate + fanMode: the FanControl branch CONSTRUCTS (fanModeSequence conforms to the AUT feature)", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "c8fcd783-98ff-4ddf-badf-a2aa34e55188",
      friendlyName: "Klimatyzacja",
      deviceType: "Climate",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Climate",
        capabilities: [
          cap("climate.currentTemperature", "Number"),
          cap("climate.mode", "Enum"),
          cap("climate.fanMode", "Enum"),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;
    const state = ep.state as unknown as { fanControl: { fanModeSequence: number } };
    expect(state.fanControl.fanModeSequence).toBe(2);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Climate + fanMode: OnOff off()/on() publish climate.mode, and on() restores the LAST RUNNING mode", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "c8fcd783-98ff-4ddf-badf-a2aa34e55199",
      friendlyName: "Klimatyzacja",
      deviceType: "Climate",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Climate",
        capabilities: [
          cap("climate.currentTemperature", "Number"),
          cap("climate.targetTemperature", "Number"),
          { ...cap("climate.mode", "Enum"), allowedTokens: ["system_off", "heat", "cool", "auto", "dry", "fan_only"] },
          cap("climate.fanMode", "Enum"),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;
    expect((ep.state as unknown as { onOff: { onOff: boolean } }).onOff.onOff).toBe(false);

    await (ep as unknown as { set(v: unknown): Promise<void> }).set({ thermostat: { systemMode: 4 } });

    reset();
    await act(ep, (a) => a["onOff"]!["off"]!());
    expect(sink.awaited[0]!.request.values).toEqual([
      { key: "climate.mode", kind: "Enum", tokenValue: "system_off" },
    ]);

    reset();
    await act(ep, (a) => a["onOff"]!["on"]!());
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "climate.mode", kind: "Enum", tokenValue: "heat" }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Climate + fanMode: with no mode ever seen, on() picks a declared running token", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "c8fcd783-98ff-4ddf-badf-a2aa34e5519a",
      friendlyName: "Grzejnik z dmuchawą",
      deviceType: "Climate",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Climate",
        capabilities: [
          cap("climate.currentTemperature", "Number"),
          { ...cap("climate.mode", "Enum"), allowedTokens: ["system_off", "heat"] },
          cap("climate.fanMode", "Enum"),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["onOff"]!["on"]!());
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "climate.mode", kind: "Enum", tokenValue: "heat" }]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Climate (single setpoint, cool mode): a cooling-setpoint write publishes the WRITTEN value, exactly once", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "c8fcd783-98ff-4ddf-badf-a2aa34e55190",
      friendlyName: "Klimatyzacja",
      deviceType: "Climate",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Climate",
        capabilities: [
          cap("climate.currentTemperature", "Number"),
          cap("climate.targetTemperature", "Number"),
          cap("climate.mode", "Enum"),
        ],
      },
      canonicalState: {
        "climate.currentTemperature": { kind: "Number", number: 27 },
        "climate.targetTemperature": { kind: "Number", number: 20 },
        "climate.mode": { kind: "Enum", text: "cool" },
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;
    const thermostat = (): { systemMode: number; occupiedHeatingSetpoint: number; occupiedCoolingSetpoint: number } =>
      (ep.state as unknown as { thermostat: { systemMode: number; occupiedHeatingSetpoint: number; occupiedCoolingSetpoint: number } })
        .thermostat;
    expect(thermostat().systemMode).toBe(3);

    reset();
    await (ep as unknown as { set(v: unknown): Promise<void> }).set({ thermostat: { occupiedCoolingSetpoint: 2200 } });

    const targets = sink.published.flatMap((c) => c.request.values).filter((v) => v.key === "climate.targetTemperature");
    expect(targets, "one write by the user is one canonical command").toHaveLength(1);
    expect(targets[0]!.numberValue, "the published value must be the value the user chose").toBe(22);
    expect(thermostat().occupiedHeatingSetpoint).not.toBe(2100);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Climate (single setpoint, heat mode): the HEATING setpoint is the authoritative one", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "c8fcd783-98ff-4ddf-badf-a2aa34e55191",
      friendlyName: "Grzejnik",
      deviceType: "Climate",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Climate",
        capabilities: [cap("climate.targetTemperature", "Number"), cap("climate.mode", "Enum")],
      },
      canonicalState: {
        "climate.targetTemperature": { kind: "Number", number: 21 },
        "climate.mode": { kind: "Enum", text: "heat" },
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await (ep as unknown as { set(v: unknown): Promise<void> }).set({ thermostat: { occupiedHeatingSetpoint: 2350 } });
    const targets = sink.published.flatMap((c) => c.request.values).filter((v) => v.key === "climate.targetTemperature");
    expect(targets).toHaveLength(1);
    expect(targets[0]!.numberValue).toBe(23.5);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  const LIVE_FAN_TOKENS = ["auto", "low", "medium", "high", "turbo"];

  function climateFanDevice(logicalDeviceId: string, controllable = true): MatterBridgeExposeDevice {
    return {
      logicalDeviceId,
      friendlyName: "Klimatyzacja",
      deviceType: "Climate",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Climate",
        capabilities: [
          cap("climate.currentTemperature", "Number"),
          cap("climate.mode", "Enum"),
          { key: "climate.fanMode", kind: "Enum", controllable, label: "Fan mode", allowedTokens: LIVE_FAN_TOKENS, isCritical: false },
        ],
      },
      canonicalState: {
        "climate.mode": { kind: "Enum", text: "cool" },
        "climate.fanMode": { kind: "Enum", text: "auto" },
      },
    };
  }

  it("Climate + fanMode: a percentSetting write publishes climate.fanMode EXACTLY ONCE, bucketed from AllowedTokens", async () => {
    const device = climateFanDevice("c8fcd783-98ff-4ddf-badf-a2aa34e55192");
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;
    const set = (v: unknown): Promise<void> => (ep as unknown as { set(v: unknown): Promise<void> }).set(v);

    reset();
    await set({ fanControl: { percentSetting: 47 } });
    const fanCommands = sink.published.flatMap((c) => c.request.values).filter((v) => v.key === "climate.fanMode");
    expect(fanCommands, "pre-fix this was 0 (no observer); a FanMode↔Percent coupling would make it 2").toHaveLength(1);
    expect(fanCommands[0]).toEqual({ key: "climate.fanMode", kind: "Enum", tokenValue: "medium" });

    reset();
    await set({ fanControl: { percentSetting: 77 } });
    expect(sink.published.flatMap((c) => c.request.values).filter((v) => v.key === "climate.fanMode")).toEqual([
      { key: "climate.fanMode", kind: "Enum", tokenValue: "turbo" },
    ]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Climate + fanMode: Direction A's own percent write does NOT republish (echo suppressed)", async () => {
    const device = climateFanDevice("c8fcd783-98ff-4ddf-badf-a2aa34e55193");
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;
    const translator = factory.translatorForEndpointId(ep.id)!;

    reset();
    const proj = createDefaultMapperRegistry()
      .forType("Climate")!
      .stateToAttributes(singleRef(device.logicalDeviceId), { "climate.fanMode": { kind: "Enum", text: "medium" } }, device.availabilityDescriptor);
    await translator.applyProjection(ep, proj);

    const fanControl = (ep.state as unknown as { fanControl: { fanMode: number; percentSetting: number; percentCurrent: number } }).fanControl;
    expect(fanControl).toMatchObject({ fanMode: 2, percentSetting: 50, percentCurrent: 50 });
    expect(sink.published.flatMap((c) => c.request.values).filter((v) => v.key === "climate.fanMode")).toEqual([]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Climate + fanMode: a NON-controllable climate.fanMode publishes nothing for a percent write", async () => {
    const device = climateFanDevice("c8fcd783-98ff-4ddf-badf-a2aa34e55194", false);
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await (ep as unknown as { set(v: unknown): Promise<void> }).set({ fanControl: { percentSetting: 47 } });
    expect(sink.published.flatMap((c) => c.request.values).filter((v) => v.key === "climate.fanMode")).toEqual([]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Sensor: a multi-cluster sensor + boolean fan-out constructs; state pushes set the composed clusters", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "ff110000-2222-3333-4444-555566667777",
      friendlyName: "Multi Sensor",
      deviceType: "Sensor",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Sensor",
        capabilities: [
          cap("sensor.temperature", "Number", false),
          cap("sensor.humidity", "Number", false),
          cap("sensor.contactOpen", "Toggle", false),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(2);

    const primary = factory.endpointFor(singleRef(device.logicalDeviceId))!;
    const translator = factory.translatorForEndpointId(primary.id)!;
    const proj = createDefaultMapperRegistry()
      .forType("Sensor")!
      .stateToAttributes(singleRef(device.logicalDeviceId), { "sensor.temperature": { kind: "Number", number: 19 } }, device.availabilityDescriptor);
    await translator.applyProjection(primary, proj);
    expect((primary.state as unknown as { temperatureMeasurement: { measuredValue: number } }).temperatureMeasurement.measuredValue).toBe(1900);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Outlet: a metered single outlet constructs with electrical clusters; OnOff is an awaited command", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "ab120000-2222-3333-4444-555566667777",
      friendlyName: "Smart Plug",
      deviceType: "Outlet",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Outlet",
        capabilities: [
          { ...cap("outlet.channels", "Channel"), channels: [{ number: 0, label: "Outlet", controllable: true }] },
          cap("outlet.power.power", "Number", false),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["onOff"]!["on"]!());
    expect(sink.awaited[0]!.request.values).toEqual([{ key: "outlet.channels[0].isOn", kind: "Toggle", boolValue: true }]);

    {
      const meteredDescriptor = {
        deviceType: "Outlet" as const,
        capabilities: [
          cap("outlet.channels[0].isOn", "Toggle"),
          cap("outlet.backlight", "Toggle"),
          cap("outlet.childLock", "Enum"),
        ],
      };
      const m = createDefaultMapperRegistry().forType("Outlet")!;
      const t = factory.translatorForEndpointId(ep.id)!;
      await t.applyProjection(ep, m.stateToAttributes(channelRef(device.logicalDeviceId, 0), { "outlet.backlight": { kind: "Toggle", toggle: true } }, meteredDescriptor));
      await t.applyProjection(ep, m.stateToAttributes(channelRef(device.logicalDeviceId, 0), { "outlet.childLock": { kind: "Enum", text: "locked" } }, meteredDescriptor));
      const entries = (ep.state as unknown as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
      expect(entries).toContainEqual({ key: "backlight", value: "on" });
      expect(entries).toContainEqual({ key: "childLock", value: "locked" });
    }

    const translator = factory.translatorForEndpointId(ep.id)!;
    const proj = createDefaultMapperRegistry()
      .forType("Outlet")!
      .stateToAttributes(channelRef(device.logicalDeviceId, 0), { "outlet.power.power": { kind: "Number", number: 75 } }, device.availabilityDescriptor);
    await translator.applyProjection(ep, proj);
    expect((ep.state as unknown as { electricalPowerMeasurement: { activePower: bigint } }).electricalPowerMeasurement.activePower).toBe(75000n);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Sensor (electrical): a power sensor constructs EPM/EEM; sensor.power 75 → ActivePower 75000n on a live endpoint", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "fa130000-2222-3333-4444-555566667777",
      friendlyName: "Energy Sensor",
      deviceType: "Sensor",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Sensor",
        capabilities: [
          cap("sensor.power", "Number", false),
          cap("sensor.energy", "Number", false),
          cap("sensor.voltage", "Number", false),
          cap("sensor.current", "Number", false),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    expect(built).toHaveLength(1);
    const ep = built[0]!.endpoint as Endpoint;

    const translator = factory.translatorForEndpointId(ep.id)!;
    const proj = createDefaultMapperRegistry()
      .forType("Sensor")!
      .stateToAttributes(
        singleRef(device.logicalDeviceId),
        {
          "sensor.power": { kind: "Number", number: 75 },
          "sensor.energy": { kind: "Number", number: 1500 },
        },
        device.availabilityDescriptor,
      );
    await translator.applyProjection(ep, proj);
    expect((ep.state as unknown as { electricalPowerMeasurement: { activePower: bigint } }).electricalPowerMeasurement.activePower).toBe(75000n);
    expect((ep.state as unknown as { electricalEnergyMeasurement: { cumulativeEnergyImported: { energy: bigint } } }).electricalEnergyMeasurement.cumulativeEnergyImported.energy).toBe(1_500_000n);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Fan (ModeSelect): a presetMode AllowedTokens list builds a ModeSelect; ChangeToMode emits fan.presetMode token", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "fb130000-2222-3333-4444-555566667777",
      friendlyName: "Preset Fan",
      deviceType: "Fan",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Fan",
        capabilities: [
          cap("fan.isOn", "Toggle"),
          { key: "fan.presetMode", kind: "OpenEnum", controllable: true, label: "Preset", allowedTokens: ["nature", "sleep", "normal"], isCritical: false },
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    const modes = (ep.state as unknown as { modeSelect: { supportedModes: Array<{ label: string; mode: number }> } }).modeSelect.supportedModes;
    expect(modes.map((m) => m.label)).toEqual(["nature", "sleep", "normal"]);
    expect(modes.map((m) => m.mode)).toEqual([0, 1, 2]);

    reset();
    await act(ep, (a) => a["modeSelect"]!["changeToMode"]!({ newMode: 1 }));
    expect(sink.published).toHaveLength(1);
    expect(sink.published[0]!.request.values).toEqual([
      { key: "fan.presetMode", kind: "OpenEnum", textValue: "sleep" },
    ]);
    expect((ep.state as unknown as { modeSelect: { currentMode: number } }).modeSelect.currentMode).toBe(1);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("Light (full): an Extended-Color light constructs; a colorTemperatureMireds write publishes light.colorTemperature", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "ac120000-2222-3333-4444-555566667777",
      friendlyName: "RGB Lamp",
      deviceType: "Light",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Light",
        capabilities: [
          cap("light.isOn", "Toggle"),
          cap("light.brightness", "Number"),
          cap("light.colorTemperature", "Number"),
          cap("light.color", "Color"),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;
    const levelFeatures = (ep.state as unknown as { levelControl: { featureMap: Record<string, boolean> } }).levelControl.featureMap;
    expect(levelFeatures).toMatchObject({ onOff: true, lighting: true });

    reset();
    await (ep as unknown as { set(v: unknown): Promise<void> }).set({ colorControl: { colorTemperatureMireds: 370 } });
    const cmd = sink.published.find((c) => c.request.values.some((v) => v.key === "light.colorTemperature"));
    expect(cmd).toBeDefined();
    expect(cmd!.request.values[0]!.numberValue).toBe(Math.round(1_000_000 / 370));

    await factory.unexposeDevice(device.logicalDeviceId);
  });
});
