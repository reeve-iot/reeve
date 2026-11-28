import { describe, expect, it } from "vitest";

import { lightMapper } from "../src/matter/clusters/lightMapper.js";
import { singleRef } from "../src/matter/identifiers.js";
import type {
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";

const DEVICE_ID = "dddd1111-2222-3333-4444-555566667777";

function onOffDescriptor(controllable = true): CapabilityAvailabilityDescriptor {
  return {
    deviceType: "Light",
    capabilities: [{ key: "light.isOn", kind: "Toggle", controllable, label: "On", isCritical: false }],
  };
}

function dimmableDescriptor(): CapabilityAvailabilityDescriptor {
  return {
    deviceType: "Light",
    capabilities: [
      { key: "light.isOn", kind: "Toggle", controllable: true, label: "On", isCritical: false },
      { key: "light.brightness", kind: "Number", controllable: true, label: "Brightness", unit: "percent", min: 0, max: 100, isCritical: false },
    ],
  };
}

function device(descriptor: CapabilityAvailabilityDescriptor): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Test Light",
    deviceType: "Light",
    availability: "Online",
    availabilityDescriptor: descriptor,
  };
}

describe("LightMapper.matterEndpoints — device-type selection", () => {
  it("brightness present → one Dimmable endpoint plan", () => {
    const plans = lightMapper.matterEndpoints(device(dimmableDescriptor()));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member).toEqual(singleRef(DEVICE_ID));
    expect(plans[0]!.defaults).toEqual({ reeveRaw: { entries: [] }, levelControl: { currentLevel: 1 } });
  });

  it("no brightness → one On/Off endpoint plan", () => {
    const plans = lightMapper.matterEndpoints(device(onOffDescriptor()));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.defaults).toEqual({ reeveRaw: { entries: [] } });
  });

  it("no on/off capability → no endpoint (skipped)", () => {
    const plans = lightMapper.matterEndpoints(
      device({ deviceType: "Light", capabilities: [] }),
    );
    expect(plans).toHaveLength(0);
  });
});

describe("LightMapper.stateToAttributes — Direction A", () => {
  const member = singleRef(DEVICE_ID);

  it("isOn true → set onOff:{onOff:true} + matching applied tuple", () => {
    const { set, applied } = lightMapper.stateToAttributes(
      member,
      { "light.isOn": { kind: "Toggle", toggle: true } },
      onOffDescriptor(),
    );
    expect(set).toEqual({ onOff: { onOff: true } });
    expect(applied).toEqual([{ clusterId: "onOff", attributeName: "onOff", value: true }]);
  });

  it("brightness 100 → set level 254 + matching applied tuple", () => {
    const { set, applied } = lightMapper.stateToAttributes(
      member,
      { "light.brightness": { kind: "Number", number: 100 } },
      dimmableDescriptor(),
    );
    expect(set).toEqual({ levelControl: { currentLevel: 254 } });
    expect(applied).toEqual([{ clusterId: "levelControl", attributeName: "currentLevel", value: 254 }]);
  });

  it("brightness 0 → onOff:false, NEVER level 0", () => {
    const { set, applied } = lightMapper.stateToAttributes(
      member,
      { "light.brightness": { kind: "Number", number: 0 } },
      dimmableDescriptor(),
    );
    expect(set).toEqual({ onOff: { onOff: false } });
    expect(set).not.toHaveProperty("levelControl");
    expect(applied).toEqual([{ clusterId: "onOff", attributeName: "onOff", value: false }]);
  });

  it("isOn true + brightness 50 → both onOff and level, both applied tuples", () => {
    const { set, applied } = lightMapper.stateToAttributes(
      member,
      {
        "light.isOn": { kind: "Toggle", toggle: true },
        "light.brightness": { kind: "Number", number: 50 },
      },
      dimmableDescriptor(),
    );
    const s = set as { onOff: { onOff: boolean }; levelControl: { currentLevel: number } };
    expect(s.onOff).toEqual({ onOff: true });
    expect(s.levelControl.currentLevel).toBe(128);
    expect(applied).toEqual([
      { clusterId: "levelControl", attributeName: "currentLevel", value: 128 },
      { clusterId: "onOff", attributeName: "onOff", value: true },
    ]);
  });

  it("ignores brightness when the descriptor does not declare it (presence from descriptor)", () => {
    const { set } = lightMapper.stateToAttributes(
      member,
      { "light.brightness": { kind: "Number", number: 80 } },
      onOffDescriptor(),
    );
    expect(set).not.toHaveProperty("levelControl");
  });

  it("empty projection when no recognised state is present", () => {
    expect(lightMapper.stateToAttributes(member, {}, dimmableDescriptor())).toEqual({ set: {}, applied: [] });
  });
});
