import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

import "@matter/nodejs";
import { Endpoint, Environment } from "@matter/main";
import { afterAll, beforeAll, describe, expect, it } from "vitest";

import { MatterServer } from "../src/matter/MatterServer.js";
import { EndpointFactory } from "../src/matter/EndpointFactory.js";
import { createDefaultMapperRegistry } from "../src/matter/registry.js";
import { CLEAN_MODE_SEMANTIC_TAGS } from "../src/matter/clusters/vacuumMapper.js";
import { resetEndpointRuntimes } from "../src/matter/EndpointRuntime.js";
import type { EndpointPlan } from "../src/matter/DeviceMapper.js";
import { memberKey } from "../src/matter/identifiers.js";
import { loadConfig } from "../src/config.js";
import type {
  CanonicalCapabilityStateValue,
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  CapabilityKind,
  DeviceType,
  MatterBridgeExposeDevice,
} from "../src/protocol/index.js";
import { FakeCommandSink, createTestExposureStore,
} from "./fakes.js";

const here = dirname(fileURLToPath(import.meta.url));
const FIXTURE_PATH = resolve(
  here,
  "../../adapter-protocol/Reeve.MatterBridge.Protocol/fixtures/canonical-catalog.conformance.json",
);

interface CatalogEntry {
  readonly key: string;
  readonly kind: CapabilityKind;
  readonly allowedTokens?: readonly string[];
}

interface ConformanceFixture {
  readonly deviceTypes: readonly DeviceType[];
  readonly capabilityKinds: readonly CapabilityKind[];
  readonly catalog: Readonly<Record<string, readonly CatalogEntry[]>>;
  readonly distinctKeyCount: number;
  readonly channelMembers: Readonly<Record<string, readonly CatalogEntry[]>>;
  readonly optionSemantics: Readonly<Record<string, readonly string[]>>;
}

const fixture = JSON.parse(readFileSync(FIXTURE_PATH, "utf8")) as ConformanceFixture;

const COMMAND_ONLY_KEYS: Readonly<Record<string, readonly string[]>> = {
  Vacuum: ["vacuum.command"],
  MediaPlayer: ["mediaplayer.command"],
  Chime: ["chime.command"],
  Appliance: ["appliance.command"],
  AirPurifier: ["airpurifier.command"],
};

const STRUCTURAL_ONLY_KEYS: Readonly<Record<string, readonly string[]>> = {
  SceneController: ["scenecontroller.channels"],
  Appliance: ["appliance.deviceClass"],
};

const DEVICE_ID = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

const ANCHOR_KEYS: Readonly<Record<string, readonly { key: string; kind: CapabilityKind; tokens?: readonly string[] }[]>> = {
  Light: [{ key: "light.isOn", kind: "Toggle" }],
  Sensor: [{ key: "sensor.temperature", kind: "Number" }],
  Appliance: [{ key: "appliance.deviceClass", kind: "Enum", tokens: ["laundry_washer"] }],
};

type TargetSpec =
  | string
  | readonly string[]
  | { readonly perToken: Readonly<Record<string, string | readonly string[]>> }
  | "COMMAND_ONLY"
  | "NOT_EXPORTED"
  | "STRUCTURAL_ONLY";

