import { describe, expect, it } from "vitest";

import { fanMapper, fanModeToMatter, matterToFanMode } from "../src/matter/clusters/fanMapper.js";
import { singleRef } from "../src/matter/identifiers.js";
import type {
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";

const DEVICE_ID = "77770000-2222-3333-4444-555566667777";

function cap(key: string, kind: CapabilityAvailability["kind"], extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind, controllable: true, label: key, ...extra, isCritical: extra.isCritical ?? false };
}
function descriptor(caps: CapabilityAvailability[]): CapabilityAvailabilityDescriptor {
  return { deviceType: "Fan", capabilities: caps };
}
function device(caps: CapabilityAvailability[]): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Ceiling Fan",
    deviceType: "Fan",
    availability: "Online",
    availabilityDescriptor: descriptor(caps),
  };
}

describe("fanMode mapping", () => {
  it("stopped→0, low→1, medium→2, high→3, auto→5", () => {
    expect(fanModeToMatter("stopped")).toBe(0);
    expect(fanModeToMatter("low")).toBe(1);
    expect(fanModeToMatter("medium")).toBe(2);
    expect(fanModeToMatter("high")).toBe(3);
    expect(fanModeToMatter("auto")).toBe(5);
  });
  it("inverse: 3→high, 5→auto, 4(On)→high", () => {
    expect(matterToFanMode(3)).toBe("high");
    expect(matterToFanMode(5)).toBe("auto");
    expect(matterToFanMode(4)).toBe("high");
  });
});

describe("FanMapper.matterEndpoints", () => {
  it("one Fan endpoint (FanControl + OnOff); battery composes PowerSource", () => {
    const plans = fanMapper.matterEndpoints(device([cap("fan.isOn", "Toggle"), cap("fan.batteryLow", "Toggle")]));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member).toEqual(singleRef(DEVICE_ID));
    expect(plans[0]!.defaults).toHaveProperty("powerSource");
  });
});

describe("FanMapper.stateToAttributes — Direction A", () => {
  it("isOn false → onOff false AND fanMode Off", () => {
    const d = descriptor([cap("fan.isOn", "Toggle"), cap("fan.fanMode", "Enum")]);
    const { set } = fanMapper.stateToAttributes(singleRef(DEVICE_ID), { "fan.isOn": { kind: "Toggle", toggle: false } }, d);
    expect((set as { onOff: { onOff: boolean } }).onOff.onOff).toBe(false);
    expect((set as { fanControl: { fanMode: number } }).fanControl.fanMode).toBe(0);
  });

  it("percent 75 → percentSetting + percentCurrent 75", () => {
    const d = descriptor([cap("fan.isOn", "Toggle"), cap("fan.percent", "Number")]);
    const { set } = fanMapper.stateToAttributes(singleRef(DEVICE_ID), { "fan.percent": { kind: "Number", number: 75 } }, d);
    const fc = (set as { fanControl: { percentSetting: number; percentCurrent: number } }).fanControl;
    expect(fc.percentSetting).toBe(75);
    expect(fc.percentCurrent).toBe(75);
  });

  it("oscillating → RockSetting.rockLeftRight; direction reverse → AirflowDirection 1", () => {
    const d = descriptor([cap("fan.isOn", "Toggle"), cap("fan.oscillating", "Toggle"), cap("fan.direction", "Enum")]);
    const { set } = fanMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      { "fan.oscillating": { kind: "Toggle", toggle: true }, "fan.direction": { kind: "Enum", text: "reverse" } },
      d,
    );
    expect((set as { fanControl: { rockSetting: { rockLeftRight: boolean } } }).fanControl.rockSetting.rockLeftRight).toBe(true);
    expect((set as { fanControl: { airflowDirection: number } }).fanControl.airflowDirection).toBe(1);
  });

  it("presetMode rides Reeve Raw AND sets ModeSelect currentMode = token index (OpenEnum)", () => {
    const d = descriptor([
      cap("fan.isOn", "Toggle"),
      cap("fan.presetMode", "OpenEnum", { allowedTokens: ["nature", "sleep", "normal"] }),
    ]);
    const { set } = fanMapper.stateToAttributes(singleRef(DEVICE_ID), { "fan.presetMode": { kind: "OpenEnum", text: "sleep" } }, d);
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "presetMode", value: "sleep" });
    expect((set as { modeSelect: { currentMode: number } }).modeSelect.currentMode).toBe(1);
  });
});

describe("FanMapper.matterEndpoints — ModeSelect for presetMode", () => {
  it("a presetMode AllowedTokens list seeds a ModeSelect with those SupportedModes", () => {
    const plans = fanMapper.matterEndpoints(
      device([cap("fan.isOn", "Toggle"), cap("fan.presetMode", "OpenEnum", { allowedTokens: ["nature", "sleep", "normal"] })]),
    );
    expect(plans).toHaveLength(1);
    const ms = (plans[0]!.defaults as { modeSelect: { description: string; supportedModes: Array<{ label: string; mode: number }> } }).modeSelect;
    expect(ms.description).toBe("Preset");
    expect(ms.supportedModes.map((m) => m.label)).toEqual(["nature", "sleep", "normal"]);
    expect(ms.supportedModes.map((m) => m.mode)).toEqual([0, 1, 2]);
  });

  it("no presetMode → no ModeSelect composed", () => {
    const plans = fanMapper.matterEndpoints(device([cap("fan.isOn", "Toggle")]));
    expect(plans[0]!.defaults).not.toHaveProperty("modeSelect");
  });
});
