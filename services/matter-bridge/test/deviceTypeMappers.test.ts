import { describe, expect, it, vi } from "vitest";

import { FanControl } from "@matter/main/clusters/fan-control";
import { PowerSource } from "@matter/main/clusters/power-source";
import { RvcCleanMode } from "@matter/main/clusters/rvc-clean-mode";

import type {
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  CapabilityOption,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";
import { DEFAULT_MAPPER_CONFIG } from "../src/matter/DeviceMapper.js";
import type { AppliedAttribute, StateProjection } from "../src/matter/DeviceMapper.js";
import { channelRef, singleRef, type MemberRef } from "../src/matter/identifiers.js";

import { smokeCoMapper } from "../src/matter/clusters/smokeCoMapper.js";
import { gasMapper } from "../src/matter/clusters/gasMapper.js";
import { valveMapper } from "../src/matter/clusters/valveMapper.js";
import { coordinatorMapper, COORDINATOR_DEFAULT_ELIGIBLE } from "../src/matter/clusters/coordinatorMapper.js";
import { sirenMapper } from "../src/matter/clusters/sirenMapper.js";
import { airPurifierMapper } from "../src/matter/clusters/airPurifierMapper.js";
import { chimeMapper } from "../src/matter/clusters/chimeMapper.js";
import { humidifierMapper } from "../src/matter/clusters/humidifierMapper.js";
import { waterHeaterMapper } from "../src/matter/clusters/waterHeaterMapper.js";
import { vacuumMapper } from "../src/matter/clusters/vacuumMapper.js";
import { mediaPlayerMapper } from "../src/matter/clusters/mediaPlayerMapper.js";
import { alarmControlPanelMapper, armTargets } from "../src/matter/clusters/alarmControlPanelMapper.js";
import { sceneControllerMapper, buttonCountOf } from "../src/matter/clusters/sceneControllerMapper.js";
import { evChargerMapper } from "../src/matter/clusters/evChargerMapper.js";
import { outletMapper } from "../src/matter/clusters/outletMapper.js";
import { unknownMapper } from "../src/matter/clusters/unknownMapper.js";
import { cameraMapper, CAMERA_DEFAULT_ELIGIBLE } from "../src/matter/clusters/cameraMapper.js";
import { isSceneDevice, sceneIdOf } from "../src/matter/clusters/sceneActivator.js";

function cap(
  key: string,
  kind: CapabilityAvailability["kind"],
  controllable = true,
  allowedTokens?: readonly string[],
): CapabilityAvailability {
  return { key, kind, controllable, label: key, ...(allowedTokens ? { allowedTokens } : {}), isCritical: false };
}

function descriptor(deviceType: CapabilityAvailabilityDescriptor["deviceType"], caps: CapabilityAvailability[]): CapabilityAvailabilityDescriptor {
  return { deviceType, capabilities: caps };
}

function device(deviceType: MatterBridgeExposeDevice["deviceType"], caps: CapabilityAvailability[], extra?: Partial<MatterBridgeExposeDevice>): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: "11110000-2222-3333-4444-555566667777",
    friendlyName: "Test",
    deviceType,
    availability: "Online",
    availabilityDescriptor: descriptor(deviceType, caps),
    ...extra,
  };
}

function applied(proj: StateProjection, clusterId: string, attributeName: string): unknown {
  const a = proj.applied.find((x: AppliedAttribute) => x.clusterId === clusterId && x.attributeName === attributeName);
  return a?.value;
}

function rawValue(proj: StateProjection, key: string): string | undefined {
  const raw = (proj.set as { reeveRaw?: { entries?: Array<{ key: string; value: string }> } }).reeveRaw;
  return raw?.entries?.find((e) => e.key === key)?.value;
}

const M_SINGLE: MemberRef = singleRef("11110000-2222-3333-4444-555566667777");


describe("SmokeCoDetector", () => {
  const d = descriptor("SmokeCoDetector", [
    cap("smokecodetector.smokeDetected", "Toggle", false),
    cap("smokecodetector.coDetected", "Toggle", false),
    cap("smokecodetector.coPpm", "Number", false),
    cap("smokecodetector.alarmState", "Enum", false),
    cap("smokecodetector.batteryLow", "Toggle", false),
    cap("smokecodetector.endOfLife", "Toggle", false),
    cap("smokecodetector.faultDetected", "Toggle", false),
    cap("smokecodetector.muted", "Toggle", false),
    cap("smokecodetector.sensitivity", "Enum", true),
  ]);

  it("selects SmokeCoAlarm `0x0076` (deviceType 118) with SMOKE+CO features", () => {
    const plans = smokeCoMapper.matterEndpoints(device("SmokeCoDetector", [...d.capabilities]));
    expect(plans).toHaveLength(1);
    expect((plans[0]!.defaults as { smokeCoAlarm?: unknown }).smokeCoAlarm).toBeDefined();
  });

  it("smoke false → SmokeState Normal(0); smoke true + alarmState warning → Warning(1); true otherwise → Critical(2)", () => {
    expect(applied(smokeCoMapper.stateToAttributes(M_SINGLE, { "smokecodetector.smokeDetected": { kind: "Toggle", toggle: false } }, d), "smokeCoAlarm", "smokeState")).toBe(0);
    expect(applied(smokeCoMapper.stateToAttributes(M_SINGLE, {
      "smokecodetector.smokeDetected": { kind: "Toggle", toggle: true },
      "smokecodetector.alarmState": { kind: "Enum", text: "warning" },
    }, d), "smokeCoAlarm", "smokeState")).toBe(1);
    expect(applied(smokeCoMapper.stateToAttributes(M_SINGLE, {
      "smokecodetector.smokeDetected": { kind: "Toggle", toggle: true },
      "smokecodetector.alarmState": { kind: "Enum", text: "critical" },
    }, d), "smokeCoAlarm", "smokeState")).toBe(2);
  });

  it("coPpm → CarbonMonoxideConcentrationMeasurement MeasuredValue (direct); endOfLife→Expired(1); muted→Muted(1)", () => {
    const proj = smokeCoMapper.stateToAttributes(M_SINGLE, {
      "smokecodetector.coPpm": { kind: "Number", number: 35 },
      "smokecodetector.endOfLife": { kind: "Toggle", toggle: true },
      "smokecodetector.muted": { kind: "Toggle", toggle: true },
    }, d);
    expect(applied(proj, "carbonMonoxideConcentrationMeasurement", "measuredValue")).toBe(35);
    expect(applied(proj, "smokeCoAlarm", "endOfServiceAlert")).toBe(1);
    expect(applied(proj, "smokeCoAlarm", "deviceMuted")).toBe(1);
  });

  it("sensitivity → SmokeSensitivityLevel (high=0) AND a raw mirror (HA relabel)", () => {
    const proj = smokeCoMapper.stateToAttributes(M_SINGLE, { "smokecodetector.sensitivity": { kind: "Enum", text: "high" } }, d);
    expect(applied(proj, "smokeCoAlarm", "smokeSensitivityLevel")).toBe(0);
    expect(rawValue(proj, "sensitivity")).toBe("high");
  });

  it("ExpressedState is driven SOLELY by alarmState (normal → Normal, warning → SmokeAlarm)", () => {
    expect(applied(smokeCoMapper.stateToAttributes(M_SINGLE, { "smokecodetector.alarmState": { kind: "Enum", text: "normal" } }, d), "smokeCoAlarm", "expressedState")).toBe(0);
    expect(applied(smokeCoMapper.stateToAttributes(M_SINGLE, { "smokecodetector.alarmState": { kind: "Enum", text: "warning" } }, d), "smokeCoAlarm", "expressedState")).toBe(1);
  });
});


describe("GasDetector", () => {
  const d = descriptor("GasDetector", [
    cap("gasdetector.gasDetected", "Toggle", false),
    cap("gasdetector.gasConcentration", "Number", false),
    cap("gasdetector.alarmState", "Enum", false),
    cap("gasdetector.sensitivity", "Enum", true),
  ]);

  it("gasDetected → SmokeCoAlarm CoState (gas on CO channel) + raw `gasDetected`", () => {
    const proj = gasMapper.stateToAttributes(M_SINGLE, {
      "gasdetector.gasDetected": { kind: "Toggle", toggle: true },
      "gasdetector.alarmState": { kind: "Enum", text: "critical" },
    }, d);
    expect(applied(proj, "smokeCoAlarm", "coState")).toBe(2);
    expect(rawValue(proj, "gasDetected")).toBe("true");
  });

  it("gasConcentration → CarbonMonoxideConcentrationMeasurement MeasuredValue + raw `gasConcentration`", () => {
    const proj = gasMapper.stateToAttributes(M_SINGLE, { "gasdetector.gasConcentration": { kind: "Number", number: 120 } }, d);
    expect(applied(proj, "carbonMonoxideConcentrationMeasurement", "measuredValue")).toBe(120);
    expect(rawValue(proj, "gasConcentration")).toBe("120");
  });
});