const EXPECTED_TARGETS: Readonly<Record<string, Readonly<Record<string, TargetSpec>>>> = {
  Switch: {
    "switch.channels": "onOff.onOff",
    "switch.backlight": "reeveRaw:backlight",
    "switch.powerOnBehavior": "onOff.startUpOnOff",
    "switch.childLock": "reeveRaw:childLock",
    "switch.indicatorMode": "NOT_EXPORTED",
  },
  Light: {
    "light.isOn": "onOff.onOff",
    "light.brightness": "levelControl.currentLevel",
    "light.colorTemperature": "colorControl.colorTemperatureMireds",
    "light.color": [
      "colorControl.currentHue", "colorControl.currentSaturation", "colorControl.currentX", "colorControl.currentY",
      "reeveRaw:white", "reeveRaw:warmWhite", "reeveRaw:coldWhite",
    ],
    "light.effect": "reeveRaw:effect",
    "light.transition": "reeveRaw:transition",
    "light.effectSpeed": "reeveRaw:effectSpeed",
    "light.musicMode": "reeveRaw:musicMode",
    "light.musicEffect": "reeveRaw:musicEffect",
    "light.colorMode": ["colorControl.colorMode", "colorControl.enhancedColorMode", "reeveRaw:colorMode"],
  },
  Outlet: {
    "outlet.channels": "onOff.onOff",
    "outlet.power.power": "electricalPowerMeasurement.activePower",
    "outlet.power.energy": "electricalEnergyMeasurement.cumulativeEnergyImported",
    "outlet.power.voltage": "electricalPowerMeasurement.rmsVoltage",
    "outlet.power.current": "electricalPowerMeasurement.activeCurrent",
    "outlet.backlight": "reeveRaw:backlight",
    "outlet.powerOnBehavior": "onOff.startUpOnOff",
    "outlet.childLock": "reeveRaw:childLock",
    "outlet.indicatorMode": "NOT_EXPORTED",
  },
  Sensor: {
    "sensor.temperature": "temperatureMeasurement.measuredValue",
    "sensor.humidity": "relativeHumidityMeasurement.measuredValue",
    "sensor.illuminance": "illuminanceMeasurement.measuredValue",
    "sensor.pressure": "pressureMeasurement.measuredValue",
    "sensor.co2": "carbonDioxideConcentrationMeasurement.measuredValue",
    "sensor.voc": "totalVolatileOrganicCompoundsConcentrationMeasurement.measuredValue",
    "sensor.pm1": "pm1ConcentrationMeasurement.measuredValue",
    "sensor.pm25": "pm25ConcentrationMeasurement.measuredValue",
    "sensor.pm10": "pm10ConcentrationMeasurement.measuredValue",
    "sensor.formaldehyde": "formaldehydeConcentrationMeasurement.measuredValue",
    "sensor.airQualityIndex": ["airQuality.airQuality", "reeveRaw:airQualityIndex"],
    "sensor.soilMoisture": "reeveRaw:soilMoisture",
    "sensor.noise": "reeveRaw:noise",
    "sensor.uvIndex": "reeveRaw:uvIndex",
    "sensor.linkQuality": "reeveRaw:linkQuality",
    "sensor.flow": "reeveRaw:flow",
    "sensor.carbonMonoxide": "reeveRaw:carbonMonoxide",
    "sensor.nitrogenDioxide": "reeveRaw:nitrogenDioxide",
    "sensor.ozone": "reeveRaw:ozone",
    "sensor.radon": "reeveRaw:radon",
    "sensor.energyPrice": "reeveRaw:energyPrice",
    "sensor.energyPriceCurrency": "reeveRaw:energyPriceCurrency",
    "sensor.power": "electricalPowerMeasurement.activePower",
    "sensor.energy": "electricalEnergyMeasurement.cumulativeEnergyImported",
    "sensor.voltage": "electricalPowerMeasurement.rmsVoltage",
    "sensor.current": "electricalPowerMeasurement.activeCurrent",
    "sensor.batteryLevel": "powerSource.batPercentRemaining",
    "sensor.batteryLow": "powerSource.batChargeLevel",
    "sensor.motionDetected": "occupancySensing.occupancy",
    "sensor.occupancyDetected": "occupancySensing.occupancy",
    "sensor.presenceDetected": "occupancySensing.occupancy",
    "sensor.contactOpen": "booleanState.stateValue",
    "sensor.leakDetected": "booleanState.stateValue",
    "sensor.rainDetected": "booleanState.stateValue",
    "sensor.freezeDetected": "booleanState.stateValue",
    "sensor.vibrationDetected": "booleanState.stateValue",
    "sensor.tamperDetected": "booleanState.stateValue",
    "sensor.gasDetected": "booleanState.stateValue",
  },
  Climate: {
    "climate.currentTemperature": "thermostat.localTemperature",
    "climate.targetTemperature": ["thermostat.occupiedHeatingSetpoint", "thermostat.occupiedCoolingSetpoint"],
    "climate.heatingSetpoint": "thermostat.occupiedHeatingSetpoint",
    "climate.coolingSetpoint": "thermostat.occupiedCoolingSetpoint",
    "climate.setpointMin": "thermostat.absMinHeatSetpointLimit",
    "climate.setpointMax": "thermostat.absMaxCoolSetpointLimit",
    "climate.mode": "thermostat.systemMode",
    "climate.runningState": {
      perToken: {
        heat: "thermostat.thermostatRunningState",
        cool: "thermostat.thermostatRunningState",
        fan: "thermostat.thermostatRunningState",
        idle: "thermostat.thermostatRunningState",
        drying: "reeveRaw:runningState",
        preheating: "reeveRaw:runningState",
        defrosting: "reeveRaw:runningState",
      },
    },
    "climate.fanMode": {
      perToken: {
        auto: "fanControl.fanMode",
        turbo: ["fanControl.fanMode", "fanControl.percentSetting", "fanControl.percentCurrent", "reeveRaw:fanMode"],
        default: ["fanControl.fanMode", "fanControl.percentSetting", "fanControl.percentCurrent"],
      },
    },
    "climate.swingMode": "reeveRaw:swingMode",
    "climate.swingHorizontalMode": "reeveRaw:swingHorizontalMode",
    "climate.preset": "reeveRaw:preset",
    "climate.currentHumidity": "relativeHumidityMeasurement.measuredValue",
    "climate.targetHumidity": "reeveRaw:targetHumidity",
    "climate.childLock": "reeveRaw:childLock",
    "climate.localTemperatureCalibration": "thermostat.localTemperatureCalibration",
    "climate.workdaysSchedule": "reeveRaw:workdaysSchedule",
    "climate.holidaysSchedule": "reeveRaw:holidaysSchedule",
    "climate.awayMode": "reeveRaw:awayMode",
    "climate.autoLock": "reeveRaw:autoLock",
    "climate.windowDetection": "reeveRaw:windowDetection",
    "climate.ecoTemperature": "reeveRaw:ecoTemperature",
    "climate.comfortTemperature": "reeveRaw:comfortTemperature",
    "climate.awayPresetTemperature": "reeveRaw:awayPresetTemperature",
    "climate.boostTime": "reeveRaw:boostTime",
    "climate.awayPresetDays": "reeveRaw:awayPresetDays",
    "climate.week": "reeveRaw:week",
    "climate.position": "thermostat.piHeatingDemand",
    "climate.batteryLevel": "powerSource.batPercentRemaining",
    "climate.batteryLow": "powerSource.batChargeLevel",
  },
  Cover: {
    "cover.position": "windowCovering.currentPositionLiftPercent100ths",
    "cover.state": "windowCovering.operationalStatus",
    "cover.moving": "windowCovering.operationalStatus",
    "cover.tiltAngle": "reeveRaw:tiltAngle",
    "cover.tiltPercent": "windowCovering.currentPositionTiltPercent100ths",
    "cover.batteryLow": "powerSource.batChargeLevel",
    "cover.deviceClass": {
      perToken: { garage: ["windowCovering.type", "reeveRaw:deviceClass"], default: "windowCovering.type" },
    },
  },
  Lock: {
    "lock.lockState": {
      perToken: { jammed: ["doorLock.lockState", "reeveRaw:lockState"], default: "doorLock.lockState" },
    },
    "lock.batteryLevel": "powerSource.batPercentRemaining",
    "lock.batteryLow": "powerSource.batChargeLevel",
    "lock.doorState": "doorLock.doorState",
    "lock.changedBy": "reeveRaw:changedBy",
  },
  Fan: {
    "fan.isOn": "onOff.onOff",
    "fan.fanMode": "fanControl.fanMode",
    "fan.percent": ["fanControl.percentSetting", "fanControl.percentCurrent"],
    "fan.oscillating": "fanControl.rockSetting",
    "fan.direction": "fanControl.airflowDirection",
    "fan.presetMode": ["modeSelect.currentMode", "reeveRaw:presetMode"],
    "fan.batteryLow": "powerSource.batChargeLevel",
  },
  SmokeCoDetector: {
    "smokecodetector.smokeDetected": "smokeCoAlarm.smokeState",
    "smokecodetector.coDetected": "smokeCoAlarm.coState",
    "smokecodetector.coPpm": "carbonMonoxideConcentrationMeasurement.measuredValue",
    "smokecodetector.alarmState": "smokeCoAlarm.expressedState",
    "smokecodetector.testMode": ["smokeCoAlarm.expressedState", "smokeCoAlarm.testInProgress"],
    "smokecodetector.batteryLevel": "powerSource.batPercentRemaining",
    "smokecodetector.batteryLow": "smokeCoAlarm.batteryAlert",
    "smokecodetector.endOfLife": "smokeCoAlarm.endOfServiceAlert",
    "smokecodetector.faultDetected": "smokeCoAlarm.hardwareFaultAlert",
    "smokecodetector.muted": "smokeCoAlarm.deviceMuted",
    "smokecodetector.sensitivity": ["smokeCoAlarm.smokeSensitivityLevel", "reeveRaw:sensitivity"],
  },
  GasDetector: {
    "gasdetector.gasDetected": ["smokeCoAlarm.coState", "reeveRaw:gasDetected"],
    "gasdetector.gasConcentration": ["carbonMonoxideConcentrationMeasurement.measuredValue", "reeveRaw:gasConcentration"],
    "gasdetector.alarmState": "smokeCoAlarm.expressedState",
    "gasdetector.testMode": ["smokeCoAlarm.expressedState", "smokeCoAlarm.testInProgress"],
    "gasdetector.batteryLevel": "powerSource.batPercentRemaining",
    "gasdetector.batteryLow": "smokeCoAlarm.batteryAlert",
    "gasdetector.endOfLife": "smokeCoAlarm.endOfServiceAlert",
    "gasdetector.faultDetected": "smokeCoAlarm.hardwareFaultAlert",
    "gasdetector.muted": "smokeCoAlarm.deviceMuted",
    "gasdetector.sensitivity": ["smokeCoAlarm.smokeSensitivityLevel", "reeveRaw:sensitivity"],
  },
  Valve: {
    "valve.isOpen": ["valveConfigurationAndControl.currentState", "valveConfigurationAndControl.targetState"],
    "valve.state": "valveConfigurationAndControl.currentState",
    "valve.position": ["valveConfigurationAndControl.currentLevel", "valveConfigurationAndControl.targetLevel"],
    "valve.batteryLow": "powerSource.batChargeLevel",
  },
  Coordinator: {
    "coordinator.firmwareVersion": "reeveRaw:firmwareVersion",
    "coordinator.networkChannel": "reeveRaw:networkChannel",
    "coordinator.networkAddress": "reeveRaw:networkAddress",
    "coordinator.pairedDeviceCount": "reeveRaw:pairedDeviceCount",
  },
  Siren: {
    "siren.isOn": "onOff.onOff",
    "siren.volume": "levelControl.currentLevel",
    "siren.tone": ["modeSelect.currentMode", "reeveRaw:tone"],
    "siren.duration": "reeveRaw:duration",
    "siren.strobe": "reeveRaw:strobe",
  },
  Humidifier: {
    "humidifier.isOn": "onOff.onOff",
    "humidifier.currentHumidity": "relativeHumidityMeasurement.measuredValue",
    "humidifier.targetHumidity": "reeveRaw:targetHumidity",
    "humidifier.mode": ["modeSelect.currentMode", "reeveRaw:mode"],
    "humidifier.deviceClass": "reeveRaw:deviceClass",
    "humidifier.batteryLow": "powerSource.batChargeLevel",
  },
  WaterHeater: {
    "waterheater.isOn": ["waterHeaterManagement.boostState", "thermostat.systemMode"],
    "waterheater.currentTemperature": "thermostat.localTemperature",
    "waterheater.targetTemperature": "thermostat.occupiedHeatingSetpoint",
    "waterheater.mode": ["waterHeaterMode.currentMode", "reeveRaw:mode"],
    "waterheater.awayMode": "reeveRaw:awayMode",
    "waterheater.boost": "reeveRaw:boost",
    "waterheater.boostDuration": "reeveRaw:boostDuration",
  },
  Vacuum: {
    "vacuum.activity": ["rvcOperationalState.operationalState", "rvcRunMode.currentMode"],
    "vacuum.command": "COMMAND_ONLY",
    "vacuum.fanSpeed": "rvcCleanMode.currentMode",
    "vacuum.batteryLevel": "powerSource.batPercentRemaining",
    "vacuum.selectedAreas": "serviceArea.selectedAreas",
    "vacuum.currentArea": "serviceArea.currentArea",
  },
  MediaPlayer: {
    "mediaplayer.isOn": "reeveRaw:isOn",
    "mediaplayer.volume": "levelControl.currentLevel",
    "mediaplayer.isMuted": "onOff.onOff",
    "mediaplayer.state": "mediaPlayback.currentState",
    "mediaplayer.command": "COMMAND_ONLY",
    "mediaplayer.position": "mediaPlayback.sampledPosition",
    "mediaplayer.duration": "mediaPlayback.duration",
    "mediaplayer.mediaTitle": "reeveRaw:mediaTitle",
    "mediaplayer.mediaArtist": "reeveRaw:mediaArtist",
    "mediaplayer.source": ["mediaInput.currentInput", "reeveRaw:source"],
    "mediaplayer.soundMode": ["modeSelect.currentMode", "reeveRaw:soundMode"],
  },
  AlarmControlPanel: {
    "alarmcontrolpanel.state": {
      perToken: {
        triggered: "booleanState.stateValue",
        pending: ["modeSelect.currentMode", "booleanState.stateValue", "reeveRaw:transition"],
        arming: ["modeSelect.currentMode", "booleanState.stateValue", "reeveRaw:transition"],
        disarming: ["modeSelect.currentMode", "booleanState.stateValue", "reeveRaw:transition"],
        default: ["modeSelect.currentMode", "booleanState.stateValue"],
      },
    },
    "alarmcontrolpanel.batteryLow": "powerSource.batChargeLevel",
  },
  SceneController: {
    "scenecontroller.batteryLevel": "powerSource.batPercentRemaining",
    "scenecontroller.batteryLow": "powerSource.batChargeLevel",
    "scenecontroller.channels": "STRUCTURAL_ONLY",
    "scenecontroller.lastUsedDial": "NOT_EXPORTED",
  },
  Chime: {
    "chime.command": "COMMAND_ONLY",
    "chime.sound": ["chime.selectedChime", "reeveRaw:sound"],
    "chime.enabled": "chime.enabled",
  },
  AirPurifier: {
    "airpurifier.isOn": "onOff.onOff",
    "airpurifier.fanMode": "fanControl.fanMode",
    "airpurifier.oscillating": "fanControl.rockSetting",
    "airpurifier.percent": ["fanControl.percentSetting", "fanControl.percentCurrent"],
    "airpurifier.presetMode": ["modeSelect.currentMode", "reeveRaw:presetMode"],
    "airpurifier.direction": "fanControl.airflowDirection",
    "airpurifier.temperature": "temperatureMeasurement.measuredValue",
    "airpurifier.humidity": "relativeHumidityMeasurement.measuredValue",
    "airpurifier.co2": "carbonDioxideConcentrationMeasurement.measuredValue",
    "airpurifier.voc": "totalVolatileOrganicCompoundsConcentrationMeasurement.measuredValue",
    "airpurifier.pm1": "pm1ConcentrationMeasurement.measuredValue",
    "airpurifier.pm25": "pm25ConcentrationMeasurement.measuredValue",
    "airpurifier.pm10": "pm10ConcentrationMeasurement.measuredValue",
    "airpurifier.formaldehyde": "formaldehydeConcentrationMeasurement.measuredValue",
    "airpurifier.airQualityIndex": ["airQuality.airQuality", "reeveRaw:airQualityIndex"],
    "airpurifier.airQuality": "airQuality.airQuality",
    "airpurifier.hepaFilterLife": ["hepaFilterMonitoring.condition", "hepaFilterMonitoring.changeIndication"],
    "airpurifier.hepaFilterChange": "hepaFilterMonitoring.changeIndication",
    "airpurifier.carbonFilterLife": ["activatedCarbonFilterMonitoring.condition", "activatedCarbonFilterMonitoring.changeIndication"],
    "airpurifier.carbonFilterChange": "activatedCarbonFilterMonitoring.changeIndication",
    "airpurifier.command": "COMMAND_ONLY",
  },
  EvCharger: {
    "evcharger.state": "NOT_EXPORTED",
    "evcharger.chargingEnabled": "NOT_EXPORTED",
    "evcharger.maximumChargeCurrent": "NOT_EXPORTED",
    "evcharger.circuitCapacity": "NOT_EXPORTED",
    "evcharger.sessionEnergy": "NOT_EXPORTED",
    "evcharger.sessionDuration": "NOT_EXPORTED",
    "evcharger.power": "NOT_EXPORTED",
    "evcharger.energy": "NOT_EXPORTED",
    "evcharger.mode": "NOT_EXPORTED",
    "evcharger.fault": "NOT_EXPORTED",
    "evcharger.stateOfCharge": "NOT_EXPORTED",
  },
  Appliance: {
    "appliance.deviceClass": "STRUCTURAL_ONLY",
    "appliance.operationalState": {
      perToken: {
        error: ["operationalState.operationalState", "operationalState.operationalError"],
        default: "operationalState.operationalState",
      },
    },
    "appliance.command": "COMMAND_ONLY",
    "appliance.mode": ["laundryWasherMode.currentMode", "reeveRaw:mode"],
    "appliance.phase": "reeveRaw:phase",
    "appliance.remainingTime": "operationalState.countdownTime",
    "appliance.error": "reeveRaw:error",
    "appliance.isOn": "onOff.onOff",
    "appliance.channels": "NOT_EXPORTED",
  },
  Camera: {
    "camera.streamState": "reeveRaw:streamState",
    "camera.motion": "reeveRaw:motion",
    "camera.motionDetection": "reeveRaw:motionDetection",
    "camera.motionSensitivity": "reeveRaw:motionSensitivity",
    "camera.privacyShutter": "reeveRaw:privacyShutter",
    "camera.livestreamPrivacy": "reeveRaw:livestreamPrivacy",
    "camera.recordingPrivacy": "reeveRaw:recordingPrivacy",
    "camera.recording": "reeveRaw:recording",
    "camera.snapshotRecording": "reeveRaw:snapshotRecording",
    "camera.nightVision": "reeveRaw:nightVision",
    "camera.nightVisionIllumination": "reeveRaw:nightVisionIllumination",
    "camera.hdrMode": "reeveRaw:hdrMode",
    "camera.imageFlipHorizontal": "reeveRaw:imageFlipHorizontal",
    "camera.imageFlipVertical": "reeveRaw:imageFlipVertical",
    "camera.imageRotation": "reeveRaw:imageRotation",
    "camera.frameRate": "reeveRaw:frameRate",
    "camera.pan": "reeveRaw:pan",
    "camera.tilt": "reeveRaw:tilt",
    "camera.zoom": "reeveRaw:zoom",
    "camera.ptzPreset": "reeveRaw:ptzPreset",
    "camera.ptzMoving": "reeveRaw:ptzMoving",
    "camera.microphoneMuted": "reeveRaw:microphoneMuted",
    "camera.microphoneVolume": "reeveRaw:microphoneVolume",
    "camera.microphoneAgc": "reeveRaw:microphoneAgc",
    "camera.speakerMuted": "reeveRaw:speakerMuted",
    "camera.speakerVolume": "reeveRaw:speakerVolume",
    "camera.twoWayTalk": "reeveRaw:twoWayTalk",
    "camera.statusLight": "reeveRaw:statusLight",
    "camera.statusLightBrightness": "reeveRaw:statusLightBrightness",
    "camera.chimeEnabled": "reeveRaw:chimeEnabled",
    "camera.chimeSound": "reeveRaw:chimeSound",
    "camera.light": "reeveRaw:light",
    "camera.lightBrightness": "reeveRaw:lightBrightness",
  },
};

