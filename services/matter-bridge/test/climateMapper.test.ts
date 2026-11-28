import { describe, expect, it } from "vitest";

import {
  climateFanSpeedLadder,
  climateFanTokenToPercent,
  climateMapper,
  clearClimateEndpointRuntime,
  climateModeToSystemMode,
  percentToClimateFanToken,
  rememberClimateRunningMode,
  resumeModeToken,
  systemModeToClimateMode,
} from "../src/matter/clusters/climateMapper.js";
import { clearEndpointRuntime } from "../src/matter/EndpointRuntime.js";
import { singleRef } from "../src/matter/identifiers.js";
import type {
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";

const DEVICE_ID = "88880000-2222-3333-4444-555566667777";

function cap(key: string, kind: CapabilityAvailability["kind"], extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind, controllable: true, label: key, ...extra, isCritical: extra.isCritical ?? false };
}
function descriptor(caps: CapabilityAvailability[]): CapabilityAvailabilityDescriptor {
  return { deviceType: "Climate", capabilities: caps };
}
function device(caps: CapabilityAvailability[]): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Thermostat",
    deviceType: "Climate",
    availability: "Online",
    availabilityDescriptor: descriptor(caps),
  };
}

describe("SystemMode mapping", () => {
  it("forgets the remembered running mode when endpoint runtime is cleared", () => {
    const id = "climate-runtime-cleanup";
    const desc = descriptor([cap("climate.mode", "Enum", { allowedTokens: ["cool", "heat"] })]);
    rememberClimateRunningMode(id, "heat");
    clearClimateEndpointRuntime(id);
    expect(resumeModeToken(id, desc)).toBe("cool");
  });
  it("forgets the remembered running mode when the endpoint itself goes away", () => {
    const id = "climate-unexpose-cleanup";
    const desc = descriptor([cap("climate.mode", "Enum", { allowedTokens: ["cool", "heat"] })]);
    rememberClimateRunningMode(id, "heat");
    clearEndpointRuntime(id);
    expect(resumeModeToken(id, desc)).toBe("cool");
  });
  it("system_off→0, auto→1, cool→3, heat→4, fan_only→7, dry→8", () => {
    expect(climateModeToSystemMode("system_off")).toBe(0);
    expect(climateModeToSystemMode("auto")).toBe(1);
    expect(climateModeToSystemMode("cool")).toBe(3);
    expect(climateModeToSystemMode("heat")).toBe(4);
    expect(climateModeToSystemMode("fan_only")).toBe(7);
    expect(climateModeToSystemMode("dry")).toBe(8);
  });
  it("inverse: 4→heat, 3→cool, 1→auto", () => {
    expect(systemModeToClimateMode(4)).toBe("heat");
    expect(systemModeToClimateMode(3)).toBe("cool");
    expect(systemModeToClimateMode(1)).toBe("auto");
  });
});

describe("ClimateMapper.matterEndpoints", () => {
  it("one Thermostat endpoint; humidity + fan compose their clusters", () => {
    const plans = climateMapper.matterEndpoints(
      device([cap("climate.currentTemperature", "Number"), cap("climate.currentHumidity", "Number"), cap("climate.fanMode", "Enum")]),
    );
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member).toEqual(singleRef(DEVICE_ID));
    expect(plans[0]!.defaults).toHaveProperty("relativeHumidityMeasurement");
    expect(plans[0]!.defaults).toHaveProperty("fanControl");
  });
});