describe("Valve", () => {
  const caps = [cap("valve.isOpen", "Toggle"), cap("valve.position", "Number"), cap("valve.state", "Enum", false)];
  const d = descriptor("Valve", caps);

  it("selects Water Valve `0x0042`; isOpen → ValveConfigurationAndControl Open(1)/Closed(0)", () => {
    expect(valveMapper.matterEndpoints(device("Valve", caps))).toHaveLength(1);
    const open = valveMapper.stateToAttributes(M_SINGLE, { "valve.isOpen": { kind: "Toggle", toggle: true } }, d);
    expect(applied(open, "valveConfigurationAndControl", "currentState")).toBe(1);
    const closed = valveMapper.stateToAttributes(M_SINGLE, { "valve.isOpen": { kind: "Toggle", toggle: false } }, d);
    expect(applied(closed, "valveConfigurationAndControl", "currentState")).toBe(0);
  });

  it("position → CurrentLevel (0–100)", () => {
    const proj = valveMapper.stateToAttributes(M_SINGLE, { "valve.position": { kind: "Number", number: 42 } }, d);
    expect(applied(proj, "valveConfigurationAndControl", "currentLevel")).toBe(42);
  });

  it("LCD OnOff fallback endpoint appears ONLY when composeLcdFallback is on", () => {
    expect(valveMapper.matterEndpoints(device("Valve", caps))).toHaveLength(1);
    const withFallback = valveMapper.matterEndpoints(device("Valve", caps), { config: { composeLcdFallback: true } });
    expect(withFallback).toHaveLength(2);
    expect(withFallback[1]!.member.kind).toBe("channel");
    const proj = valveMapper.stateToAttributes(withFallback[1]!.member, { "valve.isOpen": { kind: "Toggle", toggle: true } }, d);
    expect(applied(proj, "onOff", "onOff")).toBe(true);
  });
});


describe("Coordinator", () => {
  it("is NOT in the default exposable set", () => {
    expect(COORDINATOR_DEFAULT_ELIGIBLE).toBe(false);
  });

  it("with NO diagnostic keys → empty (nothing to expose)", () => {
    expect(coordinatorMapper.matterEndpoints(device("Coordinator", []))).toHaveLength(0);
  });

  it("opted in (diagnostic keys present) → a single raw-only Bridged Node; values ride Reeve Raw", () => {
    const caps = [cap("coordinator.firmwareVersion", "Text", false), cap("coordinator.pairedDeviceCount", "Number", false)];
    const plans = coordinatorMapper.matterEndpoints(device("Coordinator", caps));
    expect(plans).toHaveLength(1);
    const d = descriptor("Coordinator", caps);
    const proj = coordinatorMapper.stateToAttributes(M_SINGLE, {
      "coordinator.firmwareVersion": { kind: "Text", text: "1.2.3" },
      "coordinator.pairedDeviceCount": { kind: "Number", number: 7 },
    }, d);
    expect(rawValue(proj, "firmwareVersion")).toBe("1.2.3");
    expect(rawValue(proj, "pairedDeviceCount")).toBe("7");
    expect(proj.applied).toHaveLength(0);
  });
});


describe("Siren", () => {
  const caps = [cap("siren.isOn", "Toggle"), cap("siren.volume", "Number"), cap("siren.tone", "OpenEnum", true, ["alarm", "chime"]), cap("siren.duration", "Number"), cap("siren.strobe", "Toggle")];
  const d = descriptor("Siren", caps);

  it("isOn → OnOff; volume → LevelControl CurrentLevel (brightness formula)", () => {
    const proj = siren(d, { "siren.isOn": { kind: "Toggle", toggle: true }, "siren.volume": { kind: "Number", number: 100 } });
    expect(applied(proj, "onOff", "onOff")).toBe(true);
    expect(applied(proj, "levelControl", "currentLevel")).toBe(254);
  });

  it("tone → ModeSelect CurrentMode (index) + raw mirror; duration/strobe → raw", () => {
    const proj = siren(d, {
      "siren.tone": { kind: "OpenEnum", text: "chime" },
      "siren.duration": { kind: "Number", number: 30 },
      "siren.strobe": { kind: "Toggle", toggle: true },
    });
    expect(applied(proj, "modeSelect", "currentMode")).toBe(1);
    expect(rawValue(proj, "tone")).toBe("chime");
    expect(rawValue(proj, "duration")).toBe("30");
    expect(rawValue(proj, "strobe")).toBe("on");
  });

  function siren(desc: CapabilityAvailabilityDescriptor, state: Parameters<typeof sirenMapper.stateToAttributes>[1]): StateProjection {
    return sirenMapper.stateToAttributes(M_SINGLE, state, desc);
  }
});


describe("Chime", () => {
  const caps = [cap("chime.command", "Enum", true, ["play"]), cap("chime.sound", "OpenEnum", true, ["ding", "dong"]), cap("chime.enabled", "Toggle")];
  const d = descriptor("Chime", caps);

  it("sound → the selected chime index (with a raw mirror); enabled → Chime Enabled", () => {
    const proj = chimeMapper.stateToAttributes(
      M_SINGLE,
      { "chime.sound": { kind: "OpenEnum", text: "dong" }, "chime.enabled": { kind: "Toggle", toggle: false } },
      d,
    );
    expect(applied(proj, "chime", "selectedChime")).toBe(1);
    expect(applied(proj, "chime", "enabled")).toBe(false);
    expect(rawValue(proj, "sound")).toBe("dong");
  });

  it("the play command has no state to project", () => {
    const proj = chimeMapper.stateToAttributes(M_SINGLE, { "chime.command": { kind: "Enum", text: "play" } }, d);
    expect(proj.applied).toHaveLength(0);
  });
});


