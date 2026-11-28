import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Endpoint, Environment } from "@matter/main";
import { BasicInformationServer } from "@matter/main/behaviors/basic-information";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { DescriptorServer } from "@matter/main/behaviors/descriptor";
import { describe, expect, it } from "vitest";

import { ExposureStore } from "../src/bridge/ExposureStore.js";
import { FileExposurePersistence } from "../src/bridge/FileExposurePersistence.js";
import { loadConfig } from "../src/config.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { MatterServer } from "../src/matter/MatterServer.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import type { MatterBridgeExposeDevice } from "../src/protocol/index.js";
import { FakeCommandSink } from "./fakes.js";

const DEVICE_ID = "e9010000-2222-3333-4444-555566667777";
const SERVER_ID = "reeve-bridge-cv-restart";

function device(onOffKind?: "switch" | "light"): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Lifecycle switch",
    deviceType: "Switch",
    availability: "Online",
    ...(onOffKind ? { onOffKind } : {}),
    availabilityDescriptor: {
      deviceType: "Switch",
      capabilities: [{
        key: "switch.channels", kind: "Channel", controllable: true, label: "Channels", isCritical: false,
        channels: [{ number: 0, label: "A", controllable: true }],
      }],
    },
  };
}

function versions(endpoint: Endpoint, server: MatterServer): { bridged: number; root: number } {
  const bridged = endpoint.stateOf(BridgedDeviceBasicInformationServer) as { configurationVersion: number };
  const root = (server.server as unknown as Endpoint).stateOf(BasicInformationServer) as { configurationVersion: number };
  return { bridged: bridged.configurationVersion, root: root.configurationVersion };
}

function config() {
  return loadConfig({
    REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
    REEVE_WORKLOAD_TOKEN: "rwt_test",
    MATTER_BRIDGE_PORT: "0",
    MATTER_BRIDGE_UNIQUE_ID: SERVER_ID,
  });
}

describe("ConfigurationVersion across online rebuilds and restarts", () => {
  it("bumps once online and on a changed boot list, while unchanged rebuilds and boots stay level", async () => {
    const storageDir = mkdtempSync(join(tmpdir(), "mb-cv-restart-"));
    const env = Environment.default;
    env.vars.set("storage.path", storageDir);
    let server: MatterServer | undefined;
    try {
      const persistence = FileExposurePersistence.under(storageDir);
      let store = new ExposureStore(persistence);
      await store.load();
      server = await MatterServer.create({ config: config(), environment: env });
      let factory = new EndpointFactory({
        aggregator: server.aggregator, exposureStore: store,
        registry: createDefaultMapperRegistry(), sink: new FakeCommandSink(),
      });
      await store.applyAdd(device("light"));
      let [{ endpoint }] = await factory.exposeDevice(device("light"));
      const endpointNumber = endpoint.number;
      const firstVersions = versions(endpoint, server);
      const firstList = endpoint.stateOf(DescriptorServer).deviceTypeList;

      await server.start();
      await factory.unexposeDevice(DEVICE_ID, true);
      [{ endpoint }] = await factory.exposeDevice(device("light"));
      expect(versions(endpoint, server)).toEqual(firstVersions);
      expect(endpoint.stateOf(DescriptorServer).deviceTypeList).toEqual(firstList);

      const changed = device("switch");
      await store.applyAdd(changed);
      await factory.unexposeDevice(DEVICE_ID, true);
      [{ endpoint }] = await factory.exposeDevice(changed);
      const onlineVersions = versions(endpoint, server);
      expect(onlineVersions).toEqual({ bridged: firstVersions.bridged + 1, root: firstVersions.root + 1 });

      await server.close();
      server = undefined;

      store = new ExposureStore(persistence);
      await store.load();
      await store.applyAdd(device("light"));
      server = await MatterServer.create({ config: config(), environment: env });
      factory = new EndpointFactory({
        aggregator: server.aggregator, exposureStore: store,
        registry: createDefaultMapperRegistry(), sink: new FakeCommandSink(),
      });
      for (const exposed of store.devices) {
        [{ endpoint }] = await factory.exposeDevice(exposed);
      }
      expect(endpoint.number).toBe(endpointNumber);
      const bootVersions = versions(endpoint, server);
      expect(bootVersions).toEqual({ bridged: onlineVersions.bridged + 1, root: onlineVersions.root + 1 });
      await server.start();
      await server.close();
      server = undefined;

      store = new ExposureStore(persistence);
      await store.load();
      server = await MatterServer.create({ config: config(), environment: env });
      factory = new EndpointFactory({
        aggregator: server.aggregator, exposureStore: store,
        registry: createDefaultMapperRegistry(), sink: new FakeCommandSink(),
      });
      for (const exposed of store.devices) {
        [{ endpoint }] = await factory.exposeDevice(exposed);
      }
      expect(endpoint.number).toBe(endpointNumber);
      expect(versions(endpoint, server)).toEqual(bootVersions);
      expect(store.deviceTypeList(endpoint.id)).toEqual([
        { deviceType: 0x0100, revision: 4 },
        { deviceType: 0x0013, revision: 3 },
      ]);
    } finally {
      await server?.close();
      resetEndpointRuntimes();
      rmSync(storageDir, { recursive: true, force: true });
    }
  }, 60_000);
});
