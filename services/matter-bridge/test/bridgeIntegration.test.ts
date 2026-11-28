import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Environment } from "@matter/main";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";

import { MatterServer } from "../src/matter/MatterServer.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { channelRef, singleRef } from "../src/matter/identifiers.js";
import { loadConfig } from "../src/config.js";
import type { MatterBridgeExposeDevice } from "../src/protocol/index.js";
import { FakeCommandSink, createTestExposureStore,
} from "./fakes.js";
import type { Endpoint } from "@matter/main";

const DEVICE_ID = "abcd1111-2222-3333-4444-555566667777";

interface LightState {
  onOff: { onOff: boolean };
  levelControl: { currentLevel: number };
}
interface OnOffAgent {
  onOff: { on(): Promise<void>; off(): Promise<void> };
}
function lightState(endpoint: Endpoint): LightState {
  return endpoint.state as unknown as LightState;
}
function setLoose(endpoint: Endpoint, patch: Record<string, unknown>): Promise<void> {
  return (endpoint as { set(v: unknown): Promise<void> }).set(patch);
}
async function actOnOff(endpoint: Endpoint, fn: (a: OnOffAgent) => Promise<void>): Promise<void> {
  await endpoint.act((agent) => fn(agent as unknown as OnOffAgent));
}

function dimmableLight(): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Living Room Lamp",
    deviceType: "Light",
    availability: "Online",
    availabilityDescriptor: {
      deviceType: "Light",
      capabilities: [
        { key: "light.isOn", kind: "Toggle", controllable: true, label: "On", isCritical: false },
        { key: "light.brightness", kind: "Number", controllable: true, label: "Brightness", unit: "percent", min: 0, max: 100, isCritical: false },
      ],
    },
    canonicalState: {
      "light.isOn": { kind: "Toggle", toggle: false },
      "light.brightness": { kind: "Number", number: 0 },
    },
  };
}

let canConstruct = true;
let skipReason = "";
let tmpRoot = "";
try {
  tmpRoot = mkdtempSync(join(tmpdir(), "mb-it-probe-"));
} catch (e) {
  canConstruct = false;
  skipReason = `cannot create temp storage dir: ${(e as Error).message}`;
}

const maybe = canConstruct ? describe : describe.skip;
if (!canConstruct) {
  // eslint-disable-next-line no-console
  console.warn(`[bridgeIntegration] SKIPPED: ${skipReason}`);
}

maybe("MatterServer + EndpointFactory headless smoke (no network start)", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;
  let factory: EndpointFactory;
  let sink: FakeCommandSink;

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-it-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1", REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-it",
    });
    try {
      server = await MatterServer.create({ config, environment: env });
    } catch (e) {
      throw new Error(`MatterServer.create failed headless: ${(e as Error).message}`);
    }
    sink = new FakeCommandSink();
    factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: createDefaultMapperRegistry(),
      sink,
      fabricIndex: 1,
    });
  });

  afterEach(() => {
    sink.published.length = 0;
    sink.awaited.length = 0;
    sink.nextResponse = { success: true };
  });

  afterAll(async () => {
    await server?.close();
    resetEndpointRuntimes();
    for (const d of [storageDir, tmpRoot]) {
      if (d) {
        try {
          rmSync(d, { recursive: true, force: true });
        } catch {
        }
      }
    }
  });

  it("constructs a ServerNode + Aggregator (endpoint 1) + a bridged endpoint", async () => {
    expect(server.aggregator.number).toBe(1);
    const built = await factory.exposeDevice(dimmableLight());
    expect(built).toHaveLength(1);
    expect(built[0]!.endpoint.id).toBe(`dev-${DEVICE_ID.replace(/-/g, "")}`);
    expect(server.aggregator.parts.size).toBe(1);
    expect(server.identity.usingTestVid).toBe(true);
    expect(server.identity.vendorId).toBe(0xfff1);
  });

  it("Direction A: applyState sets onOff + level in one transaction", async () => {
    const endpoint = factory.endpointFor(singleRef(DEVICE_ID))!;
    const translator = factory.translatorForEndpointId(endpoint.id)!;
    await translator.applyState(
      endpoint,
      { onOff: { onOff: true }, levelControl: { currentLevel: 254 } },
      [
        { clusterId: "onOff", attributeName: "onOff", value: true },
        { clusterId: "levelControl", attributeName: "currentLevel", value: 254 },
      ],
    );
    const state = lightState(endpoint);
    expect(state.onOff.onOff).toBe(true);
    expect(state.levelControl.currentLevel).toBe(254);
  });

  it("controller acknowledgement: a controller On publishes light.isOn=true and awaits the ACK", async () => {
    const endpoint = factory.endpointFor(singleRef(DEVICE_ID))!;
    sink.nextResponse = { success: true };
    await actOnOff(endpoint, (a) => a.onOff.on());
    expect(sink.awaited).toHaveLength(1);
    const cmd = sink.awaited[0]!;
    expect(cmd.request.values).toEqual([{ key: "light.isOn", kind: "Toggle", boolValue: true }]);
    expect(lightState(endpoint).onOff.onOff).toBe(true);
  });

  it("controller acknowledgement: a backend REJECT makes the override throw → matter.js rolls back onOff", async () => {
    const endpoint = factory.endpointFor(singleRef(DEVICE_ID))!;
    await actOnOff(endpoint, (a) => a.onOff.off());
    sink.published.length = 0;
    sink.awaited.length = 0;
    expect(lightState(endpoint).onOff.onOff).toBe(false);

    sink.nextResponse = { success: false, status: "Rejected" };
    await expect(actOnOff(endpoint, (a) => a.onOff.on())).rejects.toBeTruthy();
    expect(lightState(endpoint).onOff.onOff).toBe(false);
  });

  it("a controller level change publishes light.brightness (optimistic)", async () => {
    const endpoint = factory.endpointFor(singleRef(DEVICE_ID))!;
    sink.published.length = 0;
    await setLoose(endpoint, { levelControl: { currentLevel: 128 } });
    expect(sink.published).toHaveLength(1);
    const cmd = sink.published[0]!;
    expect(cmd.request.values[0]!.key).toBe("light.brightness");
    expect(cmd.request.values[0]!.numberValue).toBe(50);
  });

  it("echo suppression — a level just applied from the backend does NOT publish", async () => {
    const endpoint = factory.endpointFor(singleRef(DEVICE_ID))!;
    const translator = factory.translatorForEndpointId(endpoint.id)!;
    sink.published.length = 0;
    await translator.applyState(endpoint, { levelControl: { currentLevel: 64 } }, [
      { clusterId: "levelControl", attributeName: "currentLevel", value: 64 },
    ]);
    expect(sink.published).toHaveLength(0);
  });

  it("reverse-index rebuild from aggregator.parts restores the member mapping", async () => {
    factory.rebuildIndexFromParts();
    const endpoint = factory.endpointFor(singleRef(DEVICE_ID));
    expect(endpoint).toBeDefined();
    expect(factory.memberForEndpointId(endpoint!.id)).toMatchObject({ kind: "single" });
  });

  it("un-expose closes the endpoint and removes it from the bridge", async () => {
    await factory.unexposeDevice(DEVICE_ID);
    expect(factory.endpointFor(singleRef(DEVICE_ID))).toBeUndefined();
    expect(server.aggregator.parts.size).toBe(0);
  });

  it("channelRef is not used by the single-light mapper but is exercised by the id scheme", () => {
    expect(channelRef(DEVICE_ID, 0).kind).toBe("channel");
  });
});