describe("AirPurifier", () => {
  const fanCaps = [
    cap("airpurifier.isOn", "Toggle"),
    cap("airpurifier.fanMode", "Enum", true, ["stopped", "low", "medium", "high", "auto"]),
    cap("airpurifier.percent", "Number"),
  ];
  const filterCaps = [
    cap("airpurifier.hepaFilterLife", "Number", false),
    cap("airpurifier.hepaFilterChange", "Enum", false, ["ok", "warning", "critical"]),
    cap("airpurifier.carbonFilterLife", "Number", false),
  ];
  const readingCaps = [cap("airpurifier.temperature", "Number", false), cap("airpurifier.pm25", "Number", false)];
  const M_READINGS = channelRef("11110000-2222-3333-4444-555566667777", 0);

  function behaviorsOf(plan: { type: unknown }): string[] {
    return Object.keys((plan.type as { behaviors: Record<string, unknown> }).behaviors);
  }

  it("a purifier without readings is one endpoint; readings add one measurement endpoint after it", () => {
    const bare = airPurifierMapper.matterEndpoints(device("AirPurifier", fanCaps));
    expect(bare.map((p) => p.member.kind)).toEqual(["single"]);

    const withReadings = airPurifierMapper.matterEndpoints(device("AirPurifier", [...fanCaps, ...readingCaps]));
    expect(withReadings.map((p) => [p.member.kind, p.member.index])).toEqual([
      ["single", undefined],
      ["channel", 0],
    ]);
    expect(behaviorsOf(withReadings[1]!)).toEqual(expect.arrayContaining(["temperatureMeasurement", "pm25ConcentrationMeasurement"]));
    expect(behaviorsOf(withReadings[0]!)).not.toContain("temperatureMeasurement");
  });

  it("concentration readings without a temperature ride an air quality sensor, never a temperature sensor", () => {
    const plans = airPurifierMapper.matterEndpoints(
      device("AirPurifier", [...fanCaps, cap("airpurifier.pm25", "Number", false)]),
    );
    expect(behaviorsOf(plans[1]!)).toEqual(expect.arrayContaining(["airQuality", "pm25ConcentrationMeasurement"]));
    expect(behaviorsOf(plans[1]!)).not.toContain("temperatureMeasurement");
  });

  it("filter monitoring clusters are declared only for the filters the descriptor describes", () => {
    const none = airPurifierMapper.matterEndpoints(device("AirPurifier", fanCaps))[0]!;
    expect(behaviorsOf(none)).not.toContain("hepaFilterMonitoring");
    expect(behaviorsOf(none)).not.toContain("activatedCarbonFilterMonitoring");

    const hepaOnly = airPurifierMapper.matterEndpoints(device("AirPurifier", [...fanCaps, filterCaps[0]!]))[0]!;
    expect(behaviorsOf(hepaOnly)).toContain("hepaFilterMonitoring");
    expect(behaviorsOf(hepaOnly)).not.toContain("activatedCarbonFilterMonitoring");

    const resetOnly = airPurifierMapper.matterEndpoints(
      device("AirPurifier", [...fanCaps, cap("airpurifier.command", "Enum", true, ["reset_carbon_filter"])]),
    )[0]!;
    expect(behaviorsOf(resetOnly)).toContain("activatedCarbonFilterMonitoring");
    expect(behaviorsOf(resetOnly)).not.toContain("hepaFilterMonitoring");
  });

  it("fan state projects like a fan: mode, percent, and an off purifier reports fan mode Off", () => {
    const d = descriptor("AirPurifier", fanCaps);
    const running = airPurifierMapper.stateToAttributes(
      M_SINGLE,
      {
        "airpurifier.isOn": { kind: "Toggle", toggle: true },
        "airpurifier.fanMode": { kind: "Enum", text: "high" },
        "airpurifier.percent": { kind: "Number", number: 80 },
      },
      d,
    );
    expect(applied(running, "onOff", "onOff")).toBe(true);
    expect(applied(running, "fanControl", "fanMode")).toBe(FanControl.FanMode.High);
    expect(applied(running, "fanControl", "percentSetting")).toBe(80);

    const off = airPurifierMapper.stateToAttributes(
      M_SINGLE,
      { "airpurifier.isOn": { kind: "Toggle", toggle: false }, "airpurifier.fanMode": { kind: "Enum", text: "high" } },
      d,
    );
    expect(applied(off, "fanControl", "fanMode")).toBe(FanControl.FanMode.Off);
  });

  it("filter life projects as condition percent and change tokens as change indication", () => {
    const d = descriptor("AirPurifier", [...fanCaps, ...filterCaps]);
    const proj = airPurifierMapper.stateToAttributes(
      M_SINGLE,
      {
        "airpurifier.hepaFilterLife": { kind: "Number", number: 140 },
        "airpurifier.hepaFilterChange": { kind: "Enum", text: "critical" },
        "airpurifier.carbonFilterLife": { kind: "Number", number: 42.4 },
      },
      d,
    );
    expect(applied(proj, "hepaFilterMonitoring", "condition")).toBe(100);
    expect(applied(proj, "hepaFilterMonitoring", "changeIndication")).toBe(2);
    expect(applied(proj, "activatedCarbonFilterMonitoring", "condition")).toBe(42);
  });

  it("readings project onto the measurement endpoint and never onto the purifier endpoint", () => {
    const d = descriptor("AirPurifier", [...fanCaps, ...readingCaps]);
    const state = {
      "airpurifier.temperature": { kind: "Number" as const, number: 21.5 },
      "airpurifier.pm25": { kind: "Number" as const, number: 12 },
    };
    const readings = airPurifierMapper.stateToAttributes(M_READINGS, state, d);
    expect(applied(readings, "temperatureMeasurement", "measuredValue")).toBe(2150);
    expect(applied(readings, "pm25ConcentrationMeasurement", "measuredValue")).toBe(12);

    const purifier = airPurifierMapper.stateToAttributes(M_SINGLE, state, d);
    expect(purifier.applied).toHaveLength(0);
  });

  it("the air quality enum wins over the index bucket, and either alone yields an air quality endpoint", () => {
    const both = descriptor("AirPurifier", [
      ...fanCaps,
      cap("airpurifier.airQuality", "Enum", false, ["good", "fair", "moderate", "poor", "very_poor", "extremely_poor"]),
      cap("airpurifier.airQualityIndex", "Number", false),
    ]);
    const proj = airPurifierMapper.stateToAttributes(
      M_READINGS,
      { "airpurifier.airQuality": { kind: "Enum", text: "poor" }, "airpurifier.airQualityIndex": { kind: "Number", number: 10 } },
      both,
    );
    expect(applied(proj, "airQuality", "airQuality")).toBe(4);
    expect(rawValue(proj, "airQualityIndex")).toBe("10");

    const enumOnly = airPurifierMapper.matterEndpoints(
      device("AirPurifier", [...fanCaps, cap("airpurifier.airQuality", "Enum", false, ["good"])]),
    );
    expect(enumOnly.map((p) => p.member.kind)).toEqual(["single", "channel"]);
    expect(behaviorsOf(enumOnly[1]!)).toContain("airQuality");
  });

  it("oscillation, direction and preset project like a fan's", () => {
    const d = descriptor("AirPurifier", [
      cap("airpurifier.isOn", "Toggle"),
      cap("airpurifier.oscillating", "Toggle"),
      cap("airpurifier.direction", "Enum", true, ["forward", "reverse"]),
      cap("airpurifier.presetMode", "OpenEnum", true, ["sleep", "turbo"]),
    ]);
    const proj = airPurifierMapper.stateToAttributes(
      M_SINGLE,
      {
        "airpurifier.oscillating": { kind: "Toggle", toggle: true },
        "airpurifier.direction": { kind: "Enum", text: "reverse" },
        "airpurifier.presetMode": { kind: "OpenEnum", text: "turbo" },
      },
      d,
    );
    expect(applied(proj, "fanControl", "rockSetting")).toEqual({ rockLeftRight: true });
    expect(applied(proj, "fanControl", "airflowDirection")).toBe(FanControl.AirflowDirection.Reverse);
    expect(applied(proj, "modeSelect", "currentMode")).toBe(1);
  });

  describe("controller writes", () => {
    type Listener = (value: unknown) => void;

    function wire(caps: CapabilityAvailability[]) {
      const listeners: Record<string, Listener> = {};
      const fanEvents = new Proxy(
        {},
        { get: (_, name: string) => ({ on: (cb: Listener) => void (listeners[name] = cb) }) },
      );
      const published: unknown[][] = [];
      airPurifierMapper.wireCommands({
        endpoint: { id: "ep", events: { fanControl: fanEvents } } as never,
        member: M_SINGLE,
        descriptor: descriptor("AirPurifier", caps),
        publishOptimistic: (values) => void published.push([...values]),
        publishAndAwait: async () => true,
        isEcho: () => false,
      });
      return { listeners, published };
    }

    it("publishes the purifier's own keys for the fan writes it declares as controllable", () => {
      const { listeners, published } = wire([
        cap("airpurifier.percent", "Number"),
        cap("airpurifier.fanMode", "Enum", true, ["low", "high"]),
        cap("airpurifier.oscillating", "Toggle"),
        cap("airpurifier.direction", "Enum", true, ["forward", "reverse"]),
      ]);
      listeners["percentSetting$Changed"]!(40);
      listeners["fanMode$Changed"]!(FanControl.FanMode.High);
      listeners["rockSetting$Changed"]!({ rockLeftRight: true });
      listeners["airflowDirection$Changed"]!(FanControl.AirflowDirection.Reverse);
      expect(published.flat().map((v) => (v as { key: string }).key)).toEqual([
        "airpurifier.percent",
        "airpurifier.fanMode",
        "airpurifier.oscillating",
        "airpurifier.direction",
      ]);
    });

    it("snaps a percent write to a fan mode when only the mode is controllable, and refuses when neither is", () => {
      const modeOnly = wire([cap("airpurifier.percent", "Number", false), cap("airpurifier.fanMode", "Enum", true, ["low"])]);
      modeOnly.listeners["percentSetting$Changed"]!(20);
      expect(modeOnly.published.flat()).toEqual([{ key: "airpurifier.fanMode", kind: "Enum", tokenValue: "low" }]);

      const neither = wire([
        cap("airpurifier.percent", "Number", false),
        cap("airpurifier.fanMode", "Enum", false),
        cap("airpurifier.oscillating", "Toggle", false),
      ]);
      neither.listeners["percentSetting$Changed"]!(20);
      neither.listeners["fanMode$Changed"]!(FanControl.FanMode.Low);
      neither.listeners["rockSetting$Changed"]!({ rockLeftRight: true });
      expect(neither.published).toEqual([]);
    });
  });
});


describe("Humidifier", () => {
  const caps = [cap("humidifier.isOn", "Toggle"), cap("humidifier.currentHumidity", "Number", false), cap("humidifier.targetHumidity", "Number"), cap("humidifier.mode", "OpenEnum", true, ["auto", "sleep"])];
  const d = descriptor("Humidifier", caps);

  it("isOn → OnOff; currentHumidity → RelativeHumidityMeasurement MeasuredValue (×100); targetHumidity → raw", () => {
    const proj = humidifierMapper.stateToAttributes(M_SINGLE, {
      "humidifier.isOn": { kind: "Toggle", toggle: true },
      "humidifier.currentHumidity": { kind: "Number", number: 45 },
      "humidifier.targetHumidity": { kind: "Number", number: 60 },
    }, d);
    expect(applied(proj, "onOff", "onOff")).toBe(true);
    expect(applied(proj, "relativeHumidityMeasurement", "measuredValue")).toBe(4500);
    expect(rawValue(proj, "targetHumidity")).toBe("60");
  });

  it("mode → ModeSelect CurrentMode (index) + raw mirror", () => {
    const proj = humidifierMapper.stateToAttributes(M_SINGLE, { "humidifier.mode": { kind: "OpenEnum", text: "sleep" } }, d);
    expect(applied(proj, "modeSelect", "currentMode")).toBe(1);
    expect(rawValue(proj, "mode")).toBe("sleep");
  });
});


