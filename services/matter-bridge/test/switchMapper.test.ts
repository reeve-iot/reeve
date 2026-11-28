import { describe, expect, it } from "vitest";

import { switchMapper } from "../src/matter/clusters/switchMapper.js";
import { channelRef } from "../src/matter/identifiers.js";
import { endpointIdFor } from "../src/matter/identifiers.js";
import type {
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";

const DEVICE_ID = "11110000-2222-3333-4444-555566667777";

function cap(key: string, extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind: "Toggle", controllable: true, label: key, ...extra, isCritical: extra.isCritical ?? false };
}

function descriptor(caps: CapabilityAvailability[]): CapabilityAvailabilityDescriptor {
  return { deviceType: "Switch", capabilities: caps };
}

function device(caps: CapabilityAvailability[]): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Switch",
    deviceType: "Switch",
    availability: "Online",
    availabilityDescriptor: descriptor(caps),
  };
}

describe("SwitchMapper.matterEndpoints — device-type selection + gang fan-out", () => {
  it("single-gang switch → ONE mounted-control endpoint", () => {
    const plans = switchMapper.matterEndpoints(device([{ ...cap("switch.channels", { kind: "Channel" }), channels: [
      { number: 0, label: "State", controllable: true },
    ] }]));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member).toEqual(channelRef(DEVICE_ID, 0));
  });

  it("a single-gang switch keeps the DEVICE name, not the channel label", () => {
    const d = device([
      { ...cap("switch.channels", { kind: "Channel" }), channelLabels: [{ index: 1, label: "State" }] },
    ]);
    const plans = switchMapper.matterEndpoints(d);
    expect(plans).toHaveLength(1);
    expect(plans[0]!.label).toBeUndefined();
  });

  it("a multi-gang switch qualifies each gang WITH the device name", () => {
    const d = device([
      {
        ...cap("switch.channels", { kind: "Channel" }),
        channelLabels: [
          { index: 1, label: "Left" },
          { index: 2, label: "Right" },
        ],
      },
    ]);
    const plans = switchMapper.matterEndpoints(d);
    expect(plans.map((p) => p.label)).toEqual(["Switch Left", "Switch Right"]);
  });

  it("a gang label that already repeats the device name is not doubled up", () => {
    const d = device([
      {
        ...cap("switch.channels", { kind: "Channel" }),
        channelLabels: [
          { index: 1, label: "Switch Left" },
          { index: 2, label: "Switch Right" },
        ],
      },
    ]);
    const plans = switchMapper.matterEndpoints(d);
    expect(plans.map((p) => p.label)).toEqual(["Switch Left", "Switch Right"]);
  });

  it("declared sparse gang numbers create channel endpoints in declaration order", () => {
    const plans = switchMapper.matterEndpoints(
      device([
        { ...cap("switch.channels", { kind: "Channel" }), channels: [
          { number: 2, label: "Left", controllable: true },
          { number: 9, label: "Right", controllable: true },
        ] },
      ]),
    );
    expect(plans.map((p) => p.member.index)).toEqual([2, 9]);
  });

  it("declarations are authoritative, preserve declaration order, and retain channel numbers in endpoint identity", () => {
    const d = device([{ ...cap("switch.channels", { kind: "Channel" }), channels: [
      { number: 12, sourceId: "x", label: "Right", controllable: false },
      { number: 4, sourceId: "y", label: "Left", controllable: true },
    ], channelLabels: [{ index: 7, label: "Stale channel label" }] }]);
    const plans = switchMapper.matterEndpoints(d);
    expect(plans.map((plan) => plan.member.index)).toEqual([12, 4]);
    expect(plans.map((plan) => plan.label)).toEqual(["Switch Right", "Switch Left"]);
    expect(plans.map((plan) => endpointIdFor(plan.member))).toEqual([
      endpointIdFor(channelRef(DEVICE_ID, 12)), endpointIdFor(channelRef(DEVICE_ID, 4)),
    ]);
  });

  it("duplicate declared channel numbers keep only the first declaration", () => {
    const plans = switchMapper.matterEndpoints(device([
      { ...cap("switch.channels", { kind: "Channel" }), channels: [
        { number: 4, label: "First", controllable: true },
        { number: 4, label: "Duplicate", controllable: false },
        { number: 9, label: "Other", controllable: true },
      ] },
    ]));
    expect(plans.map((plan) => plan.member.index)).toEqual([4, 9]);
    expect(plans.map((plan) => plan.label)).toEqual(["Switch First", "Switch Other"]);
  });

  it("declared driver-assigned numbers 1 and 2 retain their endpoint identities", () => {
    const d = device([{ ...cap("switch.channels", { kind: "Channel" }), channels: [
      { number: 1, sourceId: "a", label: "Left", controllable: true },
      { number: 2, sourceId: "b", label: "Right", controllable: true },
    ] }]);
    const plans = switchMapper.matterEndpoints(d);
    expect(plans.map((plan) => endpointIdFor(plan.member))).toEqual([
      endpointIdFor(channelRef(DEVICE_ID, 1)), endpointIdFor(channelRef(DEVICE_ID, 2)),
    ]);
  });

  it("falls back to labels and preserves the existing 0..n-1 endpoint identities", () => {
    const d = device([{ ...cap("switch.channels", { kind: "Channel" }), channelLabels: [
      { index: 0, label: "Left" }, { index: 1, label: "Right" },
    ] }]);
    const plans = switchMapper.matterEndpoints(d);
    expect(plans.map((plan) => endpointIdFor(plan.member))).toEqual([
      endpointIdFor(channelRef(DEVICE_ID, 0)), endpointIdFor(channelRef(DEVICE_ID, 1)),
    ]);
  });

  it("no explicit channel key → defaults to a single channel-0 endpoint", () => {
    const plans = switchMapper.matterEndpoints(device([cap("switch.powerOnBehavior", { kind: "Enum" })]));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member.index).toBe(0);
  });

  it("a multi-gang switch with indicatorMode keeps identical gang types without ModeSelect", () => {
    const plans = switchMapper.matterEndpoints(
      device([
        { ...cap("switch.channels", { kind: "Channel" }), channels: [
          { number: 0, label: "Left", controllable: true },
          { number: 1, label: "Right", controllable: true },
        ] },
        cap("switch.indicatorMode", { kind: "OpenEnum", allowedTokens: ["off", "position", "switch"] }),
      ]),
    );
    expect(plans).toHaveLength(2);
    expect(plans[0]!.type).toBe(plans[1]!.type);
    for (const plan of plans) {
      expect(plan.type.deviceType).toBe(plans[0]!.type.deviceType);
      expect(plan.type.behaviors ?? {}).not.toHaveProperty("modeSelect");
      expect(plan.defaults).not.toHaveProperty("modeSelect");
    }
  });
});