const SYNTH_TOKENS = ["__t0"];

function expandKey(root: string, entry: CatalogEntry): string {
  return entry.kind === "Channel" ? `${root}.channels[0].isOn` : entry.key;
}

function instanceKind(kind: CapabilityKind): CapabilityKind {
  return kind === "Channel" ? "Toggle" : kind;
}

function synthValue(kind: CapabilityKind, token: string): CanonicalCapabilityStateValue {
  switch (kind) {
    case "Toggle":
      return { kind: "Toggle", toggle: true };
    case "Number":
      return { kind: "Number", number: 7 };
    case "Color":
      return { kind: "Color", color: { red: 10, green: 20, blue: 30, model: 0 } };
    case "Enum":
      return { kind: "Enum", text: token };
    case "OpenEnum":
      return { kind: "OpenEnum", text: token };
    case "Text":
      return { kind: "Text", text: "x" };
    case "TokenSet":
      return { kind: "TokenSet", tokens: [token] };
    default:
      return { kind: "Toggle", toggle: true };
  }
}

function cap(key: string, kind: CapabilityKind, tokens?: readonly string[]): CapabilityAvailability {
  return {
    key,
    kind,
    controllable: true,
    label: key,
    ...(kind === "Enum" || kind === "OpenEnum" || kind === "TokenSet"
      ? { allowedTokens: tokens && tokens.length > 0 ? tokens : SYNTH_TOKENS }
      : {}),
    isCritical: false,
  };
}