describe("WaterHeater", () => {
  const caps = [cap("waterheater.isOn", "Toggle"), cap("waterheater.currentTemperature", "Number", false), cap("waterheater.targetTemperature", "Number"), cap("waterheater.mode", "OpenEnum", true, ["eco", "boost"]), cap("waterheater.awayMode", "Toggle")];
  const d = descriptor("WaterHeater", caps);

  it("currentTemp → Thermostat LocalTemperature (×100); targetTemp → OccupiedHeatingSetpoint (×100)", () => {
    const proj = waterHeaterMapper.stateToAttributes(M_SINGLE, {
      "waterheater.currentTemperature": { kind: "Number", number: 55 },
      "waterheater.targetTemperature": { kind: "Number", number: 60 },
    }, d);
    expect(applied(proj, "thermostat", "localTemperature")).toBe(5500);
    expect(applied(proj, "thermostat", "occupiedHeatingSetpoint")).toBe(6000);
  });

  it("mode → WaterHeaterMode CurrentMode (offset past base Off/Manual) + raw; awayMode → raw", () => {
    const proj = waterHeaterMapper.stateToAttributes(M_SINGLE, {
      "waterheater.mode": { kind: "OpenEnum", text: "boost" },
      "waterheater.awayMode": { kind: "Toggle", toggle: true },
    }, d);
    expect(applied(proj, "waterHeaterMode", "currentMode")).toBe(3);
    expect(rawValue(proj, "mode")).toBe("boost");
    expect(rawValue(proj, "awayMode")).toBe("on");
  });

  it("LCD Thermostat fallback endpoint appears ONLY when composeLcdFallback is on, carrying only temps", () => {
    expect(waterHeaterMapper.matterEndpoints(device("WaterHeater", caps))).toHaveLength(1);
    const withFallback = waterHeaterMapper.matterEndpoints(device("WaterHeater", caps), { config: { composeLcdFallback: true } });
    expect(withFallback).toHaveLength(2);
    const fallbackMember = withFallback[1]!.member;
    expect(fallbackMember.kind).toBe("channel");
    const proj = waterHeaterMapper.stateToAttributes(fallbackMember, {
      "waterheater.targetTemperature": { kind: "Number", number: 60 },
      "waterheater.mode": { kind: "OpenEnum", text: "boost" },
    }, d);
    expect(applied(proj, "thermostat", "occupiedHeatingSetpoint")).toBe(6000);
    expect(applied(proj, "waterHeaterMode", "currentMode")).toBeUndefined();
    expect(rawValue(proj, "mode")).toBeUndefined();
  });
});


