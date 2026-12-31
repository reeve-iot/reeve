import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Endpoint, Environment } from "@matter/main";
import { OnOffPlugInUnitDevice } from "@matter/main/devices/on-off-plug-in-unit";
import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { OccurrenceManager, VolatileEventStore } from "@matter/protocol";
import { MemoryStorageDriver, StorageContext, Timestamp } from "@matter/general";
import { ServerNodeStore } from "@matter/node";
import { ClusterId, EndpointNumber, EventId, Priority } from "@matter/types";
import { afterAll, beforeAll, describe, expect, it, vi } from "vitest";

import { EVENT_BUFFER_CONFIG, MatterServer } from "../src/matter/MatterServer.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { DeviceMapperRegistry } from "../src/matter/DeviceMapper.js";
import type {
  AttributePayload,
  CommandWiringContext,
  DeviceMapper,
  EndpointPlan,
  MapperContext,
  StateProjection,
} from "../src/matter/DeviceMapper.js";
import { ReeveRawServer, reeveRawDefaults, readRawValue, writeRawValue } from "../src/matter/clusters/reeveRaw.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import {
  channelRef,
  serialNumberFor,
  uniqueIdFor,
  MATTER_SERIAL_NUMBER_MAX_LEN,
  MATTER_UNIQUE_ID_MAX_LEN,
} from "../src/matter/identifiers.js";
import { loadConfig } from "../src/config.js";
import type { MatterBridgeExposeDevice } from "../src/protocol/index.js";
import { FakeCommandSink, createTestExposureStore,
} from "./fakes.js";

const DEVICE_ID = "9a8b7c6d-1111-2222-3333-444455556666";

let lastCtx: MapperContext | undefined;

class TwoGangTestMapper implements DeviceMapper {
  readonly deviceType = "Switch" as const;

  matterEndpoints(device: MatterBridgeExposeDevice, ctx?: MapperContext): readonly EndpointPlan[] {
    lastCtx = ctx;
    const type = OnOffPlugInUnitDevice.with(
      OnOffServer.with(OnOff.Feature.Lighting),
      BridgedDeviceBasicInformationServer,
      ReeveRawServer,
    );
    const plan = (index: number, label: string): EndpointPlan => ({
      type,
      member: channelRef(device.logicalDeviceId, index),
      label,
      defaults: reeveRawDefaults([{ key: "backlight", value: "on" }]),
    });
    const plans: EndpointPlan[] = [plan(0, "Left"), plan(1, "Right")];
    if (ctx?.config.composeLcdFallback) {
      plans.push(plan(2, "LCD Fallback"));
    }
    return plans;
  }

  stateToAttributes(): StateProjection {
    return { set: {} as AttributePayload, applied: [] };
  }

  wireCommands(_ctx: CommandWiringContext): void {
  }
}

class GapTestMapper extends TwoGangTestMapper {
  override stateToAttributes(): StateProjection {
    return { set: { uncomposedCluster: {} }, applied: [] };
  }
}

function switchDevice(logicalDeviceId = DEVICE_ID): MatterBridgeExposeDevice {
  return {
    logicalDeviceId,
    friendlyName: "Hallway Switch",
    deviceType: "Switch",
    availability: "Online",
    availabilityDescriptor: {
      deviceType: "Switch",
      capabilities: [{ key: "switch.channels[0].isOn", kind: "Toggle", controllable: true, label: "Left", isCritical: false }],
    },
  };
}

const STORAGE_FLUSH = { timeout: 15_000, interval: 50 };

async function persistedKeysOf(server: MatterServer, ids: string[]): Promise<string[]> {
  const found: string[] = [];
  const walk = async (context: StorageContext, path: string[]): Promise<void> => {
    if (path.some((segment) => ids.includes(segment))) {
      for (const key of await context.keys()) {
        found.push([...path, key].join("."));
      }
    }
    for (const child of await context.contexts()) {
      await walk(context.createContext(child), [...path, child]);
    }
  };
  await walk(server.server.env.get(ServerNodeStore).storage.createContext("root"), ["root"]);
  return found.sort();
}

let canConstruct = true;
let probeRoot = "";
try {
  probeRoot = mkdtempSync(join(tmpdir(), "mb-mg-probe-"));
} catch {
  canConstruct = false;
}
const maybe = canConstruct ? describe : describe.skip;