function probeRoutes(type: DeviceType, entry: CatalogEntry): { members: number; perToken: Record<string, string[]> } {
  const registry = createDefaultMapperRegistry();
  const mapper = registry.forType(type);
  if (mapper === undefined) {
    return { members: 0, perToken: {} };
  }
  const root = type.toLowerCase();
  const instanceKey = expandKey(root, entry);
  const kind = instanceKind(entry.kind);
  const tokens = entry.allowedTokens && entry.allowedTokens.length > 0 ? entry.allowedTokens : SYNTH_TOKENS;

  const anchors = (ANCHOR_KEYS[type] ?? []).filter((a) => a.key !== entry.key && a.key !== instanceKey);
  const capabilities: CapabilityAvailability[] = [cap(instanceKey, kind, tokens), ...anchors.map((a) => cap(a.key, a.kind, a.tokens))];
  const descriptor: CapabilityAvailabilityDescriptor = { deviceType: type, capabilities };
  const device: MatterBridgeExposeDevice = {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "CoverageProbe",
    deviceType: type,
    availability: "Online",
    availabilityDescriptor: descriptor,
  };
  const planMembers = mapper.matterEndpoints(device).map((p) => p.member);

  const perToken: Record<string, string[]> = {};
  for (const token of tokens) {
    const frame = { [instanceKey]: synthValue(kind, token) };
    const routes = new Set<string>();
    for (const member of planMembers) {
      const projection = mapper.stateToAttributes(member, frame, descriptor);
      for (const a of projection.applied) {
        routes.add(`${a.clusterId}.${a.attributeName}`);
      }
      const rr = (projection.set as { reeveRaw?: { entries?: readonly { key: string }[] } }).reeveRaw;
      if (rr?.entries) {
        for (const e of rr.entries) {
          routes.add(`reeveRaw:${e.key}`);
        }
      }
    }
    perToken[token] = [...routes].sort();
  }
  return { members: planMembers.length, perToken };
}