describe("ClimateMapper — a Climate device with a fan is a Room Air Conditioner 0x0072", () => {
  function matterDeviceType(plan: { type: unknown }): number {
    return (plan.type as { deviceType: number }).deviceType;
  }
  function behaviorIds(plan: { type: unknown }): ReadonlySet<string> {
    return new Set(Object.keys((plan.type as { behaviors?: Record<string, unknown> }).behaviors ?? {}));
  }

  it("with climate.fanMode → device type 114 (0x0072) carrying an OnOff server seeded off", () => {
    const plans = climateMapper.matterEndpoints(
      device([cap("climate.currentTemperature", "Number"), cap("climate.mode", "Enum"), cap("climate.fanMode", "Enum")]),
    );
    expect(plans).toHaveLength(1);
    expect(matterDeviceType(plans[0]!)).toBe(114);
    expect(behaviorIds(plans[0]!)).toContain("onOff");
    expect(behaviorIds(plans[0]!)).toContain("thermostat");
    expect(behaviorIds(plans[0]!)).toContain("fanControl");
    expect(plans[0]!.defaults).toMatchObject({ onOff: { onOff: false } });
  });

  it("without a fan → still Thermostat 769, and NO OnOff (a TRV has no power switch to offer)", () => {
    const plans = climateMapper.matterEndpoints(
      device([cap("climate.currentTemperature", "Number"), cap("climate.mode", "Enum"), cap("climate.targetTemperature", "Number")]),
    );
    expect(matterDeviceType(plans[0]!)).toBe(769);
    expect(behaviorIds(plans[0]!)).not.toContain("onOff");
    expect(plans[0]!.defaults).not.toHaveProperty("onOff");
  });

  it("Direction A mirrors climate.mode onto OnOff: any running mode → on, system_off → off", () => {
    const d = descriptor([cap("climate.mode", "Enum"), cap("climate.fanMode", "Enum")]);
    for (const [mode, expected] of [["cool", true], ["heat", true], ["fan_only", true], ["system_off", false]] as const) {
      const { set, applied } = climateMapper.stateToAttributes(
        singleRef(DEVICE_ID),
        { "climate.mode": { kind: "Enum", text: mode } },
        d,
      );
      expect((set as { onOff: { onOff: boolean } }).onOff.onOff).toBe(expected);
      expect(applied).toContainEqual({ clusterId: "onOff", attributeName: "onOff", value: expected });
    }
  });

  it("Direction A writes NO onOff block for a fanless Climate — the endpoint has no such behavior", () => {
    const { set } = climateMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      { "climate.mode": { kind: "Enum", text: "heat" } },
      descriptor([cap("climate.mode", "Enum")]),
    );
    expect(set).not.toHaveProperty("onOff");
  });
});

