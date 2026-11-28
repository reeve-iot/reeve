import { describe, expect, it } from "vitest";

import { outletMapper } from "../src/matter/clusters/outletMapper.js";
import { channelRef } from "../src/matter/identifiers.js";
import type {
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";

const DEVICE_ID = "22220000-2222-3333-4444-555566667777";

function cap(key: string, extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind: "Toggle", controllable: true, label: key, ...extra, isCritical: extra.isCritical ?? false };
}
function descriptor(caps: CapabilityAvailability[]): CapabilityAvailabilityDescriptor {
  return { deviceType: "Outlet", capabilities: caps };
}
function device(caps: CapabilityAvailability[]): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Outlet",
    deviceType: "Outlet",
    availability: "Online",
    availabilityDescriptor: descriptor(caps),
  };
}

describe("OutletMapper.matterEndpoints", () => {
  it("two-gang outlet → two channel endpoints", () => {
    const plans = outletMapper.matterEndpoints(
      device([{ ...cap("outlet.channels", { kind: "Channel" }), channels: [
        { number: 0, label: "Left", controllable: true },
        { number: 1, label: "Right", controllable: true },
      ] }]),
    );
    expect(plans).toHaveLength(2);
    expect(plans.map((p) => p.member.index)).toEqual([0, 1]);
  });

  it("metered gang (channel 0) seeds the electrical clusters, non-metered gangs do not", () => {
    const plans = outletMapper.matterEndpoints(
      device([
        { ...cap("outlet.channels", { kind: "Channel" }), channels: [
          { number: 0, label: "Left", controllable: true },
          { number: 1, label: "Right", controllable: true },
        ] },
        cap("outlet.power.power", { kind: "Number", unit: "watt" }),
      ]),
    );
    expect(plans[0]!.defaults).toHaveProperty("electricalPowerMeasurement");
    expect(plans[1]!.defaults).not.toHaveProperty("electricalPowerMeasurement");
  });
});

describe("OutletMapper.stateToAttributes — Direction A (electrical ×1000)", () => {
  const d = descriptor([
    cap("outlet.channels[0].isOn"),
    cap("outlet.power.power", { kind: "Number", unit: "watt" }),
    cap("outlet.power.voltage", { kind: "Number", unit: "volt" }),
    cap("outlet.power.current", { kind: "Number", unit: "ampere" }),
    cap("outlet.power.energy", { kind: "Number", unit: "watt_hour" }),
  ]);

  it("power 60 W → activePower 60000 mW (×1000, BigInt)", () => {
    const { set } = outletMapper.stateToAttributes(
      channelRef(DEVICE_ID, 0),
      { "outlet.power.power": { kind: "Number", number: 60 } },
      d,
    );
    expect((set as { electricalPowerMeasurement: { activePower: bigint } }).electricalPowerMeasurement.activePower).toBe(60000n);
  });

  it("voltage 230 V → rmsVoltage 230000 mV; current 2 A → activeCurrent 2000 mA", () => {
    const { set } = outletMapper.stateToAttributes(
      channelRef(DEVICE_ID, 0),
      {
        "outlet.power.voltage": { kind: "Number", number: 230 },
        "outlet.power.current": { kind: "Number", number: 2 },
      },
      d,
    );
    const epm = (set as { electricalPowerMeasurement: { rmsVoltage: bigint; activeCurrent: bigint } }).electricalPowerMeasurement;
    expect(epm.rmsVoltage).toBe(230000n);
    expect(epm.activeCurrent).toBe(2000n);
  });

  it("energy 1500 Wh → cumulativeEnergyImported.energy 1_500_000 mWh", () => {
    const { set } = outletMapper.stateToAttributes(
      channelRef(DEVICE_ID, 0),
      { "outlet.power.energy": { kind: "Number", number: 1500 } },
      d,
    );
    const eem = (set as { electricalEnergyMeasurement: { cumulativeEnergyImported: { energy: bigint } } }).electricalEnergyMeasurement;
    expect(eem.cumulativeEnergyImported.energy).toBe(1_500_000n);
  });

  it("metering only reconciles on the metered (first) gang, not on gang 1", () => {
    const dd = descriptor([
      cap("outlet.channels[0].isOn"),
      cap("outlet.channels[1].isOn"),
      cap("outlet.power.power", { kind: "Number", unit: "watt" }),
    ]);
    const { set } = outletMapper.stateToAttributes(
      channelRef(DEVICE_ID, 1),
      { "outlet.power.power": { kind: "Number", number: 60 } },
      dd,
    );
    expect(set).not.toHaveProperty("electricalPowerMeasurement");
  });

  it("indicatorMode is not composed onto an Outlet endpoint", () => {
    const plans = outletMapper.matterEndpoints(
      device([
        cap("outlet.channels[0].isOn"),
        cap("outlet.indicatorMode", { kind: "OpenEnum", allowedTokens: ["off", "on", "auto"] }),
      ]),
    );
    expect(plans[0]!.defaults).not.toHaveProperty("modeSelect");
  });

  it("indicatorMode state is not projected onto Matter", () => {
    const dd = descriptor([
      cap("outlet.channels[0].isOn"),
      cap("outlet.indicatorMode", { kind: "OpenEnum", allowedTokens: ["off", "on", "auto"] }),
    ]);
    const { set } = outletMapper.stateToAttributes(
      channelRef(DEVICE_ID, 0),
      { "outlet.indicatorMode": { kind: "OpenEnum", text: "auto" } },
      dd,
    );
    expect(set).toEqual({});
  });

  it("backlight/childLock ride Reeve Raw on channel 0", () => {
    const dd = descriptor([cap("outlet.channels[0].isOn"), cap("outlet.backlight"), cap("outlet.childLock", { kind: "Enum" })]);
    const { set } = outletMapper.stateToAttributes(
      channelRef(DEVICE_ID, 0),
      {
        "outlet.backlight": { kind: "Toggle", toggle: false },
        "outlet.childLock": { kind: "Enum", text: "unlocked" },
      },
      dd,
    );
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "backlight", value: "off" });
    expect(entries).toContainEqual({ key: "childLock", value: "unlocked" });
  });
});