function declaredBehaviors(type: EndpointPlan["type"]): ReadonlySet<string> {
  const behaviors = (type as unknown as { behaviors?: Record<string, unknown> }).behaviors ?? {};
  return new Set(Object.keys(behaviors));
}

function probeUndeclaredWrites(type: DeviceType, entry: CatalogEntry): string[] {
  const registry = createDefaultMapperRegistry();
  const mapper = registry.forType(type);
  if (mapper === undefined) {
    return [];
  }
  const root = type.toLowerCase();
  const instanceKey = expandKey(root, entry);
  const kind = instanceKind(entry.kind);
  const tokens = entry.allowedTokens && entry.allowedTokens.length > 0 ? entry.allowedTokens : SYNTH_TOKENS;

  const anchors = (ANCHOR_KEYS[type] ?? []).filter((a) => a.key !== entry.key && a.key !== instanceKey);
  const capabilities: CapabilityAvailability[] = [cap(instanceKey, kind, tokens), ...anchors.map((a) => cap(a.key, a.kind, a.tokens))];
  const descriptor: CapabilityAvailabilityDescriptor = { deviceType: type, capabilities };
  const device: MatterBridgeExposeDevice = {
    logicalDeviceId: DEVICE_ID,
    friendlyName: "CoverageProbe",
    deviceType: type,
    availability: "Online",
    availabilityDescriptor: descriptor,
  };

  const out: string[] = [];
  for (const plan of mapper.matterEndpoints(device)) {
    const declared = declaredBehaviors(plan.type);
    for (const token of tokens) {
      const frame = { [instanceKey]: synthValue(kind, token) };
      const { set } = mapper.stateToAttributes(plan.member, frame, descriptor);
      for (const clusterId of Object.keys(set)) {
        if (!declared.has(clusterId)) {
          out.push(
            `${type}.${entry.key} [token=${token}] on member ${memberKey(plan.member)}: writes cluster ` +
              `'${clusterId}' which the endpoint plan does NOT declare (declared: [${[...declared].sort().join(", ")}])`,
          );
        }
      }
    }
  }
  return out;
}

function expectedForToken(spec: TargetSpec, token: string): string | readonly string[] {
  if (typeof spec === "object" && !Array.isArray(spec) && "perToken" in spec) {
    return spec.perToken[token] ?? spec.perToken["default"] ?? [];
  }
  return spec;
}

function acceptableTargets(spec: TargetSpec, token: string): readonly string[] {
  const resolved = expectedForToken(spec, token);
  if (resolved === "COMMAND_ONLY") {
    return [];
  }
  if (resolved === "NOT_EXPORTED") {
    return [];
  }
  return typeof resolved === "string" ? [resolved] : resolved;
}

function isCommandOnlySpec(spec: TargetSpec | undefined): boolean {
  return spec === "COMMAND_ONLY";
}

function isStructuralOnlySpec(spec: TargetSpec | undefined): boolean {
  return spec === "STRUCTURAL_ONLY";
}

const catalogTypes = Object.keys(fixture.catalog) as DeviceType[];

const BRIDGED_CHANNEL_MEMBERS: readonly string[] = ["outlet.channels[].isOn", "switch.channels[].isOn"];

const NOT_BRIDGED_CHANNEL_MEMBERS: readonly string[] = [
  "appliance.channels[].currentTemperature",
  "appliance.channels[].isOn",
  "appliance.channels[].targetTemperature",
  "appliance.channels[].temperatureLevel",
  "outlet.channels[].brightness",
];