describe("Vacuum", () => {
  const caps = [cap("vacuum.activity", "Enum", false), cap("vacuum.command", "Enum", true, ["start", "pause", "stop", "return_to_base", "locate"]), cap("vacuum.fanSpeed", "OpenEnum", true, ["quiet", "turbo"]), cap("vacuum.batteryLevel", "Number", false)];
  const d = descriptor("Vacuum", caps);

  it("activity cleaning → RvcOperationalState Running(1) + RvcRunMode Cleaning(1); docked → Docked(66)+Idle(0)", () => {
    const cleaning = vacuumMapper.stateToAttributes(M_SINGLE, { "vacuum.activity": { kind: "Enum", text: "cleaning" } }, d);
    expect(applied(cleaning, "rvcOperationalState", "operationalState")).toBe(1);
    expect(applied(cleaning, "rvcRunMode", "currentMode")).toBe(1);
    const docked = vacuumMapper.stateToAttributes(M_SINGLE, { "vacuum.activity": { kind: "Enum", text: "docked" } }, d);
    expect(applied(docked, "rvcOperationalState", "operationalState")).toBe(66);
    expect(applied(docked, "rvcRunMode", "currentMode")).toBe(0);
  });

  it("fanSpeed in AllowedTokens → RvcCleanMode CurrentMode (index); unknown option → raw", () => {
    expect(applied(vacuumMapper.stateToAttributes(M_SINGLE, { "vacuum.fanSpeed": { kind: "OpenEnum", text: "turbo" } }, d), "rvcCleanMode", "currentMode")).toBe(1);
    expect(rawValue(vacuumMapper.stateToAttributes(M_SINGLE, { "vacuum.fanSpeed": { kind: "OpenEnum", text: "eco-extra" } }, d), "fanSpeed")).toBe("eco-extra");
  });

  function cleanModes(tokens: readonly string[]): Array<{ label: string; mode: number; modeTags: Array<{ value: number }> }> {
    const caps = [cap("vacuum.fanSpeed", "OpenEnum", true, tokens)];
    const defaults = vacuumMapper.matterEndpoints(device("Vacuum", caps))[0]!.defaults as {
      rvcCleanMode?: { supportedModes: Array<{ label: string; mode: number; modeTags: Array<{ value: number }> }> };
    };
    return defaults.rvcCleanMode!.supportedModes;
  }

  function tagsOf(tokens: readonly string[], token: string): number[] {
    return cleanModes(tokens).find((m) => m.label === token)!.modeTags.map((t) => t.value);
  }

  it("a vacuum-only clean mode is tagged Vacuum and NOT Mop", () => {
    const tags = tagsOf(["Vacuum-Only"], "Vacuum-Only");
    expect(tags).toContain(RvcCleanMode.ModeTag.Vacuum);
    expect(tags).not.toContain(RvcCleanMode.ModeTag.Mop);
  });

  it("a mode naming both jobs is tagged Vacuum AND Mop", () => {
    const tags = tagsOf(["Vacuum & Mop"], "Vacuum & Mop");
    expect(tags).toContain(RvcCleanMode.ModeTag.Vacuum);
    expect(tags).toContain(RvcCleanMode.ModeTag.Mop);
  });

  it("a mode naming an ORDER between the two is tagged VacuumThenMop, not the pair", () => {
    expect(tagsOf(["Vacuum-Only", "Mop after Vacuum"], "Mop after Vacuum")).toEqual([RvcCleanMode.ModeTag.VacuumThenMop]);
  });

  it("a mop-only mode is tagged Mop and NOT Vacuum", () => {
    const tags = tagsOf(["Mopping"], "Mopping");
    expect(tags).toContain(RvcCleanMode.ModeTag.Mop);
    expect(tags).not.toContain(RvcCleanMode.ModeTag.Vacuum);
  });

  it("an intensity word rides ALONGSIDE the namespace tag, never instead of it", () => {
    const tags = tagsOf(["Quiet"], "Quiet");
    expect(tags).toContain(RvcCleanMode.ModeTag.Quiet);
    expect(tags).toContain(RvcCleanMode.ModeTag.Vacuum);
  });

  it("a token nobody can read still carries a namespace tag, so the mode still names a job", () => {
    expect(tagsOf(["zx-9"], "zx-9")).toEqual([RvcCleanMode.ModeTag.Vacuum]);
  });

  it("the label stays the device's own token, verbatim", () => {
    expect(cleanModes(["Vacuum & Mop", "Vacuum-Only"]).map((m) => m.label)).toEqual(["Vacuum & Mop", "Vacuum-Only"]);
  });

  function modeCaps(options: CapabilityOption[] | null, tokens: readonly string[] = ["Vacuum", "Mop"]): CapabilityAvailability[] {
    return [{ ...cap("vacuum.fanSpeed", "OpenEnum", true, tokens), options }];
  }

  function rvcCleanMode(caps: CapabilityAvailability[]): { supportedModes: Array<{ label: string; mode: number; modeTags: Array<{ value: number }> }>; currentMode: number } {
    return (vacuumMapper.matterEndpoints(device("Vacuum", caps))[0]!.defaults as {
      rvcCleanMode: { supportedModes: Array<{ label: string; mode: number; modeTags: Array<{ value: number }> }>; currentMode: number };
    }).rvcCleanMode;
  }

  it("clean modes whose source forwards a usable number for EVERY mode publish those numbers", () => {
    const modes = rvcCleanMode(modeCaps([{ token: "Vacuum", sourceId: "1" }, { token: "Mop", sourceId: "7" }]));
    expect(modes.supportedModes.map((m) => m.mode)).toEqual([1, 7]);
    expect(modes.currentMode).toBe(1);
  });

  it.each([
    ["a mode past uint8", ["1", "256"]],
    ["a duplicated number", ["4", "4"]],
    ["a missing number", ["1", undefined]],
  ])("%s sends the WHOLE list back to positions", (_why, ids) => {
    const options = ["Vacuum", "Mop"].map((token, i) => (ids[i] === undefined ? { token } : { token, sourceId: ids[i]! }));
    const modes = rvcCleanMode(modeCaps(options));
    expect(modes.supportedModes.map((m) => m.mode)).toEqual([0, 1]);
    expect(modes.currentMode).toBe(0);
  });

  it("fanSpeed state projects to the vendor mode number", () => {
    const d = descriptor("Vacuum", modeCaps([{ token: "Vacuum", sourceId: "1" }, { token: "Mop", sourceId: "7" }]));
    expect(applied(vacuumMapper.stateToAttributes(M_SINGLE, { "vacuum.fanSpeed": { kind: "OpenEnum", text: "Mop" } }, d), "rvcCleanMode", "currentMode")).toBe(7);
  });

  it("canonical meaning becomes the mode tags, overriding the name heuristic", () => {
    const modes = rvcCleanMode(modeCaps([{ token: "Vacuum", semantics: ["mop", "quiet"] }]));
    expect(modes.supportedModes[0]!.modeTags.map((t) => t.value)).toEqual([RvcCleanMode.ModeTag.Mop, RvcCleanMode.ModeTag.Quiet]);
  });

  it("meaning with no cleaning tag gains Vacuum, so the mode still names a job", () => {
    const modes = rvcCleanMode(modeCaps([{ token: "Mop", semantics: ["max"] }]));
    expect(modes.supportedModes[1]!.modeTags.map((t) => t.value)).toEqual([RvcCleanMode.ModeTag.Vacuum, RvcCleanMode.ModeTag.Max]);
  });

  it("an option without usable meaning keeps the name heuristic", () => {
    const modes = rvcCleanMode(modeCaps([{ token: "Mop", semantics: ["not-a-tag"] }]));
    expect(modes.supportedModes[1]!.modeTags.map((t) => t.value)).toEqual([RvcCleanMode.ModeTag.Mop]);
  });

  it("the largest uint8 is a usable mode number", () => {
    const modes = rvcCleanMode(modeCaps([{ token: "Vacuum", sourceId: "0" }, { token: "Mop", sourceId: "255" }]));
    expect(modes.supportedModes.map((m) => m.mode)).toEqual([0, 255]);
  });

  it("clean modes with options: null are numbered by position", () => {
    expect(rvcCleanMode(modeCaps(null)).supportedModes.map((m) => m.mode)).toEqual([0, 1]);
  });

  it("a list whose meaning names neither Vacuum nor Mop gives the first mode Vacuum", () => {
    const modes = rvcCleanMode(modeCaps([
      { token: "Vacuum", semantics: ["deep_clean"] },
      { token: "Mop", semantics: ["vacuum_then_mop", "quiet"] },
    ]));
    expect(modes.supportedModes.map((m) => m.modeTags.map((t) => t.value))).toEqual([
      [RvcCleanMode.ModeTag.Vacuum, RvcCleanMode.ModeTag.DeepClean],
      [RvcCleanMode.ModeTag.VacuumThenMop, RvcCleanMode.ModeTag.Quiet],
    ]);
  });

  it("a list whose names imply neither Vacuum nor Mop gives the first mode Vacuum", () => {
    expect(cleanModes(["Deep", "Vacuum then mop"]).map((m) => m.modeTags.map((t) => t.value))).toEqual([
      [RvcCleanMode.ModeTag.Vacuum, RvcCleanMode.ModeTag.DeepClean],
      [RvcCleanMode.ModeTag.VacuumThenMop],
    ]);
  });

  function warnings(build: () => void): unknown[][] {
    const spy = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      build();
      return spy.mock.calls.filter((c) => c[0] === "[matter-bridge] bridge.vendor_ids_unusable");
    } finally {
      spy.mockRestore();
    }
  }

  it("unusable vendor mode numbers are reported, naming the key", () => {
    const calls = warnings(() => rvcCleanMode(modeCaps([{ token: "Vacuum", sourceId: "1" }, { token: "Mop" }])));
    expect(calls).toHaveLength(1);
    expect(calls[0]![1]).toMatchObject({ keys: ["vacuum.fanSpeed"] });
  });

  it("clean modes with no options fall back to positions silently", () => {
    expect(warnings(() => rvcCleanMode(modeCaps(null)))).toHaveLength(0);
  });

  const ROOMS = ["Łazienka", "Sypialnia", "Korytarz"];
  const roomCaps = (tokens: readonly string[] = ROOMS) => [
    cap("vacuum.selectedAreas", "TokenSet", true, tokens),
    cap("vacuum.currentArea", "OpenEnum", false, tokens),
  ];

  function supportedAreas(tokens: readonly string[] = ROOMS): Array<{ areaId: number; mapId: number | null; areaInfo: { locationInfo: { locationName: string } | null } }> {
    const defaults = vacuumMapper.matterEndpoints(device("Vacuum", roomCaps(tokens)))[0]!.defaults as {
      serviceArea?: { supportedAreas: Array<{ areaId: number; mapId: number | null; areaInfo: { locationInfo: { locationName: string } | null } }> };
    };
    return defaults.serviceArea?.supportedAreas ?? [];
  }

  function areaIdOf(room: string, tokens: readonly string[] = ROOMS): number {
    return supportedAreas(tokens).find((a) => a.areaInfo.locationInfo?.locationName === room)!.areaId;
  }

  it("rooms → one ServiceArea supported area per room, named, on no map", () => {
    const areas = supportedAreas();
    expect(areas.map((a) => a.areaInfo.locationInfo?.locationName)).toEqual(ROOMS);
    expect(areas.every((a) => a.mapId === null)).toBe(true);
    expect(new Set(areas.map((a) => a.areaId)).size).toBe(ROOMS.length);
  });

  it("an AreaId follows the room NAME, so reordering or adding rooms never repoints an existing one", () => {
    const before = areaIdOf("Sypialnia");
    expect(areaIdOf("Sypialnia", ["Kuchnia", "Korytarz", "Sypialnia", "Łazienka"])).toBe(before);
  });

  it("two rooms sharing a name collapse to one area, because matter.js rejects a duplicate AreaInfo", () => {
    expect(supportedAreas(["Sypialnia", "Sypialnia"]).map((a) => a.areaInfo.locationInfo?.locationName)).toEqual(["Sypialnia"]);
  });

  function labelled(labels: Record<string, string> | undefined, tokens: readonly string[] = ROOMS): Array<{ areaId: number; name: string }> {
    const defaults = vacuumMapper.matterEndpoints(device("Vacuum", roomCaps(tokens), labels === undefined ? {} : { areaLabels: labels }))[0]!.defaults as {
      serviceArea: { supportedAreas: Array<{ areaId: number; areaInfo: { locationInfo: { locationName: string } } }> };
    };
    return defaults.serviceArea.supportedAreas.map((a) => ({ areaId: a.areaId, name: a.areaInfo.locationInfo.locationName }));
  }

  it("an area with an admin label shows the label, and every other area keeps its token", () => {
    expect(labelled({ Sypialnia: "Master bedroom" }).map((a) => a.name)).toEqual(["Łazienka", "Master bedroom", "Korytarz"]);
  });

  it("a label is trimmed, and a blank one falls back to the token", () => {
    expect(labelled({ Łazienka: "  Bath  ", Sypialnia: "   " }).map((a) => a.name)).toEqual(["Bath", "Sypialnia", "Korytarz"]);
  });

  it("a label for an area the device does not report is ignored", () => {
    expect(labelled({ Strych: "Attic" }).map((a) => a.name)).toEqual(ROOMS);
  });

  it("a token named like a built-in object property is not mistaken for a label", () => {
    expect(labelled({}, ["constructor", "toString"]).map((a) => a.name)).toEqual(["constructor", "toString"]);
  });

  it("renaming an area keeps every AreaId, so a selection a controller stored still points at it", () => {
    const before = labelled(undefined).map((a) => a.areaId);
    expect(labelled({ Sypialnia: "Master bedroom" }).map((a) => a.areaId)).toEqual(before);
    expect(labelled({ Sypialnia: "Guest room", Korytarz: "Hall" }).map((a) => a.areaId)).toEqual(before);
  });

  it("selection still maps through the token after a rename", () => {
    const d = descriptor("Vacuum", roomCaps());
    const renamed = labelled({ Sypialnia: "Master bedroom" }).find((a) => a.name === "Master bedroom")!;
    const projected = vacuumMapper.stateToAttributes(M_SINGLE, { "vacuum.selectedAreas": { kind: "TokenSet", tokens: ["Sypialnia"] } }, d);
    expect(applied(projected, "serviceArea", "selectedAreas")).toEqual([renamed.areaId]);
  });

  it("two labels that are the same name both fall back to their tokens, whatever the list order", () => {
    expect(labelled({ Łazienka: "Bath", Sypialnia: "Bath" }).map((a) => a.name)).toEqual(ROOMS);
    expect(labelled({ Łazienka: "Bath", Sypialnia: "Bath" }, [...ROOMS].reverse()).map((a) => a.name)).toEqual([...ROOMS].reverse());
  });

  it("a label equal to another area's token falls back, and the unlabelled area keeps its name", () => {
    expect(labelled({ Sypialnia: "Korytarz" }).map((a) => a.name)).toEqual(ROOMS);
  });

  it("two areas that swap names keep them, because the names stay distinct", () => {
    expect(labelled({ Łazienka: "Sypialnia", Sypialnia: "Łazienka" }).map((a) => a.name)).toEqual(["Sypialnia", "Łazienka", "Korytarz"]);
  });

  it("a fallback token that clashes with another label drops that label too, so names stay distinct", () => {
    expect(labelled({ Łazienka: "Sypialnia", Sypialnia: "Korytarz" }).map((a) => a.name)).toEqual(ROOMS);
  });

  it("a label longer than ServiceArea allows falls back to the token instead of costing the endpoint", () => {
    expect(labelled({ Łazienka: "ł".repeat(65) })[0]!.name).toBe("Łazienka");
    expect(labelled({ Łazienka: "ł".repeat(64) })[0]!.name).toBe("ł".repeat(64));
  });

  it("a device with no room tokens composes NO ServiceArea cluster", () => {
    const caps = [cap("vacuum.selectedAreas", "TokenSet", true, [])];
    expect(vacuumMapper.matterEndpoints(device("Vacuum", caps))[0]!.defaults?.["serviceArea"]).toBeUndefined();
  });

  it("selectedAreas → ServiceArea SelectedAreas as ids, and rooms ride no raw entry any more", () => {
    const d = descriptor("Vacuum", roomCaps());
    const proj = vacuumMapper.stateToAttributes(M_SINGLE, {
      "vacuum.selectedAreas": { kind: "TokenSet", tokens: ["Korytarz", "Łazienka"] },
    }, d);
    expect(applied(proj, "serviceArea", "selectedAreas")).toEqual([areaIdOf("Korytarz"), areaIdOf("Łazienka")]);
    expect(rawValue(proj, "selectedAreas")).toBeUndefined();
  });

  it("a selected room the descriptor never declared is DROPPED — matter.js rejects an unsupported id", () => {
    const d = descriptor("Vacuum", roomCaps());
    const proj = vacuumMapper.stateToAttributes(M_SINGLE, {
      "vacuum.selectedAreas": { kind: "TokenSet", tokens: ["Korytarz", "Strych"] },
    }, d);
    expect(applied(proj, "serviceArea", "selectedAreas")).toEqual([areaIdOf("Korytarz")]);
  });

  it("currentArea → ServiceArea CurrentArea; a room off the list reads null, never a stale id", () => {
    const d = descriptor("Vacuum", roomCaps());
    const known = vacuumMapper.stateToAttributes(M_SINGLE, { "vacuum.currentArea": { kind: "OpenEnum", text: "Sypialnia" } }, d);
    expect(applied(known, "serviceArea", "currentArea")).toBe(areaIdOf("Sypialnia"));
    const unknown = vacuumMapper.stateToAttributes(M_SINGLE, { "vacuum.currentArea": { kind: "OpenEnum", text: "Strych" } }, d);
    expect(applied(unknown, "serviceArea", "currentArea")).toBeNull();
  });

  function withOptions(c: CapabilityAvailability, options: CapabilityOption[] | null): CapabilityAvailability {
    return { ...c, options };
  }

  function vendorRoomCaps(ids: ReadonlyArray<string | undefined>, tokens: readonly string[] = ROOMS): CapabilityAvailability[] {
    const options = tokens.map((token, i) => (ids[i] === undefined ? { token } : { token, sourceId: ids[i]! }));
    return roomCaps(tokens).map((c) => withOptions(c, options));
  }

  function areaIdsFor(caps: CapabilityAvailability[]): number[] {
    const defaults = vacuumMapper.matterEndpoints(device("Vacuum", caps))[0]!.defaults as {
      serviceArea: { supportedAreas: Array<{ areaId: number }> };
    };
    return defaults.serviceArea.supportedAreas.map((a) => a.areaId);
  }

  const HASHED = () => ROOMS.map((room) => areaIdOf(room));

  it("rooms whose source forwards a usable id for EVERY room publish those ids", () => {
    expect(areaIdsFor(vendorRoomCaps(["3", "11", "42"]))).toEqual([3, 11, 42]);
  });

  it("selectedAreas and currentArea project through the vendor ids too", () => {
    const d = descriptor("Vacuum", vendorRoomCaps(["3", "11", "42"]));
    const proj = vacuumMapper.stateToAttributes(M_SINGLE, {
      "vacuum.selectedAreas": { kind: "TokenSet", tokens: ["Korytarz", "Łazienka"] },
      "vacuum.currentArea": { kind: "OpenEnum", text: "Sypialnia" },
    }, d);
    expect(applied(proj, "serviceArea", "selectedAreas")).toEqual([42, 3]);
    expect(applied(proj, "serviceArea", "currentArea")).toBe(11);
  });

  it("a room id carried only on currentArea still counts", () => {
    const options = ROOMS.map((token, i) => ({ token, sourceId: String(i + 5) }));
    const caps = [cap("vacuum.selectedAreas", "TokenSet", true, ROOMS), withOptions(cap("vacuum.currentArea", "OpenEnum", false, ROOMS), options)];
    expect(areaIdsFor(caps)).toEqual([5, 6, 7]);
  });

  it.each([
    ["one room without an id", ["3", undefined, "42"]],
    ["a non-numeric id", ["3", "a1", "42"]],
    ["a non-canonical id", ["3", "011", "42"]],
    ["a signed id", ["3", "-1", "42"]],
    ["an id past uint32", ["3", "4294967296", "42"]],
    ["a duplicated id", ["3", "3", "42"]],
  ])("%s sends the WHOLE list back to name-derived ids", (_why, ids) => {
    expect(areaIdsFor(vendorRoomCaps(ids))).toEqual(HASHED());
  });

  it("options: null reads exactly as options absent", () => {
    expect(areaIdsFor(roomCaps().map((c) => withOptions(c, null)))).toEqual(HASHED());
  });

  it("the largest uint32 is a usable id", () => {
    expect(areaIdsFor(vendorRoomCaps(["0", "4294967295", "42"]))).toEqual([0, 4294967295, 42]);
  });

  it("a room given different ids by selectedAreas and currentArea sends the WHOLE list back to name-derived ids", () => {
    const selected = ROOMS.map((token, i) => ({ token, sourceId: String(i + 5) }));
    const current = ROOMS.map((token, i) => ({ token, sourceId: String(i === 1 ? 99 : i + 5) }));
    const caps = [withOptions(cap("vacuum.selectedAreas", "TokenSet", true, ROOMS), selected), withOptions(cap("vacuum.currentArea", "OpenEnum", false, ROOMS), current)];
    expect(areaIdsFor(caps)).toEqual(HASHED());
  });

  it("unusable room ids are reported naming both room keys; rooms with no options fall back silently", () => {
    const calls = warnings(() => areaIdsFor(vendorRoomCaps(["3", undefined, "42"])));
    expect(calls).toHaveLength(1);
    expect(calls[0]![1]).toMatchObject({ keys: ["vacuum.selectedAreas", "vacuum.currentArea"] });
    expect(warnings(() => areaIdsFor(roomCaps()))).toHaveLength(0);
  });

  it("batteryLevel → PowerSource BatPercentRemaining (×2)", () => {
    expect(applied(vacuumMapper.stateToAttributes(M_SINGLE, { "vacuum.batteryLevel": { kind: "Number", number: 50 } }, d), "powerSource", "batPercentRemaining")).toBe(100);
  });
});