describe("ClimateMapper.stateToAttributes — Direction A", () => {
  it("currentTemperature 21 °C → localTemperature 2100; setpoints ×100", () => {
    const d = descriptor([cap("climate.currentTemperature", "Number"), cap("climate.heatingSetpoint", "Number"), cap("climate.coolingSetpoint", "Number")]);
    const { set } = climateMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      {
        "climate.currentTemperature": { kind: "Number", number: 21 },
        "climate.heatingSetpoint": { kind: "Number", number: 20.5 },
        "climate.coolingSetpoint": { kind: "Number", number: 24 },
      },
      d,
    );
    const t = (set as { thermostat: { localTemperature: number; occupiedHeatingSetpoint: number; occupiedCoolingSetpoint: number } }).thermostat;
    expect(t.localTemperature).toBe(2100);
    expect(t.occupiedHeatingSetpoint).toBe(2050);
    expect(t.occupiedCoolingSetpoint).toBe(2400);
  });

  it("mode heat → systemMode 4; currentHumidity 45% → RelativeHumidity 4500", () => {
    const d = descriptor([cap("climate.mode", "Enum"), cap("climate.currentHumidity", "Number")]);
    const { set } = climateMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      { "climate.mode": { kind: "Enum", text: "heat" }, "climate.currentHumidity": { kind: "Number", number: 45 } },
      d,
    );
    expect((set as { thermostat: { systemMode: number } }).thermostat.systemMode).toBe(4);
    expect((set as { relativeHumidityMeasurement: { measuredValue: number } }).relativeHumidityMeasurement.measuredValue).toBe(4500);
  });

  it("localTemperatureCalibration 0.5 °C → 5 (0.1 °C); position 60 → PIHeatingDemand 60", () => {
    const d = descriptor([cap("climate.localTemperatureCalibration", "Number"), cap("climate.position", "Number")]);
    const { set } = climateMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      { "climate.localTemperatureCalibration": { kind: "Number", number: 0.5 }, "climate.position": { kind: "Number", number: 60 } },
      d,
    );
    const t = (set as { thermostat: { localTemperatureCalibration: number; piHeatingDemand: number } }).thermostat;
    expect(t.localTemperatureCalibration).toBe(5);
    expect(t.piHeatingDemand).toBe(60);
  });

  it("schedule/preset/eco fields with no standard attribute ride Reeve Raw (never lost)", () => {
    const d = descriptor([
      cap("climate.preset", "Enum"),
      cap("climate.workdaysSchedule", "Text"),
      cap("climate.ecoTemperature", "Number"),
      cap("climate.boostTime", "Number"),
      cap("climate.week", "Enum"),
    ]);
    const { set } = climateMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      {
        "climate.preset": { kind: "Enum", text: "eco" },
        "climate.workdaysSchedule": { kind: "Text", text: "06:00/21" },
        "climate.ecoTemperature": { kind: "Number", number: 17 },
        "climate.boostTime": { kind: "Number", number: 30 },
        "climate.week": { kind: "Enum", text: "every_day" },
      },
      d,
    );
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "preset", value: "eco" });
    expect(entries).toContainEqual({ key: "workdaysSchedule", value: "06:00/21" });
    expect(entries).toContainEqual({ key: "ecoTemperature", value: "17" });
    expect(entries).toContainEqual({ key: "boostTime", value: "30" });
    expect(entries).toContainEqual({ key: "week", value: "every_day" });
  });

  it("runningState heat → ThermostatRunningState Heat bit (NOT raw); cool/fan likewise; idle → empty bitmap", () => {
    const d = descriptor([cap("climate.runningState", "Enum")]);
    function bits(token: string): { thermostat: { thermostatRunningState: Record<string, boolean> }; reeveRaw?: unknown } {
      const { set } = climateMapper.stateToAttributes(
        singleRef(DEVICE_ID),
        { "climate.runningState": { kind: "Enum", text: token } },
        d,
      );
      return set as { thermostat: { thermostatRunningState: Record<string, boolean> }; reeveRaw?: unknown };
    }
    const heat = bits("heat");
    expect(heat.thermostat.thermostatRunningState).toEqual({ heat: true });
    expect(heat.reeveRaw).toBeUndefined();
    expect(bits("cool").thermostat.thermostatRunningState).toEqual({ cool: true });
    expect(bits("fan").thermostat.thermostatRunningState).toEqual({ fan: true });
    expect(bits("idle").thermostat.thermostatRunningState).toEqual({});
  });

  it("runningState preheating/defrosting/drying → Reeve Raw (no ThermostatRunningState bit)", () => {
    const d = descriptor([cap("climate.runningState", "Enum")]);
    for (const token of ["preheating", "defrosting", "drying"]) {
      const { set } = climateMapper.stateToAttributes(
        singleRef(DEVICE_ID),
        { "climate.runningState": { kind: "Enum", text: token } },
        d,
      );
      const s = set as { thermostat?: { thermostatRunningState?: unknown }; reeveRaw: { entries: Array<{ key: string; value: string }> } };
      expect(s.reeveRaw.entries).toContainEqual({ key: "runningState", value: token });
      expect(s.thermostat?.thermostatRunningState).toBeUndefined();
    }
  });

  it("fanMode turbo → fanMode High + raw mirror 'turbo'", () => {
    const d = descriptor([cap("climate.fanMode", "Enum")]);
    const { set } = climateMapper.stateToAttributes(singleRef(DEVICE_ID), { "climate.fanMode": { kind: "Enum", text: "turbo" } }, d);
    expect((set as { fanControl: { fanMode: number } }).fanControl.fanMode).toBe(3);
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "fanMode", value: "turbo" });
  });
});