describe("SwitchMapper.stateToAttributes — Direction A", () => {
  it("a channel's isOn → OnOff on THAT gang's projection", () => {
    const d = descriptor([cap("switch.channels[0].isOn"), cap("switch.channels[1].isOn")]);
    const { set, applied } = switchMapper.stateToAttributes(
      channelRef(DEVICE_ID, 1),
      { "switch.channels[1].isOn": { kind: "Toggle", toggle: true } },
      d,
    );
    expect(set).toEqual({ onOff: { onOff: true } });
    expect(applied).toEqual([{ clusterId: "onOff", attributeName: "onOff", value: true }]);
  });

  it("a state for a DIFFERENT channel does not leak onto this gang", () => {
    const d = descriptor([cap("switch.channels[0].isOn"), cap("switch.channels[1].isOn")]);
    const { set } = switchMapper.stateToAttributes(
      channelRef(DEVICE_ID, 0),
      { "switch.channels[1].isOn": { kind: "Toggle", toggle: true } },
      d,
    );
    expect(set).toEqual({});
  });

  it("powerOnBehavior stay_off → StartUpOnOff 0; turn_on → 1; previous → null", () => {
    const d = descriptor([cap("switch.channels[0].isOn"), cap("switch.powerOnBehavior", { kind: "Enum" })]);
    const off = switchMapper.stateToAttributes(channelRef(DEVICE_ID, 0), { "switch.powerOnBehavior": { kind: "Enum", text: "stay_off" } }, d);
    expect((off.set as { onOff: { startUpOnOff: unknown } }).onOff.startUpOnOff).toBe(0);
    const on = switchMapper.stateToAttributes(channelRef(DEVICE_ID, 0), { "switch.powerOnBehavior": { kind: "Enum", text: "turn_on" } }, d);
    expect((on.set as { onOff: { startUpOnOff: unknown } }).onOff.startUpOnOff).toBe(1);
    const prev = switchMapper.stateToAttributes(channelRef(DEVICE_ID, 0), { "switch.powerOnBehavior": { kind: "Enum", text: "previous" } }, d);
    expect((prev.set as { onOff: { startUpOnOff: unknown } }).onOff.startUpOnOff).toBeNull();
  });

  it("backlight / childLock ride Reeve Raw (lossy fields)", () => {
    const d = descriptor([
      cap("switch.channels[0].isOn"),
      cap("switch.backlight"),
      cap("switch.childLock", { kind: "Enum" }),
      cap("switch.indicatorMode", { kind: "OpenEnum" }),
    ]);
    const { set } = switchMapper.stateToAttributes(
      channelRef(DEVICE_ID, 0),
      {
        "switch.backlight": { kind: "Toggle", toggle: true },
        "switch.childLock": { kind: "Enum", text: "locked" },
        "switch.indicatorMode": { kind: "OpenEnum", text: "position" },
      },
      d,
    );
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "backlight", value: "on" });
    expect(entries).toContainEqual({ key: "childLock", value: "locked" });
    expect(entries).not.toContainEqual({ key: "indicatorMode", value: "position" });
  });

  it("indicatorMode state is not projected onto Matter", () => {
    const d = descriptor([
      cap("switch.channels[0].isOn"),
      cap("switch.indicatorMode", { kind: "OpenEnum", allowedTokens: ["off", "position", "switch"] }),
    ]);
    for (const value of ["off", "position", "switch", "other"]) {
      const { set, applied } = switchMapper.stateToAttributes(
        channelRef(DEVICE_ID, 0),
        { "switch.indicatorMode": { kind: "OpenEnum", text: value } },
        d,
      );
      expect(set).toEqual({});
      expect(applied).toEqual([]);
    }
  });

  it("raw device-wide fields are only emitted on channel 0 (not duplicated per gang)", () => {
    const d = descriptor([cap("switch.channels[0].isOn"), cap("switch.channels[1].isOn"), cap("switch.backlight")]);
    const ch1 = switchMapper.stateToAttributes(
      channelRef(DEVICE_ID, 1),
      { "switch.backlight": { kind: "Toggle", toggle: true } },
      d,
    );
    expect(ch1.set).not.toHaveProperty("reeveRaw");
  });
});

describe("SwitchMapper.stateToAttributes — device-wide raw fields on a driver-assigned descriptor", () => {
  const gangs = descriptor([
    {
      ...cap("switch.channels", { kind: "Channel" }),
      channelLabels: [
        { index: 1, label: "Left" },
        { index: 2, label: "Right" },
      ],
    },
    cap("switch.backlight"),
    cap("switch.childLock", { kind: "Enum" }),
  ]);
  const frame = {
    "switch.backlight": { kind: "Toggle" as const, toggle: true },
    "switch.childLock": { kind: "Enum" as const, text: "locked" },
  };

  function rawKeys(index: number): string[] {
    const { set } = switchMapper.stateToAttributes(channelRef(DEVICE_ID, index), frame, gangs);
    const entries = (set as { reeveRaw?: { entries?: readonly { key: string }[] } }).reeveRaw?.entries ?? [];
    return entries.map((e) => e.key).sort();
  }

  it("carries them on the first declared gang, not on literal channel 0", () => {
    expect(rawKeys(1)).toEqual(["backlight", "childLock"]);
  });

  it("does not duplicate them onto the other gangs", () => {
    expect(rawKeys(2)).toEqual([]);
  });
});