describe("MediaPlayer", () => {
  const caps = [
    cap("mediaplayer.volume", "Number"),
    cap("mediaplayer.isMuted", "Toggle"),
    cap("mediaplayer.state", "Enum", false),
    cap("mediaplayer.command", "Enum", true, ["play", "pause", "stop", "next", "previous"]),
    cap("mediaplayer.position", "Number", true),
    cap("mediaplayer.duration", "Number", false),
    cap("mediaplayer.mediaTitle", "Text", false),
    cap("mediaplayer.mediaArtist", "Text", false),
    cap("mediaplayer.source", "OpenEnum", true, ["hdmi1", "spotify"]),
    cap("mediaplayer.soundMode", "OpenEnum", true, ["stereo", "surround"]),
  ];
  const d = descriptor("MediaPlayer", caps);

  it("volume → LevelControl; isMuted true → OnOff false (Off=muted); state playing → MediaPlayback Playing(0)", () => {
    const proj = mediaPlayerMapper.stateToAttributes(M_SINGLE, {
      "mediaplayer.volume": { kind: "Number", number: 100 },
      "mediaplayer.isMuted": { kind: "Toggle", toggle: true },
      "mediaplayer.state": { kind: "Enum", text: "playing" },
    }, d);
    expect(applied(proj, "levelControl", "currentLevel")).toBe(254);
    expect(applied(proj, "onOff", "onOff")).toBe(false);
    expect(applied(proj, "mediaPlayback", "currentState")).toBe(0);
  });

  it("position (s) → SampledPosition.position (ms); duration (s) → Duration (ms)", () => {
    const proj = mediaPlayerMapper.stateToAttributes(M_SINGLE, {
      "mediaplayer.position": { kind: "Number", number: 30 },
      "mediaplayer.duration": { kind: "Number", number: 200 },
    }, d);
    expect(applied(proj, "mediaPlayback", "sampledPosition")).toEqual({ updatedAt: 0, position: 30000 });
    expect(applied(proj, "mediaPlayback", "duration")).toBe(200000);
  });

  it("title/artist/source/soundMode ride raw; source/soundMode ALSO set their cluster index", () => {
    const proj = mediaPlayerMapper.stateToAttributes(M_SINGLE, {
      "mediaplayer.mediaTitle": { kind: "Text", text: "Song" },
      "mediaplayer.mediaArtist": { kind: "Text", text: "Artist" },
      "mediaplayer.source": { kind: "OpenEnum", text: "spotify" },
      "mediaplayer.soundMode": { kind: "OpenEnum", text: "surround" },
    }, d);
    expect(rawValue(proj, "mediaTitle")).toBe("Song");
    expect(rawValue(proj, "mediaArtist")).toBe("Artist");
    expect(applied(proj, "mediaInput", "currentInput")).toBe(1);
    expect(rawValue(proj, "source")).toBe("spotify");
    expect(applied(proj, "modeSelect", "currentMode")).toBe(1);
  });

  it("LCD OnOff+Level fallback appears ONLY when composeLcdFallback is on, carrying power+volume only", () => {
    expect(mediaPlayerMapper.matterEndpoints(device("MediaPlayer", caps))).toHaveLength(1);
    const withFallback = mediaPlayerMapper.matterEndpoints(device("MediaPlayer", caps), { config: { composeLcdFallback: true } });
    expect(withFallback).toHaveLength(2);
    const proj = mediaPlayerMapper.stateToAttributes(withFallback[1]!.member, {
      "mediaplayer.volume": { kind: "Number", number: 50 },
      "mediaplayer.state": { kind: "Enum", text: "playing" },
    }, d);
    expect(applied(proj, "levelControl", "currentLevel")).toBeDefined();
    expect(applied(proj, "mediaPlayback", "currentState")).toBeUndefined();
  });
});


