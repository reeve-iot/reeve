import { describe, expect, it } from "vitest";

import { RainSensorDevice } from "@matter/main/devices/rain-sensor";
import { WaterFreezeDetectorDevice } from "@matter/main/devices/water-freeze-detector";
import { sensorMapper } from "../src/matter/clusters/sensorMapper.js";
import { channelRef, singleRef } from "../src/matter/identifiers.js";
import type {
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";

const DEVICE_ID = "44440000-2222-3333-4444-555566667777";

function cap(key: string, extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability {
  return { key, kind: "Number", controllable: false, label: key, ...extra, isCritical: extra.isCritical ?? false };
}
function descriptor(caps: CapabilityAvailability[]): CapabilityAvailabilityDescriptor {
  return { deviceType: "Sensor", capabilities: caps };
}
function device(caps: CapabilityAvailability[]): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "Sensor",
    deviceType: "Sensor",
    availability: "Online",
    availabilityDescriptor: descriptor(caps),
  };
}

describe("SensorMapper.matterEndpoints — primary type + compose + fan-out", () => {
  it("temp + humidity + lux → ONE primary endpoint (multiple composed clusters)", () => {
    const plans = sensorMapper.matterEndpoints(device([cap("sensor.temperature"), cap("sensor.humidity"), cap("sensor.illuminance")]));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member).toEqual(singleRef(DEVICE_ID));
    expect(plans[0]!.defaults).toHaveProperty("temperatureMeasurement");
    expect(plans[0]!.defaults).toHaveProperty("relativeHumidityMeasurement");
    expect(plans[0]!.defaults).toHaveProperty("illuminanceMeasurement");
  });

  it("occupancy outranks temperature for the PRIMARY device type but temp still composes", () => {
    const plans = sensorMapper.matterEndpoints(device([cap("sensor.temperature"), cap("sensor.occupancyDetected", { kind: "Toggle" })]));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.defaults).toHaveProperty("occupancySensing");
    expect(plans[0]!.defaults).toHaveProperty("temperatureMeasurement");
  });

  it("contact + leak + tamper → primary (if any measurement) + a BooleanState endpoint per boolean", () => {
    const plans = sensorMapper.matterEndpoints(
      device([
        cap("sensor.temperature"),
        cap("sensor.contactOpen", { kind: "Toggle" }),
        cap("sensor.leakDetected", { kind: "Toggle" }),
        cap("sensor.tamperDetected", { kind: "Toggle" }),
      ]),
    );
    expect(plans).toHaveLength(4);
    const booleanMembers = plans.filter((p) => p.member.kind === "channel");
    expect(booleanMembers.map((p) => p.member.index)).toEqual([0, 1, 2]);
  });

  it("ONLY device-class booleans (no measurement) → no primary endpoint, just boolean endpoints", () => {
    const plans = sensorMapper.matterEndpoints(device([cap("sensor.contactOpen", { kind: "Toggle" })]));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member.kind).toBe("channel");
  });

  it("battery + a device-class boolean → NO phantom temperature endpoint; battery rides the boolean", () => {
    const plans = sensorMapper.matterEndpoints(
      device([
        cap("sensor.batteryLow", { kind: "Toggle" }),
        cap("sensor.batteryLevel"),
        cap("sensor.contactOpen", { kind: "Toggle" }),
      ]),
    );

    expect(plans).toHaveLength(1);
    expect(plans[0]!.member.kind).toBe("channel");
    expect(plans[0]!.defaults).not.toHaveProperty("temperatureMeasurement");
    expect(plans[0]!.defaults).toHaveProperty("powerSource");
  });

  it("battery projects onto the boolean endpoint that hosts it", () => {
    const d = descriptor([
      cap("sensor.batteryLevel"),
      cap("sensor.contactOpen", { kind: "Toggle" }),
    ]);
    const { set } = sensorMapper.stateToAttributes(
      channelRef(DEVICE_ID, 0),
      { "sensor.batteryLevel": { kind: "Number", number: 100 }, "sensor.contactOpen": { kind: "Toggle", toggle: true } },
      d,
    );
    expect(set).toMatchObject({
      booleanState: { stateValue: false },
      powerSource: { batPercentRemaining: 200 },
    });
  });

  it("battery with NO boolean and no measurement still gets an endpoint to live on", () => {
    const plans = sensorMapper.matterEndpoints(device([cap("sensor.batteryLevel")]));
    expect(plans).toHaveLength(1);
    expect(plans[0]!.member.kind).toBe("single");
    expect(plans[0]!.defaults).toHaveProperty("powerSource");
  });
});

