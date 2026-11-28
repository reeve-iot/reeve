import { MemoryStorageDriver, StorageManager } from "@matter/general";
import { beforeEach, describe, expect, it, vi } from "vitest";

import { pruneStalePeers, type StalePeer } from "../src/matter/StalePeerPrune.js";

async function storage(): Promise<StorageManager> {
  const manager = new StorageManager(new MemoryStorageDriver());
  await manager.initialize();
  return manager;
}

async function seedFabrics(manager: StorageManager, ...indexes: number[]): Promise<void> {
  await manager.createContext("fabrics").set("fabrics", indexes.map((fabricIndex) => ({ fabricIndex })));
}

async function seedPeer(manager: StorageManager, id: string, peerAddress?: unknown): Promise<void> {
  const endpoint = manager.createContext("nodes").createContext(id).createContext("endpoints").createContext("0");
  await endpoint.createContext("commissioning").set({ discoveredAt: 1, ...(peerAddress === undefined ? {} : { peerAddress }) } as never);
}

async function peers(manager: StorageManager): Promise<string[]> {
  return (await manager.createContext("nodes").contexts()).sort();
}

describe("pruneStalePeers", () => {
  let manager: StorageManager;
  let warn: ReturnType<typeof vi.fn<(message: string, details: StalePeer) => void>>;

  beforeEach(async () => {
    manager = await storage();
    warn = vi.fn<(message: string, details: StalePeer) => void>();
  });

  it("removes a peer bound to a fabric that is gone and keeps one on a live fabric", async () => {
    await seedFabrics(manager, 1, 2);
    await seedPeer(manager, "peer1", { fabricIndex: 1, nodeId: 5n });
    await seedPeer(manager, "peer2", { fabricIndex: 4, nodeId: 112233n });

    const pruned = await pruneStalePeers(manager, warn);

    expect(pruned).toEqual([{ nodeId: "peer2", fabricIndex: 4 }]);
    expect(await peers(manager)).toEqual(["peer1"]);
    expect(warn).toHaveBeenCalledTimes(1);
    expect(warn.mock.calls[0]![1]).toEqual({ nodeId: "peer2", fabricIndex: 4 });
  });

  it("removes every peer when no fabric is left", async () => {
    await seedPeer(manager, "peer1", { fabricIndex: 1, nodeId: 5n });
    await seedPeer(manager, "peer2", { fabricIndex: 2, nodeId: 6n });

    await pruneStalePeers(manager, warn);

    expect(await peers(manager)).toEqual([]);
  });

  it("removes all data of the pruned node, not just its address", async () => {
    await seedFabrics(manager, 1);
    await seedPeer(manager, "peer1", { fabricIndex: 3, nodeId: 5n });
    await manager.createContext("nodes").createContext("peer1").createContext("endpoints").createContext("1")
      .createContext("descriptor").set("deviceTypeList", []);

    await pruneStalePeers(manager, warn);

    expect(await manager.createContext("nodes").createContext("peer1").createContext("endpoints").contexts()).toEqual([]);
  });

  it("leaves a node without a peer address alone", async () => {
    await seedFabrics(manager, 1);
    await seedPeer(manager, "peer1");

    expect(await pruneStalePeers(manager, warn)).toEqual([]);
    expect(await peers(manager)).toEqual(["peer1"]);
  });

  it("leaves a node whose peer address cannot be read alone", async () => {
    await seedFabrics(manager, 1);
    await seedPeer(manager, "peer1", "not-an-address");

    expect(await pruneStalePeers(manager, warn)).toEqual([]);
    expect(await peers(manager)).toEqual(["peer1"]);
  });

  it("does not touch the server node's own state", async () => {
    await seedFabrics(manager, 1);
    await manager.createContext("root").createContext("parts").set("x", 1);
    await seedPeer(manager, "peer1", { fabricIndex: 9, nodeId: 5n });

    await pruneStalePeers(manager, warn);

    expect(await manager.createContext("root").createContext("parts").get("x")).toBe(1);
    expect(await manager.createContext("fabrics").get("fabrics")).toEqual([{ fabricIndex: 1 }]);
  });

  it("is idempotent", async () => {
    await seedPeer(manager, "peer1", { fabricIndex: 9, nodeId: 5n });

    expect(await pruneStalePeers(manager, warn)).toHaveLength(1);
    expect(await pruneStalePeers(manager, warn)).toEqual([]);
    expect(warn).toHaveBeenCalledTimes(1);
  });

  it("prunes nothing when the fabric table cannot be read", async () => {
    await manager.createContext("fabrics").set("fabrics", "garbled");
    await seedPeer(manager, "peer1", { fabricIndex: 1, nodeId: 5n });

    expect(await pruneStalePeers(manager, warn)).toEqual([]);
    expect(await peers(manager)).toEqual(["peer1"]);
  });
});
