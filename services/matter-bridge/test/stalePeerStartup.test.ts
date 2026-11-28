import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Environment } from "@matter/main";
import { StorageService } from "@matter/general";
import { afterAll, describe, expect, it } from "vitest";

import { loadConfig } from "../src/config.js";
import { MatterServer } from "../src/matter/MatterServer.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";

const UNIQUE_ID = "reeve-bridge-stale-peer";

let canConstruct = true;
try {
  rmSync(mkdtempSync(join(tmpdir(), "mb-stale-probe-")), { recursive: true, force: true });
} catch {
  canConstruct = false;
}
const maybe = canConstruct ? describe : describe.skip;

maybe("a persisted client node whose fabric no longer exists", () => {
  const storageDir = mkdtempSync(join(tmpdir(), "mb-stale-"));

  afterAll(() => {
    resetEndpointRuntimes();
    rmSync(storageDir, { recursive: true, force: true });
  });

  function config() {
    return loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: UNIQUE_ID,
    });
  }

  async function seedStalePeer(): Promise<void> {
    const env = Environment.default;
    env.vars.set("storage.path", storageDir);
    const manager = await env.get(StorageService).open(UNIQUE_ID);
    try {
      const peer = manager.createContext("nodes").createContext("peer1");
      await peer
        .createContext("endpoints")
        .createContext("0")
        .createContext("commissioning")
        .set({ peerAddress: { fabricIndex: 4, nodeId: 112233n }, discoveredAt: 1_700_000_000_000 });
    } finally {
      await manager.close();
    }
  }

  async function storedPeerIds(): Promise<string[]> {
    const manager = await Environment.default.get(StorageService).open(UNIQUE_ID);
    try {
      return await manager.createContext("nodes").contexts();
    } finally {
      await manager.close();
    }
  }

  it(
    "starts, and the stale node is removed from storage",
    async () => {
      await seedStalePeer();
      expect(await storedPeerIds()).toEqual(["peer1"]);

      const server = await MatterServer.create({ config: config(), environment: Environment.default });
      try {
        await server.start();
        expect(server.isStarted).toBe(true);
      } finally {
        await server.close();
        resetEndpointRuntimes();
      }

      expect(await storedPeerIds()).toEqual([]);
    },
    30_000,
  );
});
