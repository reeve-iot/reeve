import type {
  MatterBridgeCommissioningState,
  MatterBridgeFabricDescriptor,
  MatterBridgeFabricEvent,
  MatterBridgeFabricList,
} from "../protocol/index.js";
import { ecosystemNameForVendorId } from "./ecosystems.js";

export interface ExposedFabric {
  readonly fabricIndex: number;
  readonly rootVendorId: number;
  readonly nodeId: string | bigint | number;
  readonly label?: string;
}

export interface OpenWindow {
  readonly kind: "initial" | "enhanced";
  readonly qrPairingCode: string;
  readonly manualPairingCode: string;
  readonly expiresAt: Date;
}

export interface CommissioningStateInput {
  readonly commissioned: boolean;
  readonly vendorId: number;
  readonly productId: number;
  readonly window?: OpenWindow;
}

export function computeCommissioningState(
  input: CommissioningStateInput,
): MatterBridgeCommissioningState {
  const base: MatterBridgeCommissioningState = {
    commissioned: input.commissioned,
    windowOpen: input.window !== undefined,
    vendorId: input.vendorId,
    productId: input.productId,
  };
  if (input.window === undefined) {
    return base;
  }
  return {
    ...base,
    windowKind: input.window.kind,
    qrCodePayload: input.window.qrPairingCode,
    manualPairingCode: input.window.manualPairingCode,
    windowExpiresAtUtc: input.window.expiresAt.toISOString(),
  };
}

export function fabricDescriptor(fabric: ExposedFabric): MatterBridgeFabricDescriptor {
  const descriptor: MatterBridgeFabricDescriptor = {
    fabricIndex: fabric.fabricIndex,
    rootVendorId: fabric.rootVendorId,
    nodeId: String(fabric.nodeId),
    label:
      fabric.label !== undefined && fabric.label.length > 0
        ? fabric.label
        : ecosystemNameForVendorId(fabric.rootVendorId),
  };
  return descriptor;
}

export function computeFabricList(fabrics: readonly ExposedFabric[]): MatterBridgeFabricList {
  const sorted = [...fabrics].sort((a, b) => a.fabricIndex - b.fabricIndex);
  return { fabrics: sorted.map(fabricDescriptor) };
}

export function fabricEvent(
  change: "added" | "removed",
  fabric: ExposedFabric,
  when: Date = new Date(),
): MatterBridgeFabricEvent {
  return {
    change,
    fabric: fabricDescriptor(fabric),
    timestampUtc: when.toISOString(),
  };
}
