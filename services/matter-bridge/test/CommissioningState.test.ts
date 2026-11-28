import { describe, expect, it } from "vitest";

import { ecosystemNameForVendorId } from "../src/health/ecosystems.js";
import {
  computeCommissioningState,
  computeFabricList,
  type ExposedFabric,
} from "../src/health/CommissioningState.js";
import { FabricObserver } from "../src/matter/FabricObserver.js";

const fabric = (fabricIndex: number, rootVendorId: number, label?: string): ExposedFabric => ({
  fabricIndex,
  rootVendorId,
  nodeId: BigInt(1000 + fabricIndex),
  ...(label !== undefined ? { label } : {}),
});

describe("ecosystem vendor-ID table", () => {
  it("maps the known commissioner VIDs to ecosystem names", () => {
    expect(ecosystemNameForVendorId(0x1349)).toBe("Apple");
    expect(ecosystemNameForVendorId(0x6006)).toBe("Google");
    expect(ecosystemNameForVendorId(0x1217)).toBe("Amazon");
    expect(ecosystemNameForVendorId(0x1310)).toBe("Home Assistant");
    expect(ecosystemNameForVendorId(0x1015)).toBe("SmartThings");
  });

  it("formats an unknown VID as 'Vendor 0xXXXX' (uppercase, zero-padded)", () => {
    expect(ecosystemNameForVendorId(0x0abc)).toBe("Vendor 0x0ABC");
    expect(ecosystemNameForVendorId(0xfff1)).toBe("Vendor 0xFFF1");
    expect(ecosystemNameForVendorId(1)).toBe("Vendor 0x0001");
  });
});

describe("computeCommissioningState — codes only while a window is open", () => {
  it("OMITS the codes when no window is open", () => {
    const state = computeCommissioningState({
      commissioned: true,
      vendorId: 0xfff1,
      productId: 0x8000,
    });
    expect(state.windowOpen).toBe(false);
    expect(state.commissioned).toBe(true);
    expect(state.qrCodePayload).toBeUndefined();
    expect(state.manualPairingCode).toBeUndefined();
    expect(state.windowExpiresAtUtc).toBeUndefined();
    expect(state.windowKind).toBeUndefined();
  });

  it("INCLUDES the fresh codes + kind + expiry while a window is open", () => {
    const expiresAt = new Date("2026-06-29T01:00:00.000Z");
    const state = computeCommissioningState({
      commissioned: false,
      vendorId: 0xfff1,
      productId: 0x8000,
      window: {
        kind: "initial",
        qrPairingCode: "MT:ABC123",
        manualPairingCode: "12345678901",
        expiresAt,
      },
    });
    expect(state.windowOpen).toBe(true);
    expect(state.windowKind).toBe("initial");
    expect(state.qrCodePayload).toBe("MT:ABC123");
    expect(state.manualPairingCode).toBe("12345678901");
    expect(state.windowExpiresAtUtc).toBe(expiresAt.toISOString());
  });
});

describe("computeFabricList", () => {
  it("maps VID→ecosystem label, stringifies nodeId, sorts by index", () => {
    const list = computeFabricList([fabric(2, 0x6006), fabric(1, 0x1349)]);
    expect(list.fabrics.map((f) => f.fabricIndex)).toEqual([1, 2]);
    expect(list.fabrics[0]).toMatchObject({ fabricIndex: 1, rootVendorId: 0x1349, label: "Apple", nodeId: "1001" });
    expect(list.fabrics[1]!.label).toBe("Google");
  });

  it("prefers an explicit commissioner label over the ecosystem name", () => {
    const list = computeFabricList([fabric(1, 0x1349, "Living Room Hub")]);
    expect(list.fabrics[0]!.label).toBe("Living Room Hub");
  });
});

describe("FabricObserver — add/remove diff", () => {
  it("seed emits no events and records the baseline", () => {
    const observer = new FabricObserver();
    const list = observer.seed([fabric(1, 0x1349)]);
    expect(list.fabrics).toHaveLength(1);
    expect(observer.knownIndices).toEqual([1]);
  });

  it("emits 'added' for a new fabric", () => {
    const observer = new FabricObserver();
    observer.seed([]);
    const { events, list } = observer.reconcile([fabric(1, 0x6006)]);
    expect(events.map((e) => e.change)).toEqual(["added"]);
    expect(events[0]!.fabric.label).toBe("Google");
    expect(list.fabrics).toHaveLength(1);
  });

  it("emits 'removed' using the PRIOR descriptor (the fabric is gone from state)", () => {
    const observer = new FabricObserver();
    observer.seed([fabric(1, 0x1349), fabric(2, 0x6006)]);
    const { events } = observer.reconcile([fabric(1, 0x1349)]);
    expect(events).toHaveLength(1);
    expect(events[0]).toMatchObject({ change: "removed" });
    expect(events[0]!.fabric).toMatchObject({ fabricIndex: 2, label: "Google" });
  });

  it("is idempotent — reconciling the same snapshot twice yields no events the 2nd time", () => {
    const observer = new FabricObserver();
    observer.seed([fabric(1, 0x1349)]);
    observer.reconcile([fabric(1, 0x1349), fabric(2, 0x6006)]);
    const second = observer.reconcile([fabric(1, 0x1349), fabric(2, 0x6006)]);
    expect(second.events).toHaveLength(0);
  });
});