describe("Matter mapping coverage gate (computed from the conformance fixture)", () => {
  it("every canonical option-meaning token maps to exactly one RvcCleanMode tag", () => {
    expect(Object.keys(fixture.optionSemantics)).toEqual(["vacuum.fanSpeed"]);
    const tokens = fixture.optionSemantics["vacuum.fanSpeed"]!;
    for (const token of tokens) {
      expect(CLEAN_MODE_SEMANTIC_TAGS.has(token), `meaning '${token}' has no RvcCleanMode tag`).toBe(true);
    }
    expect([...CLEAN_MODE_SEMANTIC_TAGS.keys()].sort()).toEqual([...tokens].sort());
    expect(new Set(CLEAN_MODE_SEMANTIC_TAGS.values()).size).toBe(CLEAN_MODE_SEMANTIC_TAGS.size);
  });

  it("every channel member of the catalogue is classified as bridged or not bridged, never both", () => {
    const members = Object.values(fixture.channelMembers).flatMap((entries) => entries.map((entry) => entry.key));
    expect([...members].sort()).toEqual([...BRIDGED_CHANNEL_MEMBERS, ...NOT_BRIDGED_CHANNEL_MEMBERS].sort());
  });

  it("the fixture's distinctKeyCount is the actual number of distinct keys across the catalog", () => {
    const distinct = new Set<string>();
    for (const entries of Object.values(fixture.catalog)) {
      for (const e of entries) {
        distinct.add(e.key);
      }
    }
    expect(distinct.size).toBe(fixture.distinctKeyCount);
    expect(fixture.distinctKeyCount).toBeGreaterThan(100);
  });

  it("every registered DeviceType in the fixture has a mapper (or is the no-mapper Coordinator opt-in case)", () => {
    const registry = createDefaultMapperRegistry();
    for (const type of catalogTypes) {
      expect(registry.has(type), `DeviceType '${type}' must have a registered mapper`).toBe(true);
    }
  });

  it("EXPECTED_TARGETS covers EXACTLY the catalog keys per type (no stale/missing expectation)", () => {
    for (const type of catalogTypes) {
      const catalogKeys = (fixture.catalog[type] ?? []).map((e) => e.key).sort();
      const expectedKeys = Object.keys(EXPECTED_TARGETS[type] ?? {}).sort();
      expect(
        expectedKeys,
        `Type '${type}': EXPECTED_TARGETS keys must equal the catalog keys.\n` +
          `  catalog:  [${catalogKeys.join(", ")}]\n` +
          `  expected: [${expectedKeys.join(", ")}]`,
      ).toEqual(catalogKeys);
    }
  });

  it("every key routes to its EXPECTED target — every token, on the actual endpoint (no misroute, no drop)", () => {
    const failures: string[] = [];

    for (const type of catalogTypes) {
      for (const entry of fixture.catalog[type] ?? []) {
        const spec = EXPECTED_TARGETS[type]?.[entry.key];
        if (spec === undefined) {
          continue;
        }
        if (isCommandOnlySpec(spec)) {
          continue;
        }
        if (isStructuralOnlySpec(spec)) {
          continue;
        }
        if (spec === "NOT_EXPORTED") {
          const { perToken } = probeRoutes(type, entry);
          expect(
            Object.values(perToken).flat(),
            `${type}.${entry.key} must produce no Matter projection for any value`,
          ).toEqual([]);
          continue;
        }
        const { members, perToken } = probeRoutes(type, entry);
        if (members === 0) {
          failures.push(`${type}.${entry.key}: NO ENDPOINT built by the mapper for this descriptor (no-endpoint miss)`);
          continue;
        }
        for (const [token, route] of Object.entries(perToken)) {
          const accept = acceptableTargets(spec, token);
          if (route.length === 0) {
            failures.push(`${type}.${entry.key} [token=${token}]: NO write produced (silent drop); expected ⊆ [${accept.join(", ")}]`);
            continue;
          }
          const stray = route.filter((r) => !accept.includes(r));
          if (stray.length > 0) {
            failures.push(
              `${type}.${entry.key} [token=${token}]: MISROUTED to [${stray.join(", ")}] ` +
                `(full route [${route.join(", ")}]); expected ⊆ [${accept.join(", ")}]`,
            );
          }
        }
      }
    }

    expect(failures, `Target-routing failures:\n  ${failures.join("\n  ")}`).toEqual([]);
  });

  it("every cluster a mapper WRITES is a behavior its endpoint plan DECLARES (no dead write)", () => {
    const failures: string[] = [];
    for (const type of catalogTypes) {
      for (const entry of fixture.catalog[type] ?? []) {
        failures.push(...probeUndeclaredWrites(type, entry));
      }
    }
    expect(failures, `Undeclared cluster writes:\n  ${failures.join("\n  ")}`).toEqual([]);
  });

  it("COMMAND_ONLY_KEYS equals EXACTLY the keys whose EXPECTED target is COMMAND_ONLY", () => {
    const fromExpected: Record<string, string[]> = {};
    for (const type of catalogTypes) {
      const ks = Object.entries(EXPECTED_TARGETS[type] ?? {})
        .filter(([, spec]) => isCommandOnlySpec(spec))
        .map(([k]) => k)
        .sort();
      fromExpected[type] = ks;
    }
    for (const type of catalogTypes) {
      const declared = [...(COMMAND_ONLY_KEYS[type] ?? [])].sort();
      expect(fromExpected[type] ?? [], `Type '${type}': COMMAND_ONLY markers vs COMMAND_ONLY_KEYS must agree`).toEqual(declared);
    }
  });

  it("STRUCTURAL_ONLY_KEYS equals EXACTLY the keys whose EXPECTED target is STRUCTURAL_ONLY", () => {
    for (const type of catalogTypes) {
      const fromExpected = Object.entries(EXPECTED_TARGETS[type] ?? {})
        .filter(([, spec]) => isStructuralOnlySpec(spec))
        .map(([k]) => k)
        .sort();
      const declared = [...(STRUCTURAL_ONLY_KEYS[type] ?? [])].sort();
      expect(fromExpected, `Type '${type}': STRUCTURAL_ONLY markers vs STRUCTURAL_ONLY_KEYS must agree`).toEqual(declared);
    }
  });

  it("every CapabilityKind in the catalog reaches the mapped surface (no kind unhandled)", () => {
    const kindsUsed = new Set<CapabilityKind>();
    const kindsCovered = new Set<CapabilityKind>();

    for (const type of catalogTypes) {
      for (const entry of fixture.catalog[type] ?? []) {
        kindsUsed.add(entry.kind);
        const spec = EXPECTED_TARGETS[type]?.[entry.key];
        if (spec !== undefined) {
          kindsCovered.add(entry.kind);
        }
      }
    }

    expect([...kindsCovered].sort()).toEqual([...kindsUsed].sort());
    for (const kind of kindsUsed) {
      expect(fixture.capabilityKinds, `kind '${kind}' must be in the fixture's capabilityKinds`).toContain(kind);
    }
  });
});