maybe("EndpointFactory multi-gang construction (FIX 1) + Reeve Raw seam (FIX 2)", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-mg-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1", REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-mg",
    });
    server = await MatterServer.create({ config, environment: env });
  });

  it("removing a device deletes its persisted keys while a descriptor rebuild keeps them", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
    });
    const keysOf = (ids: string[]): Promise<string[]> => persistedKeysOf(server, ids);

    const exposed = await factory.exposeDevice(switchDevice());
    const ids = exposed.map((e) => e.endpoint.id);
    expect(ids).toHaveLength(2);
    await vi.waitFor(async () => expect((await keysOf(ids)).length).toBeGreaterThan(0), STORAGE_FLUSH);
    const persisted = await keysOf(ids);

    await factory.unexposeDevice(DEVICE_ID, true);
    expect(await keysOf(ids)).toEqual(persisted);

    await factory.exposeDevice(switchDevice());
    await factory.unexposeDevice(DEVICE_ID);
    await vi.waitFor(async () => expect(await keysOf(ids)).toEqual([]), STORAGE_FLUSH);
  });

  it("skips unchanged reachability, applies transitions once, and resets the cache after recreation", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
    });
    const built = await factory.exposeDevice(switchDevice());
    const set = vi.spyOn(built[0]!.endpoint, "set");
    await factory.setReachable(DEVICE_ID, "Online");
    expect(set).not.toHaveBeenCalled();
    await factory.setReachable(DEVICE_ID, "Offline");
    expect(set).toHaveBeenCalledTimes(1);
    await factory.setReachable(DEVICE_ID, "Online");
    expect(set).toHaveBeenCalledTimes(2);
    await factory.unexposeDevice(DEVICE_ID, true);
    expect(factory.reachabilityCacheSize).toBe(0);
    const recreated = await factory.exposeDevice({ ...switchDevice(), availability: "Offline" });
    const recreatedSet = vi.spyOn(recreated[0]!.endpoint, "set");
    await factory.setReachable(DEVICE_ID, "Online");
    expect(recreatedSet).toHaveBeenCalledTimes(1);
    await factory.unexposeDevice(DEVICE_ID);
  });

  it("shows a device that has gone silent as unreachable on every endpoint until it reports", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
    });
    const built = await factory.exposeDevice({ ...switchDevice(), silent: true });
    const reachable = () => built.map(({ endpoint }) => (endpoint.stateOf(BridgedDeviceBasicInformationServer) as { reachable: boolean }).reachable);

    expect(reachable()).toEqual([false, false]);
    await factory.setReachable(DEVICE_ID, "Online", false);
    expect(reachable()).toEqual([true, true]);
    await factory.setReachable(DEVICE_ID, "Online", true);
    expect(reachable()).toEqual([false, false]);
    await factory.setReachable(DEVICE_ID, "Online");
    expect(reachable()).toEqual([true, true]);
    await factory.unexposeDevice(DEVICE_ID);
  });

  it("does not let an old reachability update overwrite a replacement cache entry", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
    });
    const old = await factory.exposeDevice(switchDevice());
    let release!: () => void;
    const oldSet = vi.spyOn(old[0]!.endpoint, "set").mockImplementation(async () => new Promise<void>((resolve) => { release = resolve; }));
    const inFlight = factory.setReachable(DEVICE_ID, "Offline");
    await vi.waitFor(() => expect(oldSet).toHaveBeenCalledTimes(1));
    await factory.unexposeDevice(DEVICE_ID, true);
    const replacement = await factory.exposeDevice(switchDevice());
    const replacementSet = vi.spyOn(replacement[0]!.endpoint, "set");
    release();
    await inFlight;
    await factory.setReachable(DEVICE_ID, "Offline");
    expect(replacementSet).toHaveBeenCalledTimes(1);
    await factory.unexposeDevice(DEVICE_ID);
  });

  it("a storage erase that fails still takes the endpoints off the bridge", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
    });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      const exposed = await factory.exposeDevice(switchDevice());
      const ids = exposed.map((e) => e.endpoint.id);
      for (const { endpoint } of exposed) {
        vi.spyOn(endpoint, "delete").mockRejectedValue(new Error("disk full"));
      }
      expect(ids.every((id) => server.aggregator.parts.has(id))).toBe(true);

      await factory.unexposeDevice(DEVICE_ID);

      expect(ids.some((id) => server.aggregator.parts.has(id))).toBe(false);
      expect(factory.size).toBe(0);
      expect(warn).toHaveBeenCalledWith("[matter-bridge] bridge.endpoint_erase_failed", expect.anything());
    } finally {
      warn.mockRestore();
    }
  });

  const OWN_ID = "11112222-3333-4444-5555-666677778888";
  it("a device that is closed and brought back keeps its endpoint numbers; a deleted one keeps nothing", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
    });
    const keysOf = (ids: string[]): Promise<string[]> => persistedKeysOf(server, ids);

    const first = await factory.exposeDevice(switchDevice(OWN_ID));
    const ids = first.map((e) => e.endpoint.id);
    const numbers = first.map((e) => e.endpoint.number);
    await vi.waitFor(async () => expect((await keysOf(ids)).length).toBeGreaterThan(0), STORAGE_FLUSH);

    await factory.unexposeDevice(OWN_ID, true);
    expect(factory.size).toBe(0);
    const again = await factory.exposeDevice(switchDevice(OWN_ID));
    expect(again.map((e) => e.endpoint.number)).toEqual(numbers);

    await factory.unexposeDevice(OWN_ID);
    await vi.waitFor(async () => expect(await keysOf(ids)).toEqual([]), STORAGE_FLUSH);
  });

  it("an endpoint that cannot be closed does not stop the device's other endpoints from going", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
    });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      const exposed = await factory.exposeDevice(switchDevice());
      const [stuck, other] = exposed.map((e) => e.endpoint);
      vi.spyOn(stuck!, "delete").mockRejectedValue(new Error("disk full"));
      vi.spyOn(stuck!, "close").mockRejectedValue(new Error("close failed"));

      await expect(factory.unexposeDevice(DEVICE_ID)).resolves.toBeUndefined();

      expect(server.aggregator.parts.has(other!.id)).toBe(false);
      expect(factory.size).toBe(0);
      expect(warn).toHaveBeenCalledWith("[matter-bridge] bridge.endpoint_close_failed", expect.objectContaining({ endpointId: stuck!.id }));
      vi.mocked(stuck!.delete).mockRestore();
      vi.mocked(stuck!.close).mockRestore();
      await stuck!.delete();
    } finally {
      warn.mockRestore();
    }
  });

  it("passes the bounded buffer config to the node it builds", () => {
    expect(server.server.state.events.buffers).toEqual(EVENT_BUFFER_CONFIG);
    expect(server.server.state.events.buffers).not.toEqual(OccurrenceManager.DefaultBufferConfig);
  });

  it("reports a behavior gap on every re-add, not only the first two, once the endpoint is removed", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new GapTestMapper()),
      sink: new FakeCommandSink(),
    });
    const report = vi.spyOn(console, "error").mockImplementation(() => undefined);
    try {
      for (let cycle = 0; cycle < 3; cycle++) {
        await factory.exposeDevice({ ...switchDevice(), canonicalState: {} });
        await factory.unexposeDevice(DEVICE_ID);
      }
      const reports = report.mock.calls.filter(([message]) => message === "[matter-bridge] bridge.endpoint_behavior_gap");
      expect(reports).toHaveLength(6);
    } finally {
      report.mockRestore();
    }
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

  it("a 2-gang Switch builds TWO non-colliding bridged endpoints (≤32 unique ids + serials)", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
      fabricIndex: 1,
    });

    const built = await factory.exposeDevice(switchDevice());
    expect(built).toHaveLength(2);

    expect(server.aggregator.parts.size).toBe(2);

    const ids = built.map((b) => b.endpoint.id).sort();
    expect(ids).toEqual([
      `dev-${DEVICE_ID.replace(/-/g, "")}-ch0`,
      `dev-${DEVICE_ID.replace(/-/g, "")}-ch1`,
    ]);

    const reads = built.map((b) => {
      const bi = (
        b.endpoint.state as unknown as {
          bridgedDeviceBasicInformation: { uniqueId: string; serialNumber: string };
        }
      ).bridgedDeviceBasicInformation;
      return { uniqueId: bi.uniqueId, serialNumber: bi.serialNumber };
    });
    const uids = reads.map((r) => r.uniqueId);
    const sers = reads.map((r) => r.serialNumber);
    expect(new Set(uids).size).toBe(2);
    expect(new Set(sers).size).toBe(2);
    for (const r of reads) {
      expect(r.uniqueId.length).toBeLessThanOrEqual(MATTER_UNIQUE_ID_MAX_LEN);
      expect(r.serialNumber.length).toBeLessThanOrEqual(MATTER_SERIAL_NUMBER_MAX_LEN);
      expect(r.uniqueId).not.toBe(r.serialNumber);
    }

    expect(uids.sort()).toEqual([uniqueIdFor(channelRef(DEVICE_ID, 0)), uniqueIdFor(channelRef(DEVICE_ID, 1))].sort());
    expect(sers.sort()).toEqual([serialNumberFor(channelRef(DEVICE_ID, 0)), serialNumberFor(channelRef(DEVICE_ID, 1))].sort());

    const member0 = factory.memberForEndpointId(`dev-${DEVICE_ID.replace(/-/g, "")}-ch0`);
    expect(member0?.reeveDeviceId).toBe(DEVICE_ID);

    await factory.unexposeDevice(DEVICE_ID);
    expect(server.aggregator.parts.size).toBe(0);
  });

  it("Reeve Raw cluster (FIX 2b) is declarable on a member endpoint and read/writeable", async () => {
    const factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
    });
    const built = await factory.exposeDevice(switchDevice());
    const ep = built[0]!.endpoint as Endpoint;

    expect(readRawValue(ep, "backlight")).toBe("on");
    await writeRawValue(ep, "mediaTitle", "Song A");
    expect(readRawValue(ep, "mediaTitle")).toBe("Song A");
    await writeRawValue(ep, "backlight", "off");
    expect(readRawValue(ep, "backlight")).toBe("off");
    expect(readRawValue(ep, "mediaTitle")).toBe("Song A");
    expect(readRawValue(ep, "nope")).toBeUndefined();

    await factory.unexposeDevice(DEVICE_ID);
  });

  it("LCD-fallback flag (FIX 2c) reaches the mapper and gates an extra plan", async () => {
    const offFactory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
    });
    const offBuilt = await offFactory.exposeDevice(switchDevice());
    expect(lastCtx?.config.composeLcdFallback).toBe(false);
    expect(offBuilt).toHaveLength(2);
    await offFactory.unexposeDevice(DEVICE_ID);

    const onFactory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: new DeviceMapperRegistry().register(new TwoGangTestMapper()),
      sink: new FakeCommandSink(),
      mapperConfig: { composeLcdFallback: true },
    });
    const onBuilt = await onFactory.exposeDevice(switchDevice());
    expect(lastCtx?.config.composeLcdFallback).toBe(true);
    expect(onBuilt).toHaveLength(3);
    await onFactory.unexposeDevice(DEVICE_ID);
  });
});

