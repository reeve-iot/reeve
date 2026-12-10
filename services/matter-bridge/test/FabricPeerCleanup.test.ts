import { afterEach, describe, expect, it, vi } from "vitest";

import {
  deletePeersOfFabric,
  dropProtocolPeersOfFabric,
  type PeerNodeLike,
  type ProtocolPeerLike,
} from "../src/matter/FabricPeerCleanup.js";

function peer(id: string, fabricIndex: number | undefined, remove: () => Promise<void> = async () => {}) {
  const deleted = vi.fn(remove);
  const node: PeerNodeLike = {
    id,
    ...(fabricIndex === undefined ? {} : { peerAddress: { fabricIndex } }),
    delete: deleted,
  };
  return { node, deleted };
}

describe("deletePeersOfFabric", () => {
  afterEach(() => vi.restoreAllMocks());

  it("deletes the client nodes of the removed fabric and leaves the others", async () => {
    const gone = peer("peer1", 4);
    const alsoGone = peer("peer2", 4);
    const kept = peer("peer3", 2);
    const uncommissioned = peer("peer4", undefined);

    await deletePeersOfFabric([gone.node, kept.node, alsoGone.node, uncommissioned.node], 4);

    expect(gone.deleted).toHaveBeenCalledTimes(1);
    expect(alsoGone.deleted).toHaveBeenCalledTimes(1);
    expect(kept.deleted).not.toHaveBeenCalled();
    expect(uncommissioned.deleted).not.toHaveBeenCalled();
  });

  it("logs a node that cannot be deleted and still deletes the rest", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const broken = peer("peer1", 4, async () => {
      throw new Error("crashed");
    });
    const next = peer("peer2", 4);

    await expect(deletePeersOfFabric([broken.node, next.node], 4)).resolves.toBeUndefined();

    expect(next.deleted).toHaveBeenCalledTimes(1);
    expect(warn).toHaveBeenCalledWith(
      "[matter-bridge] bridge.fabric_peer_cleanup_failed",
      expect.objectContaining({ nodeId: "peer1", fabricIndex: 4, error: "crashed" }),
    );
  });

  it("tolerates a collection that is mutated while nodes are deleted", async () => {
    const list: PeerNodeLike[] = [];
    const first = peer("peer1", 4, async () => {
      list.splice(0, 1);
    });
    const second = peer("peer2", 4);
    list.push(first.node, second.node);

    await deletePeersOfFabric(list, 4);

    expect(second.deleted).toHaveBeenCalledTimes(1);
  });
});

describe("dropProtocolPeersOfFabric", () => {
  afterEach(() => vi.restoreAllMocks());

  function protocolPeer(fabricIndex: number, remove: () => Promise<void> = async () => {}) {
    const deleted = vi.fn(remove);
    const peer: ProtocolPeerLike = { address: { fabricIndex, nodeId: 1n }, delete: deleted };
    return { peer, deleted };
  }

  it("drops the peers of the removed fabric and keeps the others", async () => {
    const gone = protocolPeer(3);
    const kept = protocolPeer(1);

    await dropProtocolPeersOfFabric([gone.peer, kept.peer], 3);

    expect(gone.deleted).toHaveBeenCalledTimes(1);
    expect(kept.deleted).not.toHaveBeenCalled();
  });

  it("logs a peer that cannot be dropped and still drops the rest", async () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const broken = protocolPeer(3, async () => {
      throw new Error("closing");
    });
    const next = protocolPeer(3);

    await expect(dropProtocolPeersOfFabric([broken.peer, next.peer], 3)).resolves.toBeUndefined();

    expect(next.deleted).toHaveBeenCalledTimes(1);
    expect(warn).toHaveBeenCalledWith(
      "[matter-bridge] bridge.fabric_peer_cleanup_failed",
      expect.objectContaining({ fabricIndex: 3, error: "closing" }),
    );
  });

  it("tolerates a set that drops peers while it is walked", async () => {
    const list: ProtocolPeerLike[] = [];
    const first = protocolPeer(3, async () => {
      list.splice(0, 1);
    });
    const second = protocolPeer(3);
    list.push(first.peer, second.peer);

    await dropProtocolPeersOfFabric(list, 3);

    expect(second.deleted).toHaveBeenCalledTimes(1);
  });
});