describe("STRUCTURAL_ONLY keys demonstrably shape the endpoint plan (not a free pass)", () => {
  const registry = createDefaultMapperRegistry();

  function sceneRemote(channelLabels: readonly { index: number; label: string }[]): MatterBridgeExposeDevice {
    const capability: CapabilityAvailability = {
      key: "scenecontroller.channels",
      kind: "Channel",
      controllable: false,
      label: "Buttons",
      channelLabels,
      isCritical: false,
    };
    return {
      logicalDeviceId: DEVICE_ID,
      friendlyName: "Remote",
      deviceType: "SceneController",
      availability: "Online",
      availabilityDescriptor: { deviceType: "SceneController", capabilities: [capability] },
    };
  }

  it("every STRUCTURAL_ONLY key is a key the fixture actually carries for that type", () => {
    for (const [type, keys] of Object.entries(STRUCTURAL_ONLY_KEYS)) {
      const catalogKeys = (fixture.catalog[type] ?? []).map((e) => e.key);
      for (const key of keys) {
        expect(catalogKeys, `STRUCTURAL_ONLY '${type}.${key}' is not in the catalog`).toContain(key);
      }
    }
  });

  it("scenecontroller.channels fans out exactly one Generic Switch endpoint per declared button", () => {
    const mapper = registry.forType("SceneController");
    expect(mapper).toBeDefined();

    const plans = mapper!.matterEndpoints(
      sceneRemote([
        { index: 0, label: "Top" },
        { index: 1, label: "Middle" },
        { index: 2, label: "Bottom" },
      ]),
    );

    expect(plans).toHaveLength(3);
    expect(plans.map((p) => p.member.kind)).toEqual(["button", "button", "button"]);
    expect(plans.map((p) => p.member.index)).toEqual([0, 1, 2]);
    expect(plans.map((p) => p.label)).toEqual(["Remote Top", "Remote Middle", "Remote Bottom"]);
  });

  it("a different channel list yields a different plan (the key is load-bearing, not incidental)", () => {
    const mapper = registry.forType("SceneController");
    const one = mapper!.matterEndpoints(sceneRemote([{ index: 0, label: "Only" }]));
    const six = mapper!.matterEndpoints(sceneRemote(Array.from({ length: 6 }, (_, i) => ({ index: i, label: `B${i}` }))));
    expect(one).toHaveLength(1);
    expect(six).toHaveLength(6);
  });

  function appliance(classes: readonly string[], reported?: string): MatterBridgeExposeDevice {
    return {
      logicalDeviceId: DEVICE_ID,
      friendlyName: "Appliance",
      deviceType: "Appliance",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Appliance",
        capabilities: [
          { key: "appliance.deviceClass", kind: "Enum", controllable: false, label: "Class", allowedTokens: classes, isCritical: false },
        ],
      },
      ...(reported !== undefined ? { canonicalState: { "appliance.deviceClass": { kind: "Enum", text: reported } } } : {}),
    };
  }

  function deviceTypeIds(plans: readonly EndpointPlan[]): number[] {
    return plans.map((p) => (p.type as unknown as { deviceType: number }).deviceType);
  }

  it("appliance.deviceClass picks the Matter device type: washer 0x0073, dryer 0x007C, dishwasher 0x0075", () => {
    const mapper = registry.forType("Appliance")!;
    expect(deviceTypeIds(mapper.matterEndpoints(appliance(["laundry_washer"])))).toEqual([0x0073]);
    expect(deviceTypeIds(mapper.matterEndpoints(appliance(["laundry_dryer"])))).toEqual([0x007c]);
    expect(deviceTypeIds(mapper.matterEndpoints(appliance(["dishwasher"])))).toEqual([0x0075]);
  });

  it("an appliance class whose Matter device type needs data the contract does not carry builds no endpoint", () => {
    const mapper = registry.forType("Appliance")!;
    for (const deviceClass of ["oven", "cooktop", "microwave_oven", "refrigerator"]) {
      expect(mapper.matterEndpoints(appliance([deviceClass])), deviceClass).toEqual([]);
    }
  });

  it("a declaration naming several classes builds nothing, whatever class the appliance reports", () => {
    const mapper = registry.forType("Appliance")!;
    const classes = ["laundry_washer", "dishwasher"];
    expect(mapper.matterEndpoints(appliance(classes))).toEqual([]);
    expect(mapper.matterEndpoints(appliance(classes, "dishwasher"))).toEqual([]);
  });
});

let canConstruct = true;
let probeRoot = "";
try {
  probeRoot = mkdtempSync(join(tmpdir(), "mb-cov-probe-"));
} catch {
  canConstruct = false;
}
const maybe = canConstruct ? describe : describe.skip;
if (!canConstruct) {
  // eslint-disable-next-line no-console
  console.warn("[mappingCoverage] command-only exercise SKIPPED: cannot create temp storage dir");
}

function exerciseCap(
  key: string,
  kind: CapabilityKind,
  controllable = true,
  allowedTokens?: readonly string[],
): CapabilityAvailability {
  return { key, kind, controllable, label: key, ...(allowedTokens ? { allowedTokens } : {}), isCritical: false };
}

async function act(
  endpoint: Endpoint,
  fn: (agent: Record<string, Record<string, (...a: unknown[]) => Promise<void>>>) => Promise<void>,
): Promise<void> {
  await endpoint.act((agent) =>
    fn(agent as unknown as Record<string, Record<string, (...a: unknown[]) => Promise<void>>>),
  );
}