describe("Climate fan-speed ladder — set from AllowedTokens, order from the speed rank", () => {
  const LIVE_TOKENS = ["auto", "low", "medium", "high", "turbo"] as const;

  it("orders by speed rank, not list position, and excludes `auto` (not a point on a speed axis)", () => {
    expect(climateFanSpeedLadder(LIVE_TOKENS)).toEqual(["low", "medium", "high", "turbo"]);
  });

  it("a SCRAMBLED AllowedTokens list still orders by speed — list position is not a speed contract", () => {
    const scrambled = ["turbo", "auto", "low", "high", "medium"];
    expect(climateFanSpeedLadder(scrambled)).toEqual(["low", "medium", "high", "turbo"]);
    expect(percentToClimateFanToken(scrambled, 30)).toBe("medium");
    expect(percentToClimateFanToken(scrambled, 90)).toBe("turbo");
  });

  it("buckets the six percent values Google Home actually wrote live (2026-07-31 18:22:31–37)", () => {
    const observed = [16, 20, 29, 32, 47, 77].map((p) => percentToClimateFanToken(LIVE_TOKENS, p));
    expect(observed).toEqual(["low", "low", "medium", "medium", "medium", "turbo"]);
  });

  it("a device that declares only auto/low/high buckets 60 % to `high`, never to an undeclared `medium`", () => {
    const tokens = ["auto", "low", "high"] as const;
    expect(climateFanSpeedLadder(tokens)).toEqual(["low", "high"]);
    expect(percentToClimateFanToken(tokens, 60)).toBe("high");
    expect(percentToClimateFanToken(tokens, 40)).toBe("low");
  });

  it("every declared speed token round-trips token → percent → token, for every ladder width", () => {
    for (const tokens of [LIVE_TOKENS, ["auto", "low", "high"], ["low", "medium", "high"], ["high"]]) {
      for (const token of climateFanSpeedLadder(tokens)) {
        const percent = climateFanTokenToPercent(tokens, token);
        expect(percent, `${token} of [${tokens.join()}] must project to a percent`).toBeDefined();
        expect(percentToClimateFanToken(tokens, percent!), `${token} of [${tokens.join()}] must round-trip`).toBe(token);
      }
    }
  });

  it("percent 0 on a vocabulary with no stop token publishes nothing — it never invents `low`", () => {
    expect(percentToClimateFanToken(LIVE_TOKENS, 0)).toBeUndefined();
    expect(climateFanSpeedLadder(LIVE_TOKENS)).not.toContain("stopped");
  });

  it("a stop token IS honoured at 0 when the instance declares one", () => {
    const tokens = ["stopped", "low", "high"] as const;
    expect(percentToClimateFanToken(tokens, 0)).toBe("stopped");
    expect(climateFanTokenToPercent(tokens, "stopped")).toBe(0);
    expect(climateFanSpeedLadder(tokens)).toEqual(["low", "high"]);
  });

  it("a vocabulary that declares NO speeds gets an empty ladder — the fallback is for UNKNOWN, not for none", () => {
    expect(climateFanSpeedLadder(["auto"])).toEqual([]);
    expect(percentToClimateFanToken(["auto"], 50)).toBeUndefined();
  });

  it("absent AllowedTokens falls back to low/medium/high and never invents `turbo`", () => {
    expect(climateFanSpeedLadder([])).toEqual(["low", "medium", "high"]);
    expect(percentToClimateFanToken([], 100)).toBe("high");
  });
});

describe("Climate Direction A — fanMode drives BOTH fanMode and the percent axis", () => {
  const LIVE_TOKENS = ["auto", "low", "medium", "high", "turbo"];
  function fanDescriptor(): CapabilityAvailabilityDescriptor {
    return descriptor([cap("climate.fanMode", "Enum", { allowedTokens: LIVE_TOKENS })]);
  }
  function projectFanMode(token: string): { fanMode?: number; percentSetting?: number; percentCurrent?: number } {
    const { set } = climateMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      { "climate.fanMode": { kind: "Enum", text: token } },
      fanDescriptor(),
    );
    return (set as { fanControl: { fanMode?: number; percentSetting?: number; percentCurrent?: number } }).fanControl;
  }

  it("`medium` writes FanMode.Medium AND percentSetting/percentCurrent = 50", () => {
    expect(projectFanMode("medium")).toMatchObject({ fanMode: 2, percentSetting: 50, percentCurrent: 50 });
  });

  it("`turbo` writes FanMode.High (lossy) but percent 100 — so the percent axis distinguishes it from `high`", () => {
    expect(projectFanMode("turbo")).toMatchObject({ fanMode: 3, percentSetting: 100, percentCurrent: 100 });
    expect(projectFanMode("high")).toMatchObject({ fanMode: 3, percentSetting: 75, percentCurrent: 75 });
  });

  it("`auto` writes FanMode.Auto and NO percent — there is no truthful percentage for `let the device decide`", () => {
    const fanControl = projectFanMode("auto");
    expect(fanControl.fanMode).toBe(5);
    expect(fanControl.percentSetting).toBeUndefined();
    expect(fanControl.percentCurrent).toBeUndefined();
  });

  it("Direction A's percent round-trips through Direction B's bucketing — the two directions agree", () => {
    for (const token of ["low", "medium", "high", "turbo"]) {
      const percent = projectFanMode(token).percentSetting;
      expect(percent, `${token} must project a percent`).toBeDefined();
      expect(percentToClimateFanToken(LIVE_TOKENS, percent!), `${token} must survive the round trip`).toBe(token);
    }
  });
});
