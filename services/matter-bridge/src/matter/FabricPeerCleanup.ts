import type { ServerNode } from "@matter/main";
import { FabricManager, PeerSet } from "@matter/protocol";

import { installCameraFabricCleanup } from "./clusters/cameraWebRtc.js";

export interface PeerNodeLike {
  readonly id: string;
  readonly peerAddress?: { readonly fabricIndex: number };
  delete(): Promise<void>;
}

export interface ProtocolPeerLike {
  readonly address: { readonly fabricIndex: number; readonly nodeId: bigint };
  delete(): Promise<void>;
}

export async function deletePeersOfFabric(peers: Iterable<PeerNodeLike>, fabricIndex: number): Promise<void> {
  for (const peer of [...peers]) {
    if (peer.peerAddress?.fabricIndex !== fabricIndex) {
      continue;
    }
    try {
      await peer.delete();
    } catch (error) {
      console.warn("[matter-bridge] bridge.fabric_peer_cleanup_failed", {
        nodeId: peer.id,
        fabricIndex,
        error: error instanceof Error ? error.message : String(error),
      });
    }
  }
}

export async function dropProtocolPeersOfFabric(peers: Iterable<ProtocolPeerLike>, fabricIndex: number): Promise<void> {
  for (const peer of [...peers]) {
    if (peer.address.fabricIndex !== fabricIndex) {
      continue;
    }
    try {
      await peer.delete();
    } catch (error) {
      console.warn("[matter-bridge] bridge.fabric_peer_cleanup_failed", {
        nodeId: String(peer.address.nodeId),
        fabricIndex,
        error: error instanceof Error ? error.message : String(error),
      });
    }
  }
}

export function installFabricPeerCleanup(server: ServerNode): () => void {
  const fabrics = server.env.get(FabricManager);
  const stopCameraCleanup = installCameraFabricCleanup(fabrics);
  const onDeleted = async (fabric: { readonly fabricIndex: number }) => {
    try {
      await deletePeersOfFabric(server.peers as unknown as Iterable<PeerNodeLike>, fabric.fabricIndex);
    } catch (error) {
      console.warn("[matter-bridge] bridge.fabric_peer_cleanup_failed", {
        fabricIndex: fabric.fabricIndex,
        error: error instanceof Error ? error.message : String(error),
      });
    }
    try {
      await dropProtocolPeersOfFabric(server.env.get(PeerSet) as unknown as Iterable<ProtocolPeerLike>, fabric.fabricIndex);
    } catch (error) {
      console.warn("[matter-bridge] bridge.fabric_peer_cleanup_failed", {
        fabricIndex: fabric.fabricIndex,
        error: error instanceof Error ? error.message : String(error),
      });
    }
  };
  fabrics.events.deleted.on(onDeleted);
  return () => {
    stopCameraCleanup();
    fabrics.events.deleted.off(onDeleted);
  };
}