maybe("Command-only keys are genuinely wired in Direction B (driven on a live endpoint)", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;
  let factory: EndpointFactory;
  let sink: FakeCommandSink;

  beforeAll(async () => {
    env = Environment.default;
    storageDir = mkdtempSync(join(tmpdir(), "mb-cov-"));
    env.vars.set("storage.path", storageDir);
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1", REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-cov",
    });
    server = await MatterServer.create({ config, environment: env });
    sink = new FakeCommandSink();
    factory = new EndpointFactory({
      exposureStore: createTestExposureStore(),
      aggregator: server.aggregator,
      registry: createDefaultMapperRegistry(),
      sink,
      fabricIndex: 1,
    });
  });

  afterAll(async () => {
    await server?.close();
    resetEndpointRuntimes();
    for (const d of [storageDir, probeRoot]) {
      if (d) {
        try {
          rmSync(d, { recursive: true, force: true });
        } catch {
        }
      }
    }
  });

  function reset(): void {
    sink.published.length = 0;
    sink.awaited.length = 0;
    sink.nextResponse = { success: true };
  }

  it("vacuum.command — an RvcRunMode change to Cleaning publishes vacuum.command=start", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "11110000-2222-3333-4444-555566667777",
      friendlyName: "Vacuum",
      deviceType: "Vacuum",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Vacuum",
        capabilities: [
          exerciseCap("vacuum.activity", "Enum", false, ["cleaning", "docked", "idle", "paused", "returning", "error"]),
          exerciseCap("vacuum.command", "Enum", true, ["start", "pause", "stop", "return_to_base", "locate"]),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["rvcRunMode"]!["changeToMode"]!({ newMode: 1 }));
    expect(
      sink.published.some((c) => c.request.values.some((v) => v.key === "vacuum.command" && v.tokenValue === "start")),
      "driving RvcRunMode→Cleaning must publish vacuum.command",
    ).toBe(true);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("mediaplayer.command — MediaPlayback Play publishes mediaplayer.command=play", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "22220000-2222-3333-4444-555566667777",
      friendlyName: "Media",
      deviceType: "MediaPlayer",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "MediaPlayer",
        capabilities: [
          exerciseCap("mediaplayer.state", "Enum", false, ["off", "idle", "playing", "paused", "buffering", "standby", "on"]),
          exerciseCap("mediaplayer.command", "Enum", true, ["play", "pause", "stop", "next", "previous"]),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["mediaPlayback"]!["play"]!());
    expect(
      sink.published.some((c) => c.request.values.some((v) => v.key === "mediaplayer.command" && v.tokenValue === "play")),
      "driving MediaPlayback Play must publish mediaplayer.command",
    ).toBe(true);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("chime.command — PlayChimeSound publishes chime.command=play, with the requested sound first", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "33330000-2222-3333-4444-555566667777",
      friendlyName: "Chime",
      deviceType: "Chime",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Chime",
        capabilities: [
          exerciseCap("chime.command", "Enum", true, ["play"]),
          exerciseCap("chime.sound", "OpenEnum", true, ["ding", "dong"]),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["chime"]!["playChimeSound"]!({ chimeId: 1 }));
    expect(sink.awaited.map((c) => c.request.values)).toEqual([
      [
        { key: "chime.sound", kind: "OpenEnum", textValue: "dong" },
        { key: "chime.command", kind: "Enum", tokenValue: "play" },
      ],
    ]);

    reset();
    await act(ep, (a) => a["chime"]!["playChimeSound"]!({}));
    expect(sink.awaited.map((c) => c.request.values)).toEqual([
      [{ key: "chime.command", kind: "Enum", tokenValue: "play" }],
    ]);

    reset();
    await expect(act(ep, (a) => a["chime"]!["playChimeSound"]!({ chimeId: 9 }))).rejects.toThrow();
    expect(sink.awaited).toEqual([]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("a chime that declares no sounds advertises one playable Default sound", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "33330000-2222-3333-4444-555566667778",
      friendlyName: "Plain chime",
      deviceType: "Chime",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Chime",
        capabilities: [exerciseCap("chime.command", "Enum", true, ["play"])],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["chime"]!["playChimeSound"]!({ chimeId: 0 }));
    expect(sink.awaited.map((c) => c.request.values)).toEqual([
      [{ key: "chime.command", kind: "Enum", tokenValue: "play" }],
    ]);
    await expect(act(ep, (a) => a["chime"]!["playChimeSound"]!({ chimeId: 1 }))).rejects.toThrow();

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("appliance.command — Operational State Start and Pause publish the matching appliance.command", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "44440000-2222-3333-4444-555566667777",
      friendlyName: "Washer",
      deviceType: "Appliance",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Appliance",
        capabilities: [
          exerciseCap("appliance.deviceClass", "Enum", false, ["laundry_washer"]),
          exerciseCap("appliance.command", "Enum", true, ["start", "pause", "resume", "stop"]),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["operationalState"]!["start"]!());
    await act(ep, (a) => a["operationalState"]!["pause"]!());
    expect(sink.awaited.map((c) => c.request.values)).toEqual([
      [{ key: "appliance.command", kind: "Enum", tokenValue: "start" }],
      [{ key: "appliance.command", kind: "Enum", tokenValue: "pause" }],
    ]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("airpurifier.command — HEPA and carbon ResetCondition publish the matching reset token, only when declared", async () => {
    const device: MatterBridgeExposeDevice = {
      logicalDeviceId: "55550000-2222-3333-4444-555566667777",
      friendlyName: "Purifier",
      deviceType: "AirPurifier",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "AirPurifier",
        capabilities: [
          exerciseCap("airpurifier.isOn", "Toggle"),
          exerciseCap("airpurifier.hepaFilterLife", "Number"),
          exerciseCap("airpurifier.carbonFilterLife", "Number"),
          exerciseCap("airpurifier.command", "Enum", true, ["reset_hepa_filter"]),
        ],
      },
    };
    const built = await factory.exposeDevice(device);
    const ep = built[0]!.endpoint as Endpoint;

    reset();
    await act(ep, (a) => a["hepaFilterMonitoring"]!["resetCondition"]!());
    expect(sink.awaited.map((c) => c.request.values)).toEqual([
      [{ key: "airpurifier.command", kind: "Enum", tokenValue: "reset_hepa_filter" }],
    ]);

    reset();
    await expect(act(ep, (a) => a["activatedCarbonFilterMonitoring"]!["resetCondition"]!())).rejects.toThrow();
    expect(sink.awaited).toEqual([]);

    await factory.unexposeDevice(device.logicalDeviceId);
  });

  it("every declared COMMAND_ONLY key has an exercise above (no unproven allowlist entry)", () => {
    const proven = new Set(["vacuum.command", "mediaplayer.command", "chime.command", "appliance.command", "airpurifier.command"]);
    const declared = new Set(Object.values(COMMAND_ONLY_KEYS).flat());
    expect([...declared].sort()).toEqual([...proven].sort());
  });
});
