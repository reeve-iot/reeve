import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Environment } from "@matter/main";
import { afterAll, describe, expect, it } from "vitest";

import { MatterServer } from "../src/matter/MatterServer.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { loadConfig } from "../src/config.js";
import type { MatterBridgeExposeDevice } from "../src/protocol/index.js";
import { FakeCommandSink, createTestExposureStore,
} from "./fakes.js";

const DEVICE_ID = "021b85ca-5dcd-4fd5-9a04-372a9b91cdc6";

function hallwaySwitch(isOn: boolean): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Światło Korytarz",
    deviceType: "Switch",
    availability: "Online",
    availabilityDescriptor: {
      deviceType: "Switch",
      capabilities: [
        {
          key: "switch.channels",
          kind: "Channel",
          controllable: true,
          label: "",
          isCritical: false,
          channelLabels: [{ index: 1, label: "State" }],
        },
      ],
    },
    canonicalState: { "switch.channels[1].isOn": { kind: "Toggle", toggle: isOn } },
  };
}

let canConstruct = true;
try {
  rmSync(mkdtempSync(join(tmpdir(), "mb-drift-probe-")), { recursive: true, force: true });
} catch {
  canConstruct = false;
}
const maybe = canConstruct ? describe : describe.skip;

maybe("persisted attributes that drifted from Reeve", () => {
  const storageDir = mkdtempSync(join(tmpdir(), "mb-drift-"));

  afterAll(() => {
    resetEndpointRuntimes();
    try {
      rmSync(storageDir, { recursive: true, force: true });
    } catch {
    }
  });

  async function withBridge(body: (factory: EndpointFactory) => Promise<void>): Promise<void> {
    const env = Environment.default;
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-drift",
    });
    const server = await MatterServer.create({ config, environment: env });
    try {
      await body(
        new EndpointFactory({
      exposureStore: createTestExposureStore(),
          aggregator: server.aggregator,
          registry: createDefaultMapperRegistry(),
          sink: new FakeCommandSink(),
          fabricIndex: 1,
        }),
      );
    } finally {
      await server.close();
      resetEndpointRuntimes();
    }
  }

  function onOffOf(endpoint: { state: unknown }): boolean {
    return (endpoint.state as { onOff: { onOff: boolean } }).onOff.onOff;
  }

  it(
    "a persisted value the expose payload disagrees with does not survive the restart",
    async () => {
      await withBridge(async (factory) => {
        const built = await factory.exposeDevice(hallwaySwitch(true));
        expect(onOffOf(built[0]!.endpoint)).toBe(true);
      });

      await withBridge(async (factory) => {
        const built = await factory.exposeDevice(hallwaySwitch(false));
        expect(onOffOf(built[0]!.endpoint)).toBe(false);
      });
    },
    30_000,
  );

  const VACUUM_ID = "17110000-2222-3333-4444-5555aaaa7777";
  const vacuum = (areaLabels?: Record<string, string>): MatterBridgeExposeDevice => ({
    logicalDeviceId: VACUUM_ID,
    friendlyName: "Robovac",
    deviceType: "Vacuum",
    availability: "Online",
    availabilityDescriptor: {
      deviceType: "Vacuum",
      capabilities: [
        { key: "vacuum.selectedAreas", kind: "TokenSet", controllable: true, label: "Areas", isCritical: false, allowedTokens: ["Kuchnia", "Salon"] },
      ],
    },
    ...(areaLabels ? { areaLabels } : {}),
  });

  function areasOf(endpoint: { state: unknown }): Array<{ areaId: number; name: string }> {
    return (endpoint.state as { serviceArea: { supportedAreas: Array<{ areaId: number; areaInfo: { locationInfo: { locationName: string } } }> } })
      .serviceArea.supportedAreas.map((a) => ({ areaId: a.areaId, name: a.areaInfo.locationInfo.locationName }));
  }

  it(
    "a renamed area shows its new name on the same endpoint, after a close that keeps storage and after a restart",
    async () => {
      let before: Array<{ areaId: number; name: string }> = [];
      await withBridge(async (factory) => {
        const built = await factory.exposeDevice(vacuum());
        before = areasOf(built[0]!.endpoint);
        expect(before.map((a) => a.name)).toEqual(["Kuchnia", "Salon"]);

        await factory.unexposeDevice(VACUUM_ID, true);
        const renamed = await factory.exposeDevice(vacuum({ Kuchnia: "Kitchen" }));
        expect(areasOf(renamed[0]!.endpoint).map((a) => a.name)).toEqual(["Kitchen", "Salon"]);
      });

      await withBridge(async (factory) => {
        const built = await factory.exposeDevice(vacuum());
        expect(areasOf(built[0]!.endpoint)).toEqual(before);
      });
    },
    30_000,
  );
});