describe("SensorMapper.stateToAttributes — Direction A transforms", () => {
  it("temperature 21.5 °C → MeasuredValue 2150 (×100)", () => {
    const d = descriptor([cap("sensor.temperature")]);
    const { set } = sensorMapper.stateToAttributes(singleRef(DEVICE_ID), { "sensor.temperature": { kind: "Number", number: 21.5 } }, d);
    expect((set as { temperatureMeasurement: { measuredValue: number } }).temperatureMeasurement.measuredValue).toBe(2150);
  });

  it("illuminance lux guard: 1 lux → 0; 100 lux → round(10000·log10+1)", () => {
    const d = descriptor([cap("sensor.illuminance")]);
    const low = sensorMapper.stateToAttributes(singleRef(DEVICE_ID), { "sensor.illuminance": { kind: "Number", number: 1 } }, d);
    expect((low.set as { illuminanceMeasurement: { measuredValue: number } }).illuminanceMeasurement.measuredValue).toBe(0);
    const hi = sensorMapper.stateToAttributes(singleRef(DEVICE_ID), { "sensor.illuminance": { kind: "Number", number: 100 } }, d);
    expect((hi.set as { illuminanceMeasurement: { measuredValue: number } }).illuminanceMeasurement.measuredValue).toBe(Math.round(10000 * Math.log10(100) + 1));
  });

  it("battery 80% → BatPercentRemaining 160 (×2); batteryLow true → BatChargeLevel Warning(1)", () => {
    const d = descriptor([cap("sensor.batteryLevel"), cap("sensor.batteryLow", { kind: "Toggle" })]);
    const { set } = sensorMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      { "sensor.batteryLevel": { kind: "Number", number: 80 }, "sensor.batteryLow": { kind: "Toggle", toggle: true } },
      d,
    );
    const ps = (set as { powerSource: { batPercentRemaining: number; batChargeLevel: number } }).powerSource;
    expect(ps.batPercentRemaining).toBe(160);
    expect(ps.batChargeLevel).toBe(1);
  });

  it("motion/occupancy OR into OccupancySensing bit0 on the primary endpoint", () => {
    const d = descriptor([cap("sensor.motionDetected", { kind: "Toggle" })]);
    const { set } = sensorMapper.stateToAttributes(singleRef(DEVICE_ID), { "sensor.motionDetected": { kind: "Toggle", toggle: true } }, d);
    expect((set as { occupancySensing: { occupancy: { occupied: boolean } } }).occupancySensing.occupancy.occupied).toBe(true);
  });

  it("contact polarity is INVERTED: contactOpen=true → BooleanState.stateValue=false on its boolean endpoint", () => {
    const d = descriptor([cap("sensor.temperature"), cap("sensor.contactOpen", { kind: "Toggle" })]);
    const { set } = sensorMapper.stateToAttributes(channelRef(DEVICE_ID, 0), { "sensor.contactOpen": { kind: "Toggle", toggle: true } }, d);
    expect((set as { booleanState: { stateValue: boolean } }).booleanState.stateValue).toBe(false);
  });

  it("leak fan-out endpoint: leakDetected=true → BooleanState.stateValue=true (not inverted)", () => {
    const d = descriptor([cap("sensor.temperature"), cap("sensor.contactOpen", { kind: "Toggle" }), cap("sensor.leakDetected", { kind: "Toggle" })]);
    const { set } = sensorMapper.stateToAttributes(channelRef(DEVICE_ID, 1), { "sensor.leakDetected": { kind: "Toggle", toggle: true } }, d);
    expect((set as { booleanState: { stateValue: boolean } }).booleanState.stateValue).toBe(true);
  });

  it("rain and freeze readings each get their own Matter device type, distinct from leak and from each other", () => {
    const plans = sensorMapper.matterEndpoints(
      device([
        cap("sensor.leakDetected", { kind: "Toggle" }),
        cap("sensor.rainDetected", { kind: "Toggle" }),
        cap("sensor.freezeDetected", { kind: "Toggle" }),
      ]),
    );
    const deviceTypes = plans.map((p) => (p.type as unknown as { deviceType: number }).deviceType);
    expect(plans).toHaveLength(3);
    expect(new Set(deviceTypes).size).toBe(3);
    expect(deviceTypes[1]).toBe(RainSensorDevice.deviceType);
    expect(deviceTypes[2]).toBe(WaterFreezeDetectorDevice.deviceType);
  });

  it("an existing boolean key keeps its endpoint number when rain and freeze appear", () => {
    const base = [cap("sensor.contactOpen", { kind: "Toggle" }), cap("sensor.vibrationDetected", { kind: "Toggle" }), cap("sensor.gasDetected", { kind: "Toggle" })];
    const withNew = [...base, cap("sensor.rainDetected", { kind: "Toggle" }), cap("sensor.freezeDetected", { kind: "Toggle" })];
    const frame = { "sensor.gasDetected": { kind: "Toggle" as const, toggle: true }, "sensor.rainDetected": { kind: "Toggle" as const, toggle: true } };
    const before = sensorMapper.stateToAttributes(channelRef(DEVICE_ID, 2), frame, descriptor(base));
    const after = sensorMapper.stateToAttributes(channelRef(DEVICE_ID, 2), frame, descriptor(withNew));
    expect(after.set).toEqual(before.set);
    const rain = sensorMapper.stateToAttributes(channelRef(DEVICE_ID, 3), frame, descriptor(withNew));
    expect((rain.set as { booleanState: { stateValue: boolean } }).booleanState.stateValue).toBe(true);
  });

  it.each(["sensor.rainDetected", "sensor.freezeDetected"])("%s=true → BooleanState.stateValue=true (not inverted)", (key) => {
    const d = descriptor([cap("sensor.contactOpen", { kind: "Toggle" }), cap(key, { kind: "Toggle" })]);
    const { set } = sensorMapper.stateToAttributes(channelRef(DEVICE_ID, 1), { [key]: { kind: "Toggle", toggle: true } }, d);
    expect((set as { booleanState: { stateValue: boolean } }).booleanState.stateValue).toBe(true);
  });

  it("electrical keys compose EPM/EEM in the primary endpoint type (not raw)", () => {
    const plans = sensorMapper.matterEndpoints(
      device([cap("sensor.power"), cap("sensor.energy"), cap("sensor.voltage"), cap("sensor.current")]),
    );
    expect(plans).toHaveLength(1);
    expect(plans[0]!.defaults).toHaveProperty("electricalPowerMeasurement");
    expect(plans[0]!.defaults).toHaveProperty("electricalEnergyMeasurement");
  });

  it("power/voltage/current → EPM (×1000 mW/mV/mA BigInt); energy → EEM (×1000 mWh) — NOT raw", () => {
    const d = descriptor([cap("sensor.power"), cap("sensor.voltage"), cap("sensor.current"), cap("sensor.energy")]);
    const { set } = sensorMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      {
        "sensor.power": { kind: "Number", number: 75 },
        "sensor.voltage": { kind: "Number", number: 230 },
        "sensor.current": { kind: "Number", number: 2 },
        "sensor.energy": { kind: "Number", number: 1500 },
      },
      d,
    );
    const epm = (set as { electricalPowerMeasurement: { activePower: bigint; rmsVoltage: bigint; activeCurrent: bigint } }).electricalPowerMeasurement;
    expect(epm.activePower).toBe(75000n);
    expect(epm.rmsVoltage).toBe(230000n);
    expect(epm.activeCurrent).toBe(2000n);
    const eem = (set as { electricalEnergyMeasurement: { cumulativeEnergyImported: { energy: bigint } } }).electricalEnergyMeasurement;
    expect(eem.cumulativeEnergyImported.energy).toBe(1_500_000n);
    expect(set).not.toHaveProperty("reeveRaw");
  });

  it("soilMoisture/noise/uvIndex/linkQuality ride Reeve Raw (no standard cluster)", () => {
    const d = descriptor([cap("sensor.soilMoisture"), cap("sensor.noise"), cap("sensor.uvIndex"), cap("sensor.linkQuality")]);
    const { set } = sensorMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      {
        "sensor.soilMoisture": { kind: "Number", number: 42 },
        "sensor.noise": { kind: "Number", number: 38 },
        "sensor.uvIndex": { kind: "Number", number: 3 },
        "sensor.linkQuality": { kind: "Number", number: 200 },
      },
      d,
    );
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "soilMoisture", value: "42" });
    expect(entries).toContainEqual({ key: "noise", value: "38" });
    expect(entries).toContainEqual({ key: "uvIndex", value: "3" });
    expect(entries).toContainEqual({ key: "linkQuality", value: "200" });
  });

  it("flow and the CO/NO2/ozone/radon concentrations ride Reeve Raw", () => {
    const d = descriptor([
      cap("sensor.flow"),
      cap("sensor.carbonMonoxide"),
      cap("sensor.nitrogenDioxide"),
      cap("sensor.ozone"),
      cap("sensor.radon"),
    ]);
    const { set } = sensorMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      {
        "sensor.flow": { kind: "Number", number: 1.5 },
        "sensor.carbonMonoxide": { kind: "Number", number: 4 },
        "sensor.nitrogenDioxide": { kind: "Number", number: 21 },
        "sensor.ozone": { kind: "Number", number: 60 },
        "sensor.radon": { kind: "Number", number: 110 },
      },
      d,
    );
    const entries = (set as { reeveRaw: { entries: Array<{ key: string; value: string }> } }).reeveRaw.entries;
    expect(entries).toContainEqual({ key: "flow", value: "1.5" });
    expect(entries).toContainEqual({ key: "carbonMonoxide", value: "4" });
    expect(entries).toContainEqual({ key: "nitrogenDioxide", value: "21" });
    expect(entries).toContainEqual({ key: "ozone", value: "60" });
    expect(entries).toContainEqual({ key: "radon", value: "110" });
  });

  it("CO2/PM concentrations pass through directly to MeasuredValue", () => {
    const d = descriptor([cap("sensor.co2"), cap("sensor.pm25")]);
    const { set } = sensorMapper.stateToAttributes(
      singleRef(DEVICE_ID),
      { "sensor.co2": { kind: "Number", number: 800 }, "sensor.pm25": { kind: "Number", number: 12.5 } },
      d,
    );
    expect((set as { carbonDioxideConcentrationMeasurement: { measuredValue: number } }).carbonDioxideConcentrationMeasurement.measuredValue).toBe(800);
    expect((set as { pm25ConcentrationMeasurement: { measuredValue: number } }).pm25ConcentrationMeasurement.measuredValue).toBe(12.5);
  });
});
