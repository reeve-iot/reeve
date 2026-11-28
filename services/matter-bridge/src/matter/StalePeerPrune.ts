import type { Environment } from "@matter/main";
import { StorageService, type StorageManager } from "@matter/general";

export interface StalePeer {
  readonly nodeId: string;
  readonly fabricIndex: number;
}

export async function pruneStalePeers(
  manager: StorageManager,
  warn: (message: string, details: StalePeer) => void = defaultWarn,
): Promise<StalePeer[]> {
  const fabricIndexes = await persistedFabricIndexes(manager);
  if (fabricIndexes === undefined) {
    return [];
  }

  const nodes = manager.createContext("nodes");
  const pruned: StalePeer[] = [];
  for (const nodeId of await nodes.contexts()) {
    const fabricIndex = await peerFabricIndex(nodes.createContext(nodeId));
    if (fabricIndex === undefined || fabricIndexes.has(fabricIndex)) {
      continue;
    }
    await nodes.createContext(nodeId).clearAll();
    const stale = { nodeId, fabricIndex };
    pruned.push(stale);
    warn("[matter-bridge] bridge.stale_peer_pruned", stale);
  }
  return pruned;
}

export async function pruneStalePeersInStorage(
  environment: Environment,
  namespace: string,
  warn?: (message: string, details: StalePeer) => void,
): Promise<StalePeer[]> {
  const service = environment.get(StorageService);
  if (!service.isConfigured) {
    return [];
  }
  const manager = await service.open(namespace);
  try {
    return await pruneStalePeers(manager, warn);
  } finally {
    await manager.close();
  }
}

async function persistedFabricIndexes(manager: StorageManager): Promise<Set<number> | undefined> {
  try {
    const fabrics = await manager.createContext("fabrics").get<Array<{ fabricIndex?: unknown }>>("fabrics", []);
    return new Set(fabrics.map((fabric) => fabric.fabricIndex).filter((index): index is number => typeof index === "number"));
  } catch (error) {
    console.warn("[matter-bridge] bridge.stale_peer_prune_skipped", {
      reason: error instanceof Error ? error.message : String(error),
    });
    return undefined;
  }
}

async function peerFabricIndex(node: ReturnType<StorageManager["createContext"]>): Promise<number | undefined> {
  try {
    const commissioning = node.createContext("endpoints").createContext("0").createContext("commissioning");
    const address = await commissioning.get<{ fabricIndex?: unknown } | null>("peerAddress", null);
    return typeof address?.fabricIndex === "number" ? address.fabricIndex : undefined;
  } catch {
    return undefined;
  }
}

function defaultWarn(message: string, details: StalePeer): void {
  console.warn(message, details);
}
