import { describe, expect, it } from "vitest";

import { lightMapper } from "../src/matter/clusters/lightMapper.js";
import { singleRef } from "../src/matter/identifiers.js";
import { kelvinToMireds } from "../src/matter/valueKinds.js";
import type {
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";

const DEVICE_ID = "33330000-2222-3333-4444-555566667777";

function cap(key: string, extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind: "Toggle", controllable: true, label: key, ...extra, isCritical: extra.isCritical ?? false };
}
function descriptor(caps: CapabilityAvailability[]): CapabilityAvailabilityDescriptor {
  return { deviceType: "Light", capabilities: caps };
}
function device(caps: CapabilityAvailability[]): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Light",
    deviceType: "Light",
    availability: "Online",
    availabilityDescriptor: descriptor(caps),
  };
}

describe("LightMapper device-type selection (priority)", () => {
  it("color present → Extended-Color endpoint (ColorControl HS + CT defaults)", () => {
    const plans = lightMapper.matterEndpoints(
      device([cap("light.isOn"), cap("light.brightness", { kind: "Number" }), cap("light.color", { kind: "Color" })]),
    );
    expect(plans).toHaveLength(1);
    expect(plans[0]!.defaults).toHaveProperty("colorControl");
    expect((plans[0]!.defaults as { colorControl: { currentHue: number } }).colorControl.currentHue).toBe(0);
  });

  it("colorTemperature but no color → Color-Temp endpoint (no currentHue default)", () => {
    const plans = lightMapper.matterEndpoints(
      device([cap("light.isOn"), cap("light.colorTemperature", { kind: "Number", unit: "kelvin", min: 2000, max: 6500 })]),
    );
    expect(plans[0]!.defaults).toHaveProperty("colorControl");
    expect((plans[0]!.defaults as { colorControl: Record<string, unknown> }).colorControl).not.toHaveProperty("currentHue");
  });

  it("brightness only → Dimmable; on/off only → On/Off", () => {
    const dim = lightMapper.matterEndpoints(device([cap("light.isOn"), cap("light.brightness", { kind: "Number" })]));
    expect(dim[0]!.defaults).toEqual({ reeveRaw: { entries: [] }, levelControl: { currentLevel: 1 } });
    const onoff = lightMapper.matterEndpoints(device([cap("light.isOn")]));
    expect(onoff[0]!.defaults).toEqual({ reeveRaw: { entries: [] } });
  });
});

describe("LightMapper.stateToAttributes — colour-temp + colour", () => {
  const member = singleRef(DEVICE_ID);

  it("colorTemperature 2700 K → colorTemperatureMireds = round(1e6/2700) within bounds", () => {
    const d = descriptor([cap("light.isOn"), cap("light.colorTemperature", { kind: "Number", unit: "kelvin", min: 2000, max: 6500 })]);
    const { set } = lightMapper.stateToAttributes(member, { "light.colorTemperature": { kind: "Number", number: 2700 } }, d);
    const mireds = (set as { colorControl: { colorTemperatureMireds: number } }).colorControl.colorTemperatureMireds;
    const expected = kelvinToMireds(2700, kelvinToMireds(6500, 1, 0xfeff), kelvinToMireds(2000, 1, 0xfeff));
    expect(mireds).toBe(expected);
    expect(Math.abs(mireds - Math.round(1_000_000 / 2700))).toBeLessThanOrEqual(1);
  });

  it("a pure-red HS colour → currentHue≈0 and high saturation", () => {
    const d = descriptor([cap("light.isOn"), cap("light.color", { kind: "Color" })]);
    const { set } = lightMapper.stateToAttributes(
      member,
      { "light.color": { kind: "Color", color: { red: 255, green: 0, blue: 0, model: 1, hue: 0, saturation: 100 } } },
      d,
    );
    const cc = (set as { colorControl: { currentHue: number; currentSaturation: number } }).colorControl;
    expect(cc.currentHue).toBe(0);
    expect(cc.currentSaturation).toBe(254);
  });

  it("a green HS colour (hue 120) → currentHue ≈ 254*120/360", () => {
    const d = descriptor([cap("light.isOn"), cap("light.color", { kind: "Color" })]);
    const { set } = lightMapper.stateToAttributes(
      member,
      { "light.color": { kind: "Color", color: { red: 0, green: 255, blue: 0, model: 1, hue: 120, saturation: 100 } } },
      d,
    );
    const cc = (set as { colorControl: { currentHue: number } }).colorControl;
    expect(cc.currentHue).toBe(Math.round((120 / 360) * 254));
  });

  it("W/WW/CW channels ride Reeve Raw (lossy)", () => {
    const d = descriptor([cap("light.isOn"), cap("light.color", { kind: "Color" })]);
    const { set } = lightMapper.stateToAttributes(
      member,
      { "light.color": { kind: "Color", color: { red: 10, green: 20, blue: 30, model: 1, hue: 210, saturation: 67, white: 200, warmWhite: 100, coldWhite: 50 } } },
      d,
    );
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "white", value: "200" });
    expect(entries).toContainEqual({ key: "warmWhite", value: "100" });
    expect(entries).toContainEqual({ key: "coldWhite", value: "50" });
  });

  it("effect rides Reeve Raw; colorMode maps colorControl.colorMode", () => {
    const d = descriptor([
      cap("light.isOn"),
      cap("light.color", { kind: "Color" }),
      cap("light.effect", { kind: "OpenEnum" }),
      cap("light.colorMode", { kind: "OpenEnum" }),
    ]);
    const { set } = lightMapper.stateToAttributes(
      member,
      {
        "light.effect": { kind: "OpenEnum", text: "colorloop" },
        "light.colorMode": { kind: "OpenEnum", text: "color_temp" },
      },
      d,
    );
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "effect", value: "colorloop" });
    expect((set as { colorControl: { colorMode: number } }).colorControl.colorMode).toBe(2);
  });
});