describe("AlarmControlPanel", () => {
  const tokens = ["disarmed", "armed_home", "armed_away", "arming", "pending", "triggered"];
  const caps = [cap("alarmcontrolpanel.state", "Enum", true, tokens), cap("alarmcontrolpanel.batteryLow", "Toggle", false)];
  const d = descriptor("AlarmControlPanel", caps);

  it("armTargets filters transitional/triggered out of the writable ModeSelect SupportedModes", () => {
    expect(armTargets(d)).toEqual(["disarmed", "armed_home", "armed_away"]);
  });

  it("a writable state token → ModeSelect CurrentMode index; triggered → BooleanState StateValue=true", () => {
    const armed = alarmControlPanelMapper.stateToAttributes(M_SINGLE, { "alarmcontrolpanel.state": { kind: "Enum", text: "armed_away" } }, d);
    expect(applied(armed, "modeSelect", "currentMode")).toBe(2);
    expect(applied(armed, "booleanState", "stateValue")).toBe(false);

    const triggered = alarmControlPanelMapper.stateToAttributes(M_SINGLE, { "alarmcontrolpanel.state": { kind: "Enum", text: "triggered" } }, d);
    expect(applied(triggered, "booleanState", "stateValue")).toBe(true);
  });

  it("a transitional token (arming) → nearest-armed CurrentMode + raw `transition`", () => {
    const proj = alarmControlPanelMapper.stateToAttributes(M_SINGLE, { "alarmcontrolpanel.state": { kind: "Enum", text: "arming" } }, d);
    expect(applied(proj, "modeSelect", "currentMode")).toBe(1);
    expect(rawValue(proj, "transition")).toBe("arming");
  });
});


describe("SceneController", () => {
  it("fans out one Generic Switch endpoint per button (buttonCount from unmappedProperties)", () => {
    const dev = device("SceneController", [], {
      unmappedProperties: [{ key: "buttonCount", valueType: "Number", currentValue: "4", writable: false }],
    });
    expect(buttonCountOf(dev)).toBe(4);
    const plans = sceneControllerMapper.matterEndpoints(dev);
    expect(plans).toHaveLength(4);
    expect(plans.map((p) => p.member.kind)).toEqual(["button", "button", "button", "button"]);
    expect(plans.map((p) => (p.member.index))).toEqual([0, 1, 2, 3]);
  });

  it("defaults to a single button when no buttonCount marker is present", () => {
    expect(sceneControllerMapper.matterEndpoints(device("SceneController", []))).toHaveLength(1);
  });

  it("a `scenecontroller.button` index momentarily sets CurrentPosition=1 on the matching button endpoint only", () => {
    const button1: MemberRef = { reeveDeviceId: "11110000-2222-3333-4444-555566667777", kind: "button", index: 1 };
    const button2: MemberRef = { reeveDeviceId: "11110000-2222-3333-4444-555566667777", kind: "button", index: 2 };
    const d = descriptor("SceneController", []);
    expect(applied(sceneControllerMapper.stateToAttributes(button1, { "scenecontroller.button": { kind: "Number", number: 1 } }, d), "switch", "currentPosition")).toBe(1);
    expect(applied(sceneControllerMapper.stateToAttributes(button2, { "scenecontroller.button": { kind: "Number", number: 1 } }, d), "switch", "currentPosition")).toBe(0);
  });

  it("the canonical `scenecontroller.channels` list drives the fan-out and wins over the buttonCount marker", () => {
    const withChannels = device("SceneController", [
      { key: "scenecontroller.channels", kind: "Channel", controllable: false, label: "Buttons", channelLabels: [
        { index: 0, label: "On" },
        { index: 1, label: "Off" },
      ], isCritical: false },
    ], {
      unmappedProperties: [{ key: "buttonCount", valueType: "Number", currentValue: "5", writable: false }],
    });
    expect(buttonCountOf(withChannels)).toBe(2);
    const plans = sceneControllerMapper.matterEndpoints(withChannels);
    expect(plans.map((p) => p.label)).toEqual(["Test On", "Test Off"]);
  });

  it("declared non-controllable scene buttons stay exposed with their declared numbers", () => {
    const dev = device("SceneController", [{
      ...cap("scenecontroller.channels", "Channel", false),
      channels: [
        { number: 2, sourceId: "a", label: "Top", controllable: false },
        { number: 9, sourceId: "b", label: "Bottom", controllable: false },
      ],
    }]);
    const plans = sceneControllerMapper.matterEndpoints(dev);
    expect(plans.map((plan) => plan.member.index)).toEqual([2, 9]);
    expect(plans.map((plan) => plan.label)).toEqual(["Test Top", "Test Bottom"]);
  });

  it("channel labels and equivalent declarations produce identical endpoint members", () => {
    const labelled = device("SceneController", [{
      ...cap("scenecontroller.channels", "Channel", false),
      channelLabels: [{ index: 0, label: "Top" }, { index: 1, label: "Bottom" }],
    }]);
    const declared = device("SceneController", [{
      ...cap("scenecontroller.channels", "Channel", false),
      channels: [
        { number: 0, sourceId: "a", label: "Top", controllable: false },
        { number: 1, sourceId: "b", label: "Bottom", controllable: false },
      ],
    }]);
    expect(sceneControllerMapper.matterEndpoints(labelled).map((p) => p.member))
      .toEqual(sceneControllerMapper.matterEndpoints(declared).map((p) => p.member));
  });

  it("battery telemetry composes PowerSource on the first declared button only", () => {
    const dev = device("SceneController", [
      cap("scenecontroller.batteryLevel", "Number", false),
      cap("scenecontroller.batteryLow", "Toggle", false),
    ], {
      unmappedProperties: [{ key: "buttonCount", valueType: "Number", currentValue: "3", writable: false }],
    });
    const plans = sceneControllerMapper.matterEndpoints(dev);
    expect(plans).toHaveLength(3);
    expect((plans[0]!.defaults as { powerSource?: unknown }).powerSource).toBeDefined();
    expect((plans[1]!.defaults as { powerSource?: unknown }).powerSource).toBeUndefined();
    expect((plans[2]!.defaults as { powerSource?: unknown }).powerSource).toBeUndefined();
  });

  it("a remote with no battery capability composes no PowerSource at all", () => {
    const plans = sceneControllerMapper.matterEndpoints(device("SceneController", []));
    expect((plans[0]!.defaults as { powerSource?: unknown }).powerSource).toBeUndefined();
  });

  it("batteryLevel → BatPercentRemaining (×2) and batteryLow → BatChargeLevel, on the first declared button", () => {
    const d = descriptor("SceneController", [
      cap("scenecontroller.batteryLevel", "Number", false),
      cap("scenecontroller.batteryLow", "Toggle", false),
    ]);
    const button0: MemberRef = { reeveDeviceId: "11110000-2222-3333-4444-555566667777", kind: "button", index: 0 };
    const button1: MemberRef = { reeveDeviceId: "11110000-2222-3333-4444-555566667777", kind: "button", index: 1 };
    const frame = {
      "scenecontroller.batteryLevel": { kind: "Number" as const, number: 42 },
      "scenecontroller.batteryLow": { kind: "Toggle" as const, toggle: true },
    };

    const p0 = sceneControllerMapper.stateToAttributes(button0, frame, d);
    expect(applied(p0, "powerSource", "batPercentRemaining")).toBe(84);
    expect(applied(p0, "powerSource", "batChargeLevel")).toBe(PowerSource.BatChargeLevel.Warning);

    const p1 = sceneControllerMapper.stateToAttributes(button1, frame, d);
    expect(applied(p1, "powerSource", "batPercentRemaining")).toBeUndefined();
    expect(applied(p1, "powerSource", "batChargeLevel")).toBeUndefined();
  });

  it("batteryLow=false reports Ok (an undeclared capability writes nothing)", () => {
    const d = descriptor("SceneController", [cap("scenecontroller.batteryLow", "Toggle", false)]);
    const button0: MemberRef = { reeveDeviceId: "11110000-2222-3333-4444-555566667777", kind: "button", index: 0 };
    const proj = sceneControllerMapper.stateToAttributes(button0, { "scenecontroller.batteryLow": { kind: "Toggle", toggle: false } }, d);
    expect(applied(proj, "powerSource", "batChargeLevel")).toBe(PowerSource.BatChargeLevel.Ok);
    expect(applied(proj, "powerSource", "batPercentRemaining")).toBeUndefined();
  });
});


