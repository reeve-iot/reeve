import {
  computeFabricList,
  fabricDescriptor,
  fabricEvent,
  type ExposedFabric,
} from "../health/CommissioningState.js";
import type { MatterBridgeFabricEvent, MatterBridgeFabricList } from "../protocol/index.js";

export interface FabricReconcileResult {
  readonly list: MatterBridgeFabricList;
  readonly events: readonly MatterBridgeFabricEvent[];
}

export class FabricObserver {
  #known = new Map<number, ExposedFabric>();

  seed(fabrics: readonly ExposedFabric[]): MatterBridgeFabricList {
    this.#known = new Map(fabrics.map((f) => [f.fabricIndex, f]));
    return computeFabricList(fabrics);
  }

  get knownIndices(): readonly number[] {
    return [...this.#known.keys()].sort((a, b) => a - b);
  }

  reconcile(fabrics: readonly ExposedFabric[], when: Date = new Date()): FabricReconcileResult {
    const current = new Map(fabrics.map((f) => [f.fabricIndex, f]));
    const events: MatterBridgeFabricEvent[] = [];

    for (const [index, prior] of [...this.#known].sort((a, b) => a[0] - b[0])) {
      if (!current.has(index)) {
        events.push({ change: "removed", fabric: fabricDescriptor(prior), timestampUtc: when.toISOString() });
      }
    }
    for (const [index, fabric] of [...current].sort((a, b) => a[0] - b[0])) {
      if (!this.#known.has(index)) {
        events.push(fabricEvent("added", fabric, when));
      }
    }

    this.#known = current;
    return { list: computeFabricList(fabrics), events };
  }
}
