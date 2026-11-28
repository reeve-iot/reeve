import { describe, expect, it } from "vitest";

import { coverMapper, coverPositionToMatter, matterToCoverPosition } from "../src/matter/clusters/coverMapper.js";
import { singleRef } from "../src/matter/identifiers.js";
import type {
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";

const DEVICE_ID = "55550000-2222-3333-4444-555566667777";

function cap(key: string, extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind: "Number", controllable: true, label: key, ...extra, isCritical: extra.isCritical ?? false };
}
function descriptor(caps: CapabilityAvailability[]): CapabilityAvailabilityDescriptor {
  return { deviceType: "Cover", capabilities: caps };
}
function device(caps: CapabilityAvailability[]): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Blind",
    deviceType: "Cover",
    availability: "Online",
    availabilityDescriptor: descriptor(caps),
  };
}

describe("Cover position polarity (matter = (100 − canonical) × 100)", () => {
  it("canonical 100% open → matter 0; canonical 0% closed → matter 10000", () => {
    expect(coverPositionToMatter(100)).toBe(0);
    expect(coverPositionToMatter(0)).toBe(10000);
    expect(coverPositionToMatter(30)).toBe(7000);
  });
  it("round-trips", () => {
    for (const c of [0, 25, 50, 75, 100]) {
      expect(matterToCoverPosition(coverPositionToMatter(c))).toBe(c);
    }
  });
});

describe("CoverMapper.matterEndpoints", () => {
  it("one WindowCovering endpoint; battery composes PowerSource", () => {
    const plans = coverMapper.matterEndpoints(device([cap("cover.position"), cap("cover.batteryLow", { kind: "Toggle" })]));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member).toEqual(singleRef(DEVICE_ID));
    expect(plans[0]!.defaults).toHaveProperty("powerSource");
  });
});

describe("CoverMapper.stateToAttributes — Direction A", () => {
  it("position 30% (canonical open-fraction) → currentPositionLiftPercent100ths 7000", () => {
    const d = descriptor([cap("cover.position")]);
    const { set } = coverMapper.stateToAttributes(singleRef(DEVICE_ID), { "cover.position": { kind: "Number", number: 30 } }, d);
    expect((set as { windowCovering: { currentPositionLiftPercent100ths: number } }).windowCovering.currentPositionLiftPercent100ths).toBe(7000);
  });

  it("tiltPercent uses the same inversion; tiltAngle without a range → Reeve Raw", () => {
    const dPct = descriptor([cap("cover.position"), cap("cover.tiltPercent")]);
    const pct = coverMapper.stateToAttributes(singleRef(DEVICE_ID), { "cover.tiltPercent": { kind: "Number", number: 20 } }, dPct);
    expect((pct.set as { windowCovering: { currentPositionTiltPercent100ths: number } }).windowCovering.currentPositionTiltPercent100ths).toBe(8000);

    const dAngle = descriptor([cap("cover.position"), cap("cover.tiltAngle", { unit: "degree" })]);
    const ang = coverMapper.stateToAttributes(singleRef(DEVICE_ID), { "cover.tiltAngle": { kind: "Number", number: 45 } }, dAngle);
    const entries = (ang.set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "tiltAngle", value: "45" });
  });

  it("tiltAngle WITH a declared range linear-maps angle→tilt percent (then inverted)", () => {
    const d = descriptor([cap("cover.position"), cap("cover.tiltAngle", { unit: "degree", min: 0, max: 90 })]);
    const { set } = coverMapper.stateToAttributes(singleRef(DEVICE_ID), { "cover.tiltAngle": { kind: "Number", number: 45 } }, d);
    expect((set as { windowCovering: { currentPositionTiltPercent100ths: number } }).windowCovering.currentPositionTiltPercent100ths).toBe(5000);
  });

  it("state 'opening' → OperationalStatus.global = 1 (opening)", () => {
    const d = descriptor([cap("cover.position"), cap("cover.state", { kind: "Enum" })]);
    const { set } = coverMapper.stateToAttributes(singleRef(DEVICE_ID), { "cover.state": { kind: "Enum", text: "opening" } }, d);
    expect((set as { windowCovering: { operationalStatus: { global: number } } }).windowCovering.operationalStatus.global).toBe(1);
  });

  it("deviceClass garage → WindowCovering.type set + raw deviceClass=garage relabel", () => {
    const d = descriptor([cap("cover.position"), cap("cover.deviceClass", { kind: "Enum" })]);
    const { set } = coverMapper.stateToAttributes(singleRef(DEVICE_ID), { "cover.deviceClass": { kind: "Enum", text: "garage" } }, d);
    expect((set as { windowCovering: { type: number } }).windowCovering).toHaveProperty("type");
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "deviceClass", value: "garage" });
  });
});