describe("matter-bridge event occurrence buffer", () => {
  it("keeps at most the maximum, retains the newest, and releases culled payloads from the store", async () => {
    const driver = new MemoryStorageDriver();
    driver.initialize();
    const store = new VolatileEventStore(new StorageContext(driver, ["events"]));
    const events = new OccurrenceManager({ store, bufferConfig: EVENT_BUFFER_CONFIG });
    await events.construction;
    const max = 1_200;
    const total = max + 300;
    const retained = async (): Promise<{ i: number; number: bigint }[]> => {
      const seen: { i: number; number: bigint }[] = [];
      for await (const event of events.get()) {
        seen.push({ i: (event.payload as { i: number }).i, number: BigInt(event.number) });
      }
      return seen;
    };
    try {
      for (let i = 0; i < total; i++) {
        await events.add({
          endpointId: EndpointNumber(1), clusterId: ClusterId(6), eventId: EventId(0),
          epochTimestamp: Timestamp(BigInt(i + 1)), priority: Priority.Info, payload: { i },
        });
        if (i + 1 === max) {
          expect(await retained()).toHaveLength(max);
        }
      }
      const seen = await retained();
      expect(seen.length).toBeLessThanOrEqual(max);
      expect(seen.length).toBeGreaterThanOrEqual(1_000);
      expect(seen.map((e) => e.i)).toEqual(Array.from({ length: seen.length }, (_, k) => total - seen.length + k));

      let heldByStore = 0;
      for (let n = 1n; n <= seen.at(-1)!.number; n++) {
        try {
          store.get(n as never);
          heldByStore++;
        } catch {
        }
      }
      expect(heldByStore).toBeLessThanOrEqual(max);
    } finally {
      await events.close();
    }
  });
});
