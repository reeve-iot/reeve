import { describe, expect, it } from "vitest";

import { canUnlatch, lockMapper, lockStateToMatter } from "../src/matter/clusters/lockMapper.js";
import { singleRef } from "../src/matter/identifiers.js";
import type {
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";

const DEVICE_ID = "66660000-2222-3333-4444-555566667777";

function cap(key: string, kind: CapabilityAvailability["kind"], extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind, controllable: true, label: key, ...extra, isCritical: extra.isCritical ?? false };
}
function descriptor(caps: CapabilityAvailability[]): CapabilityAvailabilityDescriptor {
  return { deviceType: "Lock", capabilities: caps };
}
function device(caps: CapabilityAvailability[]): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Front Door",
    deviceType: "Lock",
    availability: "Online",
    availabilityDescriptor: descriptor(caps),
  };
}

describe("lockStateToMatter (jammed/unknown/transitional → NotFullyLocked 0)", () => {
  it("locked→1, unlocked→2, unlatched→3", () => {
    expect(lockStateToMatter("locked")).toBe(1);
    expect(lockStateToMatter("unlocked")).toBe(2);
    expect(lockStateToMatter("unlatched")).toBe(3);
  });
  it("jammed / unknown / locking / unlocking → 0 (NotFullyLocked)", () => {
    for (const t of ["jammed", "unknown", "locking", "unlocking"]) {
      expect(lockStateToMatter(t)).toBe(0);
    }
  });
});

describe("LockMapper.matterEndpoints", () => {
  it("one Door Lock endpoint; doorState adds the DoorPositionSensor feature server", () => {
    const plans = lockMapper.matterEndpoints(device([cap("lock.lockState", "Enum"), cap("lock.doorState", "Enum")]));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member).toEqual(singleRef(DEVICE_ID));
  });
});

describe("LockMapper.stateToAttributes — Direction A", () => {
  it("lockState locked → doorLock.lockState 1", () => {
    const d = descriptor([cap("lock.lockState", "Enum")]);
    const { set } = lockMapper.stateToAttributes(singleRef(DEVICE_ID), { "lock.lockState": { kind: "Enum", text: "locked" } }, d);
    expect((set as { doorLock: { lockState: number } }).doorLock.lockState).toBe(1);
  });

  it("lockState jammed → lockState 0 AND a raw 'jammed' marker (no LockState for jammed)", () => {
    const d = descriptor([cap("lock.lockState", "Enum")]);
    const { set } = lockMapper.stateToAttributes(singleRef(DEVICE_ID), { "lock.lockState": { kind: "Enum", text: "jammed" } }, d);
    expect((set as { doorLock: { lockState: number } }).doorLock.lockState).toBe(0);
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "lockState", value: "jammed" });
  });

  it("batteryLevel 50% → BatPercentRemaining 100 (×2); batteryLow → BatChargeLevel Warning", () => {
    const d = descriptor([cap("lock.lockState", "Enum"), cap("lock.batteryLevel", "Number"), cap("lock.batteryLow", "Toggle")]);
    const { set } = lockMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      { "lock.batteryLevel": { kind: "Number", number: 50 }, "lock.batteryLow": { kind: "Toggle", toggle: true } },
      d,
    );
    const ps = (set as { powerSource: { batPercentRemaining: number; batChargeLevel: number } }).powerSource;
    expect(ps.batPercentRemaining).toBe(100);
    expect(ps.batChargeLevel).toBe(1);
  });

  it("doorState ajar → DoorState 5; changedBy → Reeve Raw", () => {
    const d = descriptor([cap("lock.lockState", "Enum"), cap("lock.doorState", "Enum"), cap("lock.changedBy", "Text")]);
    const { set } = lockMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      { "lock.doorState": { kind: "Enum", text: "ajar" }, "lock.changedBy": { kind: "Text", text: "keypad" } },
      d,
    );
    expect((set as { doorLock: { doorState: number } }).doorLock.doorState).toBe(5);
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "changedBy", value: "keypad" });
  });
});

describe("canUnlatch (whether the bridge composes the Unbolting feature)", () => {
  const withTokens = (allowedTokens?: string[]) => descriptor([cap("lock.lockState", "Enum", allowedTokens ? { allowedTokens } : {})]);

  it("a lock that declares unlatched among narrowed tokens can unlatch", () => {
    expect(canUnlatch(withTokens(["locked", "unlocked", "unlatched", "jammed"]))).toBe(true);
  });

  it("a lock without unlatched, or with no token list, cannot", () => {
    expect(canUnlatch(withTokens(["locked", "unlocked", "jammed"]))).toBe(false);
    expect(canUnlatch(withTokens())).toBe(false);
  });

  it("the whole canonical set is the host's un-narrowed fallback and does not mean the lock can unlatch", () => {
    expect(canUnlatch(withTokens(["locked", "unlocked", "jammed", "unknown", "locking", "unlocking", "unlatched"]))).toBe(false);
  });
});