describe("Reeve Scenes — routed via the Unknown lane", () => {
  const sceneDevice = device("Unknown", [], {
    logicalDeviceId: "aaaa1111-2222-3333-4444-555566667777",
    unmappedProperties: [
      { key: "reeve.kind", valueType: "String", currentValue: "scene", writable: false },
      { key: "reeve.sceneId", valueType: "String", currentValue: "scene-guid-42", writable: false },
    ],
  });

  it("the marker is detected and the sceneId is read from `reeve.sceneId`", () => {
    expect(isSceneDevice(sceneDevice)).toBe(true);
    expect(sceneIdOf(sceneDevice)).toBe("scene-guid-42");
    expect(isSceneDevice(device("Unknown", []))).toBe(false);
  });

  it("the Unknown mapper returns a single scene-activator endpoint for a scene pseudo-device", () => {
    const plans = unknownMapper.matterEndpoints(sceneDevice);
    expect(plans).toHaveLength(1);
    expect((plans[0]!.defaults as { onOff?: { onOff: boolean } }).onOff).toEqual({ onOff: false });
  });
});


describe("Unknown", () => {
  it("a device with NO raw properties is skipped (no endpoint)", () => {
    expect(unknownMapper.matterEndpoints(device("Unknown", []))).toHaveLength(0);
  });

  it("a device WITH raw properties → a single raw-only Bridged Node seeding the raw entries", () => {
    const dev = device("Unknown", [], {
      unmappedProperties: [{ key: "vendorBlob", valueType: "String", currentValue: "xyz", writable: false }],
    });
    const plans = unknownMapper.matterEndpoints(dev);
    expect(plans).toHaveLength(1);
    const entries = (plans[0]!.defaults as { reeveRaw?: { entries?: Array<{ key: string; value: string }> } }).reeveRaw?.entries;
    expect(entries).toContainEqual({ key: "vendorBlob", value: "xyz" });
  });
});

const CAMERA_TYPE_ID = 0x0142;
const SNAPSHOT_CAMERA_TYPE_ID = 0x0145;

const CAMERA_CAPS = [cap("camera.streamState", "Enum", false, ["idle", "streaming", "unavailable"])];

describe("Camera (camera / snapshot-camera + raw carriage)", () => {
  it("IS in the default exposable set (the endpoint works: a real camera type + a still-frame transport)", () => {
    expect(CAMERA_DEFAULT_ELIGIBLE).toBe(true);
  });

  it("with NO camera capability → still an endpoint, because snapshot and WebRTC never read the descriptor", () => {
    const plans = cameraMapper.matterEndpoints(device("Camera", []), {
      config: DEFAULT_MAPPER_CONFIG,
      hasWebRtcMediaPlane: true,
    });
    expect(plans).toHaveLength(1);
    expect(plans[0]!.type.deviceType).toBe(CAMERA_TYPE_ID);
  });

  it("with NO camera capability → the raw cluster is composed and simply carries nothing", () => {
    const plans = cameraMapper.matterEndpoints(device("Camera", []));
    const entries = (plans[0]!.defaults as { reeveRaw?: { entries?: unknown[] } }).reeveRaw?.entries;
    expect(entries).toEqual([]);
  });

  it("with NO media plane → a snapshot-camera, because the full type mandates WebRtcTransportProvider", () => {
    const plans = cameraMapper.matterEndpoints(device("Camera", CAMERA_CAPS), {
      config: DEFAULT_MAPPER_CONFIG,
      hasWebRtcMediaPlane: false,
    });
    expect(plans[0]!.type.deviceType).toBe(SNAPSHOT_CAMERA_TYPE_ID);
    expect(plans[0]!.defaults?.["webRtcTransportProvider"]).toBeUndefined();
  });

  it("with a media plane → the full camera type, carrying WebRtcTransportProvider", () => {
    const plans = cameraMapper.matterEndpoints(device("Camera", CAMERA_CAPS), {
      config: DEFAULT_MAPPER_CONFIG,
      hasWebRtcMediaPlane: true,
    });
    expect(plans[0]!.type.deviceType).toBe(CAMERA_TYPE_ID);
    expect(plans[0]!.defaults?.["webRtcTransportProvider"]).toBeDefined();
  });

  it("a mapper called with NO context never over-promises (defaults to the snapshot type)", () => {
    expect(cameraMapper.matterEndpoints(device("Camera", CAMERA_CAPS))[0]!.type.deviceType).toBe(
      SNAPSHOT_CAMERA_TYPE_ID,
    );
  });

  it("declared keys → a single endpoint; values ride Reeve Raw", () => {
    const caps = [
      cap("camera.streamState", "Enum", false, ["idle", "streaming", "unavailable"]),
      cap("camera.motion", "Toggle", false),
      cap("camera.zoom", "Number", true),
    ];
    const plans = cameraMapper.matterEndpoints(device("Camera", caps));
    expect(plans).toHaveLength(1);
    const d = descriptor("Camera", caps);
    const proj = cameraMapper.stateToAttributes(M_SINGLE, {
      "camera.streamState": { kind: "Enum", text: "streaming" },
      "camera.motion": { kind: "Toggle", toggle: true },
      "camera.zoom": { kind: "Number", number: 40 },
    }, d);
    expect(rawValue(proj, "streamState")).toBe("streaming");
    expect(rawValue(proj, "motion")).toBe("true");
    expect(rawValue(proj, "zoom")).toBe("40");
    expect(proj.applied).toHaveLength(0);
  });

  it("a capability the descriptor does NOT declare is skipped even when the frame carries it", () => {
    const caps = [cap("camera.motion", "Toggle", false)];
    const d = descriptor("Camera", caps);
    const proj = cameraMapper.stateToAttributes(M_SINGLE, {
      "camera.motion": { kind: "Toggle", toggle: false },
      "camera.recording": { kind: "Toggle", toggle: true },
    }, d);
    expect(rawValue(proj, "motion")).toBe("false");
    expect(rawValue(proj, "recording")).toBeUndefined();
  });
});


describe("EvCharger", () => {
  const caps = [cap("evcharger.state", "Enum", false, ["plugged_in_charging"]), cap("evcharger.chargingEnabled", "Toggle"), cap("evcharger.power", "Number", false)];

  it("is not bridged: no endpoint and no projection", () => {
    expect(evChargerMapper.matterEndpoints(device("EvCharger", caps))).toHaveLength(0);
    const proj = evChargerMapper.stateToAttributes(M_SINGLE, { "evcharger.power": { kind: "Number", number: 7000 } }, descriptor("EvCharger", caps));
    expect(proj.applied).toHaveLength(0);
  });
});

describe("Channel members the bridge does not model", () => {
  it("an outlet channel brightness does not change what the on/off endpoints project", () => {
    const caps = [cap("outlet.channels", "Channel")];
    const plans = outletMapper.matterEndpoints(device("Outlet", caps, {
      availabilityDescriptor: descriptor("Outlet", [{ ...cap("outlet.channels", "Channel"), channelLabels: [{ index: 0, label: "Plug" }] }]),
    }));
    expect(plans).toHaveLength(1);
    const proj = outletMapper.stateToAttributes(plans[0]!.member, { "outlet.channels[0].brightness": { kind: "Number", number: 40 } }, descriptor("Outlet", caps));
    expect(proj.applied).toHaveLength(0);
  });
});
