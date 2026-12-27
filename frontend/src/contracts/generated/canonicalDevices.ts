// AUTO-GENERATED from Reeve.Contracts.Devices.Canonical. DO NOT EDIT BY HAND.
// Regenerate: dotnet run --project backend/contracts-codegen -- generate

import { z } from 'zod'
import { guidSchema, isoDateTimeSchema } from '../primitives'

export const capabilityKindSchema = z.enum(['Toggle', 'Enum', 'Number', 'Text', 'Color', 'Channel', 'OpenEnum', 'TokenSet'])
export type CapabilityKind = z.infer<typeof capabilityKindSchema>

export const capabilityRoleSchema = z.enum(['Control', 'Reading', 'Setting', 'Diagnostic'])
export type CapabilityRole = z.infer<typeof capabilityRoleSchema>

export const powerOnBehaviorTokenSchema = z.enum(['stay_off', 'turn_on', 'previous'])
export type PowerOnBehaviorToken = z.infer<typeof powerOnBehaviorTokenSchema>

export const childLockTokenSchema = z.enum(['locked', 'unlocked'])
export type ChildLockToken = z.infer<typeof childLockTokenSchema>

export const climateModeTokenSchema = z.enum(['system_off', 'heat', 'cool', 'auto', 'dry', 'fan_only'])
export type ClimateModeToken = z.infer<typeof climateModeTokenSchema>

export const climateRunningStateTokenSchema = z.enum(['idle', 'heat', 'cool', 'drying', 'fan', 'defrosting', 'preheating'])
export type ClimateRunningStateToken = z.infer<typeof climateRunningStateTokenSchema>

export const climatePresetTokenSchema = z.enum(['comfort', 'eco', 'away', 'boost', 'manual', 'home', 'sleep', 'activity'])
export type ClimatePresetToken = z.infer<typeof climatePresetTokenSchema>

export const enabledDisabledTokenSchema = z.enum(['enabled', 'disabled'])
export type EnabledDisabledToken = z.infer<typeof enabledDisabledTokenSchema>

export const scheduleWeekTokenSchema = z.enum(['weekdays_weekend', 'six_one', 'every_day', 'per_day'])
export type ScheduleWeekToken = z.infer<typeof scheduleWeekTokenSchema>

export const climateFanModeTokenSchema = z.enum(['auto', 'low', 'medium', 'high', 'turbo'])
export type ClimateFanModeToken = z.infer<typeof climateFanModeTokenSchema>

export const climateSwingModeTokenSchema = z.enum(['off', 'on', 'auto', 'low', 'mid', 'high', 'top'])
export type ClimateSwingModeToken = z.infer<typeof climateSwingModeTokenSchema>

export const coverStateTokenSchema = z.enum(['open', 'close', 'stop', 'opening', 'closing'])
export type CoverStateToken = z.infer<typeof coverStateTokenSchema>

export const coverDeviceClassTokenSchema = z.enum(['garage', 'blind', 'curtain', 'shade'])
export type CoverDeviceClassToken = z.infer<typeof coverDeviceClassTokenSchema>

export const lockStateTokenSchema = z.enum(['locked', 'unlocked', 'jammed', 'unknown', 'locking', 'unlocking', 'unlatched'])
export type LockStateToken = z.infer<typeof lockStateTokenSchema>

export const doorStateTokenSchema = z.enum(['open', 'closed', 'opening', 'closing', 'ajar'])
export type DoorStateToken = z.infer<typeof doorStateTokenSchema>

export const fanModeTokenSchema = z.enum(['stopped', 'low', 'medium', 'high', 'auto'])
export type FanModeToken = z.infer<typeof fanModeTokenSchema>

export const fanDirectionTokenSchema = z.enum(['forward', 'reverse'])
export type FanDirectionToken = z.infer<typeof fanDirectionTokenSchema>

export const detectorSensitivityTokenSchema = z.enum(['low', 'standard', 'high'])
export type DetectorSensitivityToken = z.infer<typeof detectorSensitivityTokenSchema>

export const alarmStateTokenSchema = z.enum(['normal', 'warning', 'critical'])
export type AlarmStateToken = z.infer<typeof alarmStateTokenSchema>

export const valveStateTokenSchema = z.enum(['opening', 'closing', 'stopped'])
export type ValveStateToken = z.infer<typeof valveStateTokenSchema>

export const humidifierDeviceClassTokenSchema = z.enum(['humidifier', 'dehumidifier'])
export type HumidifierDeviceClassToken = z.infer<typeof humidifierDeviceClassTokenSchema>

export const vacuumActivityTokenSchema = z.enum(['cleaning', 'docked', 'idle', 'paused', 'returning', 'error'])
export type VacuumActivityToken = z.infer<typeof vacuumActivityTokenSchema>

export const vacuumCommandTokenSchema = z.enum(['start', 'pause', 'stop', 'return_to_base', 'locate'])
export type VacuumCommandToken = z.infer<typeof vacuumCommandTokenSchema>

export const mediaPlayerStateTokenSchema = z.enum(['off', 'idle', 'playing', 'paused', 'buffering', 'standby', 'on'])
export type MediaPlayerStateToken = z.infer<typeof mediaPlayerStateTokenSchema>

export const mediaPlayerCommandTokenSchema = z.enum(['play', 'pause', 'stop', 'next', 'previous'])
export type MediaPlayerCommandToken = z.infer<typeof mediaPlayerCommandTokenSchema>

export const alarmControlPanelStateTokenSchema = z.enum(['disarmed', 'armed_home', 'armed_away', 'armed_night', 'armed_vacation', 'armed_custom_bypass', 'pending', 'arming', 'disarming', 'triggered'])
export type AlarmControlPanelStateToken = z.infer<typeof alarmControlPanelStateTokenSchema>

export const cameraStreamStateTokenSchema = z.enum(['idle', 'streaming', 'unavailable'])
export type CameraStreamStateToken = z.infer<typeof cameraStreamStateTokenSchema>

export const triStateAutoTokenSchema = z.enum(['on', 'off', 'auto'])
export type TriStateAutoToken = z.infer<typeof triStateAutoTokenSchema>

export const twoWayTalkTokenSchema = z.enum(['none', 'half_duplex', 'full_duplex'])
export type TwoWayTalkToken = z.infer<typeof twoWayTalkTokenSchema>

export const threeLevelAutoTokenSchema = z.enum(['auto', 'low', 'medium', 'high'])
export type ThreeLevelAutoToken = z.infer<typeof threeLevelAutoTokenSchema>

export const chimeCommandTokenSchema = z.enum(['play'])
export type ChimeCommandToken = z.infer<typeof chimeCommandTokenSchema>

export const applianceDeviceClassTokenSchema = z.enum(['microwave_oven', 'oven', 'cooktop', 'dishwasher', 'laundry_washer', 'laundry_dryer', 'refrigerator'])
export type ApplianceDeviceClassToken = z.infer<typeof applianceDeviceClassTokenSchema>

export const applianceOperationalStateTokenSchema = z.enum(['stopped', 'running', 'paused', 'error'])
export type ApplianceOperationalStateToken = z.infer<typeof applianceOperationalStateTokenSchema>

export const applianceCommandTokenSchema = z.enum(['start', 'pause', 'resume', 'stop'])
export type ApplianceCommandToken = z.infer<typeof applianceCommandTokenSchema>

export const airQualityTokenSchema = z.enum(['good', 'fair', 'moderate', 'poor', 'very_poor', 'extremely_poor'])
export type AirQualityToken = z.infer<typeof airQualityTokenSchema>

export const filterChangeIndicationTokenSchema = z.enum(['ok', 'warning', 'critical'])
export type FilterChangeIndicationToken = z.infer<typeof filterChangeIndicationTokenSchema>

export const airPurifierCommandTokenSchema = z.enum(['reset_hepa_filter', 'reset_carbon_filter'])
export type AirPurifierCommandToken = z.infer<typeof airPurifierCommandTokenSchema>

export const evChargerStateTokenSchema = z.enum(['not_plugged_in', 'plugged_in_no_demand', 'plugged_in_demand', 'plugged_in_charging', 'plugged_in_discharging', 'session_ending', 'fault'])
export type EvChargerStateToken = z.infer<typeof evChargerStateTokenSchema>

export const ColorModel = {
  Rgb: 0,
  HueSaturation: 1,
  Xy: 2,
} as const
export type ColorModel = (typeof ColorModel)[keyof typeof ColorModel]
export const colorModelSchema = z.nativeEnum(ColorModel)

export const colorValueSchema = z.object({
  red: z.number(),
  green: z.number(),
  blue: z.number(),
  model: colorModelSchema,
  hue: z.number().nullable().optional(),
  saturation: z.number().nullable().optional(),
  x: z.number().nullable().optional(),
  y: z.number().nullable().optional(),
}).passthrough()
export type ColorValue = z.infer<typeof colorValueSchema>

export const powerSpecSchema = z.object({
  power: z.number().nullable().optional(),
  energy: z.number().nullable().optional(),
  voltage: z.number().nullable().optional(),
  current: z.number().nullable().optional(),
}).passthrough()
export type PowerSpec = z.infer<typeof powerSpecSchema>

export const switchChannelSchema = z.object({
  index: z.number(),
  isOn: z.boolean(),
  label: z.string().nullable().optional(),
}).passthrough()
export type SwitchChannel = z.infer<typeof switchChannelSchema>

export const outletChannelSchema = z.object({
  index: z.number(),
  isOn: z.boolean(),
  power: powerSpecSchema.nullable().optional(),
  label: z.string().nullable().optional(),
  brightness: z.number().nullable().optional(),
}).passthrough()
export type OutletChannel = z.infer<typeof outletChannelSchema>

export const applianceChannelSchema = z.object({
  index: z.number(),
  label: z.string().nullable().optional(),
  targetTemperature: z.number().nullable().optional(),
  currentTemperature: z.number().nullable().optional(),
  temperatureLevel: z.string().nullable().optional(),
  isOn: z.boolean().nullable().optional(),
}).passthrough()
export type ApplianceChannel = z.infer<typeof applianceChannelSchema>

export const buttonChannelSchema = z.object({
  index: z.number(),
  label: z.string().nullable().optional(),
}).passthrough()
export type ButtonChannel = z.infer<typeof buttonChannelSchema>

export const unmappedPropertyValueTypeSchema = z.enum(['String', 'Number', 'Boolean', 'Json', 'Enum'])
export type UnmappedPropertyValueType = z.infer<typeof unmappedPropertyValueTypeSchema>

export const canonicalUnmappedPropertySchema = z.object({
  key: z.string(),
  valueType: unmappedPropertyValueTypeSchema,
  currentValue: z.string().nullable(),
  displayName: z.string().nullable().optional(),
  allowedValues: z.array(z.string()).nullable().optional(),
  writable: z.boolean(),
  unit: z.string().nullable().optional(),
  description: z.string().nullable().optional(),
}).passthrough()
export type CanonicalUnmappedProperty = z.infer<typeof canonicalUnmappedPropertySchema>

export const switchDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Switch'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  channels: z.array(switchChannelSchema).nullable().optional(),
  backlight: z.boolean().nullable().optional(),
  powerOnBehavior: powerOnBehaviorTokenSchema.nullable().optional(),
  childLock: childLockTokenSchema.nullable().optional(),
  indicatorMode: z.string().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type SwitchDevice = z.infer<typeof switchDeviceSchema>

export const lightDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Light'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  isOn: z.boolean(),
  brightness: z.number().nullable().optional(),
  colorTemperature: z.number().nullable().optional(),
  color: colorValueSchema.nullable().optional(),
  effect: z.string().nullable().optional(),
  transition: z.number().nullable().optional(),
  colorMode: z.string().nullable().optional(),
  effectSpeed: z.number().nullable().optional(),
  musicMode: z.boolean().nullable().optional(),
  musicEffect: z.string().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type LightDevice = z.infer<typeof lightDeviceSchema>

export const outletDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Outlet'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  channels: z.array(outletChannelSchema).nullable().optional(),
  power: powerSpecSchema.nullable().optional(),
  backlight: z.boolean().nullable().optional(),
  powerOnBehavior: powerOnBehaviorTokenSchema.nullable().optional(),
  childLock: childLockTokenSchema.nullable().optional(),
  indicatorMode: z.string().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type OutletDevice = z.infer<typeof outletDeviceSchema>

export const sensorDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Sensor'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  temperature: z.number().nullable().optional(),
  humidity: z.number().nullable().optional(),
  illuminance: z.number().nullable().optional(),
  pressure: z.number().nullable().optional(),
  motionDetected: z.boolean().nullable().optional(),
  batteryLevel: z.number().nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  linkQuality: z.number().nullable().optional(),
  contactOpen: z.boolean().nullable().optional(),
  co2: z.number().nullable().optional(),
  voc: z.number().nullable().optional(),
  pm1: z.number().nullable().optional(),
  pm25: z.number().nullable().optional(),
  pm10: z.number().nullable().optional(),
  formaldehyde: z.number().nullable().optional(),
  airQualityIndex: z.number().nullable().optional(),
  soilMoisture: z.number().nullable().optional(),
  noise: z.number().nullable().optional(),
  uvIndex: z.number().nullable().optional(),
  power: z.number().nullable().optional(),
  energy: z.number().nullable().optional(),
  voltage: z.number().nullable().optional(),
  current: z.number().nullable().optional(),
  occupancyDetected: z.boolean().nullable().optional(),
  presenceDetected: z.boolean().nullable().optional(),
  leakDetected: z.boolean().nullable().optional(),
  vibrationDetected: z.boolean().nullable().optional(),
  tamperDetected: z.boolean().nullable().optional(),
  gasDetected: z.boolean().nullable().optional(),
  flow: z.number().nullable().optional(),
  carbonMonoxide: z.number().nullable().optional(),
  nitrogenDioxide: z.number().nullable().optional(),
  ozone: z.number().nullable().optional(),
  radon: z.number().nullable().optional(),
  rainDetected: z.boolean().nullable().optional(),
  freezeDetected: z.boolean().nullable().optional(),
  energyPrice: z.number().nullable().optional(),
  energyPriceCurrency: z.string().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type SensorDevice = z.infer<typeof sensorDeviceSchema>

export const climateDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Climate'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  currentTemperature: z.number().nullable().optional(),
  targetTemperature: z.number().nullable().optional(),
  setpointMin: z.number().nullable().optional(),
  setpointMax: z.number().nullable().optional(),
  mode: climateModeTokenSchema.nullable().optional(),
  runningState: climateRunningStateTokenSchema.nullable().optional(),
  localTemperatureCalibration: z.number().nullable().optional(),
  preset: climatePresetTokenSchema.nullable().optional(),
  position: z.number().nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  workdaysSchedule: z.string().nullable().optional(),
  holidaysSchedule: z.string().nullable().optional(),
  childLock: childLockTokenSchema.nullable().optional(),
  awayMode: enabledDisabledTokenSchema.nullable().optional(),
  autoLock: enabledDisabledTokenSchema.nullable().optional(),
  windowDetection: enabledDisabledTokenSchema.nullable().optional(),
  ecoTemperature: z.number().nullable().optional(),
  comfortTemperature: z.number().nullable().optional(),
  awayPresetTemperature: z.number().nullable().optional(),
  boostTime: z.number().nullable().optional(),
  awayPresetDays: z.number().nullable().optional(),
  week: scheduleWeekTokenSchema.nullable().optional(),
  heatingSetpoint: z.number().nullable().optional(),
  coolingSetpoint: z.number().nullable().optional(),
  currentHumidity: z.number().nullable().optional(),
  targetHumidity: z.number().nullable().optional(),
  fanMode: climateFanModeTokenSchema.nullable().optional(),
  swingMode: climateSwingModeTokenSchema.nullable().optional(),
  swingHorizontalMode: climateSwingModeTokenSchema.nullable().optional(),
  batteryLevel: z.number().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type ClimateDevice = z.infer<typeof climateDeviceSchema>

export const coverDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Cover'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  position: z.number().nullable().optional(),
  state: coverStateTokenSchema.nullable().optional(),
  moving: z.boolean().nullable().optional(),
  tiltAngle: z.number().nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  tiltPercent: z.number().nullable().optional(),
  deviceClass: coverDeviceClassTokenSchema.nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type CoverDevice = z.infer<typeof coverDeviceSchema>

export const lockDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Lock'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  lockState: lockStateTokenSchema.nullable().optional(),
  batteryLevel: z.number().nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  doorState: doorStateTokenSchema.nullable().optional(),
  changedBy: z.string().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type LockDevice = z.infer<typeof lockDeviceSchema>

export const fanDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Fan'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  isOn: z.boolean(),
  fanMode: fanModeTokenSchema.nullable().optional(),
  oscillating: z.boolean().nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  percent: z.number().nullable().optional(),
  presetMode: z.string().nullable().optional(),
  direction: fanDirectionTokenSchema.nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type FanDevice = z.infer<typeof fanDeviceSchema>

export const smokeCoDetectorDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('SmokeCoDetector'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  smokeDetected: z.boolean().nullable().optional(),
  coDetected: z.boolean().nullable().optional(),
  coPpm: z.number().nullable().optional(),
  testMode: z.boolean().nullable().optional(),
  batteryLevel: z.number().nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  endOfLife: z.boolean().nullable().optional(),
  faultDetected: z.boolean().nullable().optional(),
  muted: z.boolean().nullable().optional(),
  sensitivity: detectorSensitivityTokenSchema.nullable().optional(),
  alarmState: alarmStateTokenSchema.nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type SmokeCoDetectorDevice = z.infer<typeof smokeCoDetectorDeviceSchema>

export const gasDetectorDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('GasDetector'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  gasDetected: z.boolean().nullable().optional(),
  gasConcentration: z.number().nullable().optional(),
  testMode: z.boolean().nullable().optional(),
  batteryLevel: z.number().nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  endOfLife: z.boolean().nullable().optional(),
  faultDetected: z.boolean().nullable().optional(),
  muted: z.boolean().nullable().optional(),
  sensitivity: detectorSensitivityTokenSchema.nullable().optional(),
  alarmState: alarmStateTokenSchema.nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type GasDetectorDevice = z.infer<typeof gasDetectorDeviceSchema>

export const valveDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Valve'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  isOpen: z.boolean(),
  state: valveStateTokenSchema.nullable().optional(),
  position: z.number().nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type ValveDevice = z.infer<typeof valveDeviceSchema>

export const coordinatorDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Coordinator'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  firmwareVersion: z.string().nullable().optional(),
  networkChannel: z.string().nullable().optional(),
  networkAddress: z.string().nullable().optional(),
  pairedDeviceCount: z.number().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type CoordinatorDevice = z.infer<typeof coordinatorDeviceSchema>

export const sirenDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Siren'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  isOn: z.boolean(),
  tone: z.string().nullable().optional(),
  volume: z.number().nullable().optional(),
  duration: z.number().nullable().optional(),
  strobe: z.boolean().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type SirenDevice = z.infer<typeof sirenDeviceSchema>

export const humidifierDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Humidifier'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  isOn: z.boolean(),
  currentHumidity: z.number().nullable().optional(),
  targetHumidity: z.number().nullable().optional(),
  mode: z.string().nullable().optional(),
  deviceClass: humidifierDeviceClassTokenSchema.nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type HumidifierDevice = z.infer<typeof humidifierDeviceSchema>

export const waterHeaterDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('WaterHeater'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  isOn: z.boolean(),
  currentTemperature: z.number().nullable().optional(),
  targetTemperature: z.number().nullable().optional(),
  mode: z.string().nullable().optional(),
  awayMode: z.boolean().nullable().optional(),
  boost: z.boolean().nullable().optional(),
  boostDuration: z.number().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type WaterHeaterDevice = z.infer<typeof waterHeaterDeviceSchema>

export const vacuumDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Vacuum'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  activity: vacuumActivityTokenSchema.nullable().optional(),
  command: vacuumCommandTokenSchema.nullable().optional(),
  fanSpeed: z.string().nullable().optional(),
  batteryLevel: z.number().nullable().optional(),
  selectedAreas: z.array(z.string()).nullable().optional(),
  currentArea: z.string().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type VacuumDevice = z.infer<typeof vacuumDeviceSchema>

export const sceneControllerDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('SceneController'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  batteryLevel: z.number().nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  buttons: z.array(buttonChannelSchema).nullable().optional(),
  lastUsedDial: z.number().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type SceneControllerDevice = z.infer<typeof sceneControllerDeviceSchema>

export const mediaPlayerDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('MediaPlayer'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  state: mediaPlayerStateTokenSchema.nullable().optional(),
  volume: z.number().nullable().optional(),
  isMuted: z.boolean().nullable().optional(),
  source: z.string().nullable().optional(),
  soundMode: z.string().nullable().optional(),
  mediaTitle: z.string().nullable().optional(),
  mediaArtist: z.string().nullable().optional(),
  command: mediaPlayerCommandTokenSchema.nullable().optional(),
  position: z.number().nullable().optional(),
  duration: z.number().nullable().optional(),
  isOn: z.boolean().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type MediaPlayerDevice = z.infer<typeof mediaPlayerDeviceSchema>

export const alarmControlPanelDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('AlarmControlPanel'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  state: alarmControlPanelStateTokenSchema.nullable().optional(),
  batteryLow: z.boolean().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type AlarmControlPanelDevice = z.infer<typeof alarmControlPanelDeviceSchema>

export const cameraDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Camera'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  streamState: cameraStreamStateTokenSchema.nullable().optional(),
  motion: z.boolean().nullable().optional(),
  motionDetection: z.boolean().nullable().optional(),
  motionSensitivity: z.number().nullable().optional(),
  privacyShutter: z.boolean().nullable().optional(),
  livestreamPrivacy: z.boolean().nullable().optional(),
  recordingPrivacy: z.boolean().nullable().optional(),
  recording: z.boolean().nullable().optional(),
  snapshotRecording: z.boolean().nullable().optional(),
  nightVision: triStateAutoTokenSchema.nullable().optional(),
  nightVisionIllumination: triStateAutoTokenSchema.nullable().optional(),
  hdrMode: z.boolean().nullable().optional(),
  imageFlipHorizontal: z.boolean().nullable().optional(),
  imageFlipVertical: z.boolean().nullable().optional(),
  imageRotation: z.number().nullable().optional(),
  frameRate: z.number().nullable().optional(),
  pan: z.number().nullable().optional(),
  tilt: z.number().nullable().optional(),
  zoom: z.number().nullable().optional(),
  ptzPreset: z.string().nullable().optional(),
  ptzMoving: z.boolean().nullable().optional(),
  microphoneMuted: z.boolean().nullable().optional(),
  microphoneVolume: z.number().nullable().optional(),
  microphoneAgc: z.boolean().nullable().optional(),
  speakerMuted: z.boolean().nullable().optional(),
  speakerVolume: z.number().nullable().optional(),
  twoWayTalk: twoWayTalkTokenSchema.nullable().optional(),
  statusLight: z.boolean().nullable().optional(),
  statusLightBrightness: threeLevelAutoTokenSchema.nullable().optional(),
  chimeEnabled: z.boolean().nullable().optional(),
  chimeSound: z.string().nullable().optional(),
  light: z.boolean().nullable().optional(),
  lightBrightness: z.number().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type CameraDevice = z.infer<typeof cameraDeviceSchema>

export const chimeDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Chime'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  command: chimeCommandTokenSchema.nullable().optional(),
  sound: z.string().nullable().optional(),
  enabled: z.boolean().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type ChimeDevice = z.infer<typeof chimeDeviceSchema>

export const applianceDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('Appliance'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  deviceClass: applianceDeviceClassTokenSchema.nullable().optional(),
  operationalState: applianceOperationalStateTokenSchema.nullable().optional(),
  command: applianceCommandTokenSchema.nullable().optional(),
  mode: z.string().nullable().optional(),
  phase: z.string().nullable().optional(),
  remainingTime: z.number().nullable().optional(),
  error: z.string().nullable().optional(),
  isOn: z.boolean().nullable().optional(),
  channels: z.array(applianceChannelSchema).nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type ApplianceDevice = z.infer<typeof applianceDeviceSchema>

export const airPurifierDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('AirPurifier'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  isOn: z.boolean(),
  fanMode: fanModeTokenSchema.nullable().optional(),
  oscillating: z.boolean().nullable().optional(),
  percent: z.number().nullable().optional(),
  presetMode: z.string().nullable().optional(),
  direction: fanDirectionTokenSchema.nullable().optional(),
  temperature: z.number().nullable().optional(),
  humidity: z.number().nullable().optional(),
  co2: z.number().nullable().optional(),
  voc: z.number().nullable().optional(),
  pm1: z.number().nullable().optional(),
  pm25: z.number().nullable().optional(),
  pm10: z.number().nullable().optional(),
  formaldehyde: z.number().nullable().optional(),
  airQualityIndex: z.number().nullable().optional(),
  airQuality: airQualityTokenSchema.nullable().optional(),
  hepaFilterLife: z.number().nullable().optional(),
  carbonFilterLife: z.number().nullable().optional(),
  hepaFilterChange: filterChangeIndicationTokenSchema.nullable().optional(),
  carbonFilterChange: filterChangeIndicationTokenSchema.nullable().optional(),
  command: airPurifierCommandTokenSchema.nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type AirPurifierDevice = z.infer<typeof airPurifierDeviceSchema>

export const evChargerDeviceSchema = z.object({
  id: guidSchema,
  sourceId: z.string(),
  friendlyName: z.string(),
  type: z.literal('EvCharger'),
  online: z.boolean(),
  lastUpdateUtc: isoDateTimeSchema.nullable(),
  state: evChargerStateTokenSchema.nullable().optional(),
  chargingEnabled: z.boolean().nullable().optional(),
  maximumChargeCurrent: z.number().nullable().optional(),
  circuitCapacity: z.number().nullable().optional(),
  sessionEnergy: z.number().nullable().optional(),
  sessionDuration: z.number().nullable().optional(),
  power: z.number().nullable().optional(),
  energy: z.number().nullable().optional(),
  mode: z.string().nullable().optional(),
  fault: z.string().nullable().optional(),
  stateOfCharge: z.number().nullable().optional(),
  unmappedProperties: z.array(canonicalUnmappedPropertySchema).nullable().optional(),
}).passthrough()
export type EvChargerDevice = z.infer<typeof evChargerDeviceSchema>

export interface CanonicalCapabilityDescriptor {
  key: string
  kind: CapabilityKind
  label: string
  unit?: string
  min?: number
  max?: number
  step?: number
  allowedTokens?: readonly string[]
  role?: CapabilityRole
  isCommand?: boolean
  restingTokens?: readonly string[]
  supersededBy?: string
}

export const canonicalCapabilityCatalog = {
  Switch: [
    { key: 'switch.channels', kind: 'Channel', label: 'Channels' },
    { key: 'switch.backlight', kind: 'Toggle', label: 'Backlight', role: 'Setting' },
    { key: 'switch.powerOnBehavior', kind: 'Enum', label: 'Power on behavior', allowedTokens: ['stay_off', 'turn_on', 'previous'], role: 'Setting' },
    { key: 'switch.childLock', kind: 'Enum', label: 'Child lock', allowedTokens: ['locked', 'unlocked'], role: 'Setting' },
    { key: 'switch.indicatorMode', kind: 'OpenEnum', label: 'Indicator mode', role: 'Setting' },
  ],
  Light: [
    { key: 'light.isOn', kind: 'Toggle', label: 'Is on' },
    { key: 'light.brightness', kind: 'Number', label: 'Brightness', unit: 'percent', min: 0, max: 100 },
    { key: 'light.colorTemperature', kind: 'Number', label: 'Color temperature', unit: 'kelvin', min: 1000, max: 12000 },
    { key: 'light.color', kind: 'Color', label: 'Color' },
    { key: 'light.effect', kind: 'OpenEnum', label: 'Effect' },
    { key: 'light.transition', kind: 'Number', label: 'Transition', unit: 'second', min: 0, max: 300, role: 'Setting' },
    { key: 'light.colorMode', kind: 'OpenEnum', label: 'Color mode' },
    { key: 'light.effectSpeed', kind: 'Number', label: 'Effect speed', unit: 'percent', min: 0, max: 100, step: 1 },
    { key: 'light.musicMode', kind: 'Toggle', label: 'Music mode' },
    { key: 'light.musicEffect', kind: 'OpenEnum', label: 'Music effect' },
  ],
  Outlet: [
    { key: 'outlet.channels', kind: 'Channel', label: 'Channels' },
    { key: 'outlet.power.power', kind: 'Number', label: 'Power', unit: 'watt' },
    { key: 'outlet.power.energy', kind: 'Number', label: 'Energy', unit: 'watt_hour' },
    { key: 'outlet.power.voltage', kind: 'Number', label: 'Voltage', unit: 'volt', role: 'Reading' },
    { key: 'outlet.power.current', kind: 'Number', label: 'Current', unit: 'ampere' },
    { key: 'outlet.backlight', kind: 'Toggle', label: 'Backlight', role: 'Setting' },
    { key: 'outlet.powerOnBehavior', kind: 'Enum', label: 'Power on behavior', allowedTokens: ['stay_off', 'turn_on', 'previous'], role: 'Setting' },
    { key: 'outlet.childLock', kind: 'Enum', label: 'Child lock', allowedTokens: ['locked', 'unlocked'], role: 'Setting' },
    { key: 'outlet.indicatorMode', kind: 'OpenEnum', label: 'Indicator mode', role: 'Setting' },
  ],
  Sensor: [
    { key: 'sensor.temperature', kind: 'Number', label: 'Temperature', unit: 'celsius' },
    { key: 'sensor.humidity', kind: 'Number', label: 'Humidity', unit: 'percent', min: 0, max: 100 },
    { key: 'sensor.illuminance', kind: 'Number', label: 'Illuminance', unit: 'lux' },
    { key: 'sensor.pressure', kind: 'Number', label: 'Pressure', unit: 'hectopascal' },
    { key: 'sensor.motionDetected', kind: 'Toggle', label: 'Motion detected' },
    { key: 'sensor.batteryLevel', kind: 'Number', label: 'Battery level', unit: 'percent', min: 0, max: 100, role: 'Diagnostic' },
    { key: 'sensor.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
    { key: 'sensor.linkQuality', kind: 'Number', label: 'Link quality', unit: 'lqi', min: 0, max: 255, role: 'Diagnostic' },
    { key: 'sensor.contactOpen', kind: 'Toggle', label: 'Contact open' },
    { key: 'sensor.co2', kind: 'Number', label: 'Co2', unit: 'ppm' },
    { key: 'sensor.voc', kind: 'Number', label: 'Voc', unit: 'microgram_per_cubic_meter' },
    { key: 'sensor.pm1', kind: 'Number', label: 'Pm1', unit: 'microgram_per_cubic_meter' },
    { key: 'sensor.pm25', kind: 'Number', label: 'Pm25', unit: 'microgram_per_cubic_meter' },
    { key: 'sensor.pm10', kind: 'Number', label: 'Pm10', unit: 'microgram_per_cubic_meter' },
    { key: 'sensor.formaldehyde', kind: 'Number', label: 'Formaldehyde', unit: 'microgram_per_cubic_meter' },
    { key: 'sensor.airQualityIndex', kind: 'Number', label: 'Air quality index', unit: 'index' },
    { key: 'sensor.soilMoisture', kind: 'Number', label: 'Soil moisture', unit: 'percent', min: 0, max: 100 },
    { key: 'sensor.noise', kind: 'Number', label: 'Noise', unit: 'decibel' },
    { key: 'sensor.uvIndex', kind: 'Number', label: 'Uv index', unit: 'index' },
    { key: 'sensor.power', kind: 'Number', label: 'Power', unit: 'watt' },
    { key: 'sensor.energy', kind: 'Number', label: 'Energy', unit: 'watt_hour' },
    { key: 'sensor.voltage', kind: 'Number', label: 'Voltage', unit: 'volt', role: 'Diagnostic' },
    { key: 'sensor.current', kind: 'Number', label: 'Current', unit: 'ampere' },
    { key: 'sensor.occupancyDetected', kind: 'Toggle', label: 'Occupancy detected' },
    { key: 'sensor.presenceDetected', kind: 'Toggle', label: 'Presence detected' },
    { key: 'sensor.leakDetected', kind: 'Toggle', label: 'Leak detected' },
    { key: 'sensor.vibrationDetected', kind: 'Toggle', label: 'Vibration detected' },
    { key: 'sensor.tamperDetected', kind: 'Toggle', label: 'Tamper detected' },
    { key: 'sensor.gasDetected', kind: 'Toggle', label: 'Gas detected' },
    { key: 'sensor.flow', kind: 'Number', label: 'Flow', unit: 'cubic_meter_per_hour' },
    { key: 'sensor.carbonMonoxide', kind: 'Number', label: 'Carbon monoxide', unit: 'ppm' },
    { key: 'sensor.nitrogenDioxide', kind: 'Number', label: 'Nitrogen dioxide', unit: 'microgram_per_cubic_meter' },
    { key: 'sensor.ozone', kind: 'Number', label: 'Ozone', unit: 'microgram_per_cubic_meter' },
    { key: 'sensor.radon', kind: 'Number', label: 'Radon', unit: 'becquerel_per_cubic_meter' },
    { key: 'sensor.rainDetected', kind: 'Toggle', label: 'Rain detected' },
    { key: 'sensor.freezeDetected', kind: 'Toggle', label: 'Freeze detected' },
    { key: 'sensor.energyPrice', kind: 'Number', label: 'Energy price', unit: 'currency_per_kilowatt_hour' },
    { key: 'sensor.energyPriceCurrency', kind: 'Text', label: 'Energy price currency' },
  ],
  Climate: [
    { key: 'climate.currentTemperature', kind: 'Number', label: 'Current temperature', unit: 'celsius' },
    { key: 'climate.targetTemperature', kind: 'Number', label: 'Target temperature', unit: 'celsius' },
    { key: 'climate.setpointMin', kind: 'Number', label: 'Setpoint min', unit: 'celsius', role: 'Setting' },
    { key: 'climate.setpointMax', kind: 'Number', label: 'Setpoint max', unit: 'celsius', role: 'Setting' },
    { key: 'climate.mode', kind: 'Enum', label: 'Mode', allowedTokens: ['system_off', 'heat', 'cool', 'auto', 'dry', 'fan_only'] },
    { key: 'climate.runningState', kind: 'Enum', label: 'Running state', allowedTokens: ['idle', 'heat', 'cool', 'drying', 'fan', 'defrosting', 'preheating'] },
    { key: 'climate.localTemperatureCalibration', kind: 'Number', label: 'Local temperature calibration', unit: 'celsius', role: 'Setting' },
    { key: 'climate.preset', kind: 'Enum', label: 'Preset', allowedTokens: ['comfort', 'eco', 'away', 'boost', 'manual', 'home', 'sleep', 'activity'] },
    { key: 'climate.position', kind: 'Number', label: 'Position', unit: 'percent', min: 0, max: 100 },
    { key: 'climate.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
    { key: 'climate.workdaysSchedule', kind: 'Text', label: 'Workdays schedule', role: 'Setting' },
    { key: 'climate.holidaysSchedule', kind: 'Text', label: 'Holidays schedule', role: 'Setting' },
    { key: 'climate.childLock', kind: 'Enum', label: 'Child lock', allowedTokens: ['locked', 'unlocked'], role: 'Setting' },
    { key: 'climate.awayMode', kind: 'Enum', label: 'Away mode', allowedTokens: ['enabled', 'disabled'] },
    { key: 'climate.autoLock', kind: 'Enum', label: 'Auto lock', allowedTokens: ['enabled', 'disabled'], role: 'Setting' },
    { key: 'climate.windowDetection', kind: 'Enum', label: 'Window detection', allowedTokens: ['enabled', 'disabled'], role: 'Setting' },
    { key: 'climate.ecoTemperature', kind: 'Number', label: 'Eco temperature', unit: 'celsius', role: 'Setting' },
    { key: 'climate.comfortTemperature', kind: 'Number', label: 'Comfort temperature', unit: 'celsius', role: 'Setting' },
    { key: 'climate.awayPresetTemperature', kind: 'Number', label: 'Away preset temperature', unit: 'celsius', role: 'Setting' },
    { key: 'climate.boostTime', kind: 'Number', label: 'Boost time', unit: 'minute', role: 'Setting' },
    { key: 'climate.awayPresetDays', kind: 'Number', label: 'Away preset days', unit: 'day', role: 'Setting' },
    { key: 'climate.week', kind: 'Enum', label: 'Week', allowedTokens: ['weekdays_weekend', 'six_one', 'every_day', 'per_day'], role: 'Setting' },
    { key: 'climate.heatingSetpoint', kind: 'Number', label: 'Heating setpoint', unit: 'celsius' },
    { key: 'climate.coolingSetpoint', kind: 'Number', label: 'Cooling setpoint', unit: 'celsius' },
    { key: 'climate.currentHumidity', kind: 'Number', label: 'Current humidity', unit: 'percent', min: 0, max: 100 },
    { key: 'climate.targetHumidity', kind: 'Number', label: 'Target humidity', unit: 'percent', min: 0, max: 100 },
    { key: 'climate.fanMode', kind: 'Enum', label: 'Fan mode', allowedTokens: ['auto', 'low', 'medium', 'high', 'turbo'] },
    { key: 'climate.swingMode', kind: 'Enum', label: 'Swing mode', allowedTokens: ['off', 'on', 'auto', 'low', 'mid', 'high', 'top'] },
    { key: 'climate.swingHorizontalMode', kind: 'Enum', label: 'Swing horizontal mode', allowedTokens: ['off', 'on', 'auto', 'low', 'mid', 'high', 'top'] },
    { key: 'climate.batteryLevel', kind: 'Number', label: 'Battery level', unit: 'percent', min: 0, max: 100, role: 'Diagnostic' },
  ],
  Cover: [
    { key: 'cover.position', kind: 'Number', label: 'Position', unit: 'percent', min: 0, max: 100 },
    { key: 'cover.state', kind: 'Enum', label: 'State', allowedTokens: ['open', 'close', 'stop', 'opening', 'closing'], isCommand: true, restingTokens: ['open', 'close'], supersededBy: 'cover.position' },
    { key: 'cover.moving', kind: 'Toggle', label: 'Moving', isCommand: true },
    { key: 'cover.tiltAngle', kind: 'Number', label: 'Tilt angle', unit: 'degree', min: 0, max: 360 },
    { key: 'cover.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
    { key: 'cover.tiltPercent', kind: 'Number', label: 'Tilt percent', unit: 'percent', min: 0, max: 100 },
    { key: 'cover.deviceClass', kind: 'Enum', label: 'Device class', allowedTokens: ['garage', 'blind', 'curtain', 'shade'] },
  ],
  Lock: [
    { key: 'lock.lockState', kind: 'Enum', label: 'Lock state', allowedTokens: ['locked', 'unlocked', 'jammed', 'unknown', 'locking', 'unlocking', 'unlatched'] },
    { key: 'lock.batteryLevel', kind: 'Number', label: 'Battery level', unit: 'percent', min: 0, max: 100, role: 'Diagnostic' },
    { key: 'lock.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
    { key: 'lock.doorState', kind: 'Enum', label: 'Door state', allowedTokens: ['open', 'closed', 'opening', 'closing', 'ajar'] },
    { key: 'lock.changedBy', kind: 'Text', label: 'Changed by' },
  ],
  Fan: [
    { key: 'fan.isOn', kind: 'Toggle', label: 'Is on' },
    { key: 'fan.fanMode', kind: 'Enum', label: 'Fan mode', allowedTokens: ['stopped', 'low', 'medium', 'high', 'auto'] },
    { key: 'fan.oscillating', kind: 'Toggle', label: 'Oscillating' },
    { key: 'fan.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
    { key: 'fan.percent', kind: 'Number', label: 'Percent', unit: 'percent', min: 0, max: 100, step: 1 },
    { key: 'fan.presetMode', kind: 'OpenEnum', label: 'Preset mode' },
    { key: 'fan.direction', kind: 'Enum', label: 'Direction', allowedTokens: ['forward', 'reverse'] },
  ],
  SmokeCoDetector: [
    { key: 'smokecodetector.smokeDetected', kind: 'Toggle', label: 'Smoke detected' },
    { key: 'smokecodetector.coDetected', kind: 'Toggle', label: 'Co detected' },
    { key: 'smokecodetector.coPpm', kind: 'Number', label: 'Co ppm', unit: 'ppm' },
    { key: 'smokecodetector.testMode', kind: 'Toggle', label: 'Test mode', role: 'Setting' },
    { key: 'smokecodetector.batteryLevel', kind: 'Number', label: 'Battery level', unit: 'percent', min: 0, max: 100, role: 'Diagnostic' },
    { key: 'smokecodetector.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
    { key: 'smokecodetector.endOfLife', kind: 'Toggle', label: 'End of life' },
    { key: 'smokecodetector.faultDetected', kind: 'Toggle', label: 'Fault detected' },
    { key: 'smokecodetector.muted', kind: 'Toggle', label: 'Muted' },
    { key: 'smokecodetector.sensitivity', kind: 'Enum', label: 'Sensitivity', allowedTokens: ['low', 'standard', 'high'], role: 'Setting' },
    { key: 'smokecodetector.alarmState', kind: 'Enum', label: 'Alarm state', allowedTokens: ['normal', 'warning', 'critical'] },
  ],
  GasDetector: [
    { key: 'gasdetector.gasDetected', kind: 'Toggle', label: 'Gas detected' },
    { key: 'gasdetector.gasConcentration', kind: 'Number', label: 'Gas concentration', unit: 'ppm' },
    { key: 'gasdetector.testMode', kind: 'Toggle', label: 'Test mode', role: 'Setting' },
    { key: 'gasdetector.batteryLevel', kind: 'Number', label: 'Battery level', unit: 'percent', min: 0, max: 100, role: 'Diagnostic' },
    { key: 'gasdetector.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
    { key: 'gasdetector.endOfLife', kind: 'Toggle', label: 'End of life' },
    { key: 'gasdetector.faultDetected', kind: 'Toggle', label: 'Fault detected' },
    { key: 'gasdetector.muted', kind: 'Toggle', label: 'Muted' },
    { key: 'gasdetector.sensitivity', kind: 'Enum', label: 'Sensitivity', allowedTokens: ['low', 'standard', 'high'], role: 'Setting' },
    { key: 'gasdetector.alarmState', kind: 'Enum', label: 'Alarm state', allowedTokens: ['normal', 'warning', 'critical'] },
  ],
  Valve: [
    { key: 'valve.isOpen', kind: 'Toggle', label: 'Is open' },
    { key: 'valve.state', kind: 'Enum', label: 'State', allowedTokens: ['opening', 'closing', 'stopped'], isCommand: true },
    { key: 'valve.position', kind: 'Number', label: 'Position', unit: 'percent', min: 0, max: 100 },
    { key: 'valve.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
  ],
  Coordinator: [
    { key: 'coordinator.firmwareVersion', kind: 'Text', label: 'Firmware version', role: 'Diagnostic' },
    { key: 'coordinator.networkChannel', kind: 'Text', label: 'Network channel', role: 'Diagnostic' },
    { key: 'coordinator.networkAddress', kind: 'Text', label: 'Network address', role: 'Diagnostic' },
    { key: 'coordinator.pairedDeviceCount', kind: 'Number', label: 'Paired device count', unit: 'count', min: 0, max: 2147483647, role: 'Diagnostic' },
  ],
  Siren: [
    { key: 'siren.isOn', kind: 'Toggle', label: 'Is on' },
    { key: 'siren.tone', kind: 'OpenEnum', label: 'Tone', role: 'Setting' },
    { key: 'siren.volume', kind: 'Number', label: 'Volume', unit: 'percent', min: 0, max: 100, role: 'Setting' },
    { key: 'siren.duration', kind: 'Number', label: 'Duration', unit: 'second', min: 0, max: 86400, role: 'Setting' },
    { key: 'siren.strobe', kind: 'Toggle', label: 'Strobe' },
  ],
  Humidifier: [
    { key: 'humidifier.isOn', kind: 'Toggle', label: 'Is on' },
    { key: 'humidifier.currentHumidity', kind: 'Number', label: 'Current humidity', unit: 'percent', min: 0, max: 100 },
    { key: 'humidifier.targetHumidity', kind: 'Number', label: 'Target humidity', unit: 'percent', min: 0, max: 100 },
    { key: 'humidifier.mode', kind: 'OpenEnum', label: 'Mode' },
    { key: 'humidifier.deviceClass', kind: 'Enum', label: 'Device class', allowedTokens: ['humidifier', 'dehumidifier'] },
    { key: 'humidifier.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
  ],
  WaterHeater: [
    { key: 'waterheater.isOn', kind: 'Toggle', label: 'Is on' },
    { key: 'waterheater.currentTemperature', kind: 'Number', label: 'Current temperature', unit: 'celsius' },
    { key: 'waterheater.targetTemperature', kind: 'Number', label: 'Target temperature', unit: 'celsius' },
    { key: 'waterheater.mode', kind: 'OpenEnum', label: 'Mode' },
    { key: 'waterheater.awayMode', kind: 'Toggle', label: 'Away mode' },
    { key: 'waterheater.boost', kind: 'Toggle', label: 'Boost' },
    { key: 'waterheater.boostDuration', kind: 'Number', label: 'Boost duration', unit: 'second', min: 1, max: 4294967295, role: 'Setting' },
  ],
  Vacuum: [
    { key: 'vacuum.activity', kind: 'Enum', label: 'Activity', allowedTokens: ['cleaning', 'docked', 'idle', 'paused', 'returning', 'error'] },
    { key: 'vacuum.command', kind: 'Enum', label: 'Command', allowedTokens: ['start', 'pause', 'stop', 'return_to_base', 'locate'], isCommand: true },
    { key: 'vacuum.fanSpeed', kind: 'OpenEnum', label: 'Fan speed' },
    { key: 'vacuum.batteryLevel', kind: 'Number', label: 'Battery level', unit: 'percent', min: 0, max: 100, role: 'Diagnostic' },
    { key: 'vacuum.selectedAreas', kind: 'TokenSet', label: 'Selected areas' },
    { key: 'vacuum.currentArea', kind: 'OpenEnum', label: 'Current area' },
  ],
  SceneController: [
    { key: 'scenecontroller.batteryLevel', kind: 'Number', label: 'Battery level', unit: 'percent', min: 0, max: 100, role: 'Diagnostic' },
    { key: 'scenecontroller.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
    { key: 'scenecontroller.channels', kind: 'Channel', label: 'Buttons' },
    { key: 'scenecontroller.lastUsedDial', kind: 'Number', label: 'Last used dial', unit: 'index', min: 1, max: 2147483647, step: 1 },
  ],
  MediaPlayer: [
    { key: 'mediaplayer.state', kind: 'Enum', label: 'State', allowedTokens: ['off', 'idle', 'playing', 'paused', 'buffering', 'standby', 'on'] },
    { key: 'mediaplayer.volume', kind: 'Number', label: 'Volume', unit: 'percent', min: 0, max: 100 },
    { key: 'mediaplayer.isMuted', kind: 'Toggle', label: 'Is muted' },
    { key: 'mediaplayer.source', kind: 'OpenEnum', label: 'Source' },
    { key: 'mediaplayer.soundMode', kind: 'OpenEnum', label: 'Sound mode' },
    { key: 'mediaplayer.mediaTitle', kind: 'Text', label: 'Media title' },
    { key: 'mediaplayer.mediaArtist', kind: 'Text', label: 'Media artist' },
    { key: 'mediaplayer.command', kind: 'Enum', label: 'Command', allowedTokens: ['play', 'pause', 'stop', 'next', 'previous'], isCommand: true },
    { key: 'mediaplayer.position', kind: 'Number', label: 'Position', unit: 'second' },
    { key: 'mediaplayer.duration', kind: 'Number', label: 'Duration', unit: 'second' },
    { key: 'mediaplayer.isOn', kind: 'Toggle', label: 'Is on' },
  ],
  AlarmControlPanel: [
    { key: 'alarmcontrolpanel.state', kind: 'Enum', label: 'State', allowedTokens: ['disarmed', 'armed_home', 'armed_away', 'armed_night', 'armed_vacation', 'armed_custom_bypass', 'pending', 'arming', 'disarming', 'triggered'] },
    { key: 'alarmcontrolpanel.batteryLow', kind: 'Toggle', label: 'Battery low', role: 'Diagnostic' },
  ],
  Camera: [
    { key: 'camera.streamState', kind: 'Enum', label: 'Stream state', allowedTokens: ['idle', 'streaming', 'unavailable'], role: 'Diagnostic' },
    { key: 'camera.motion', kind: 'Toggle', label: 'Motion' },
    { key: 'camera.motionDetection', kind: 'Toggle', label: 'Motion detection' },
    { key: 'camera.motionSensitivity', kind: 'Number', label: 'Motion sensitivity', unit: 'index', role: 'Setting' },
    { key: 'camera.privacyShutter', kind: 'Toggle', label: 'Privacy shutter' },
    { key: 'camera.livestreamPrivacy', kind: 'Toggle', label: 'Livestream privacy' },
    { key: 'camera.recordingPrivacy', kind: 'Toggle', label: 'Recording privacy' },
    { key: 'camera.recording', kind: 'Toggle', label: 'Recording' },
    { key: 'camera.snapshotRecording', kind: 'Toggle', label: 'Snapshot recording', role: 'Setting' },
    { key: 'camera.nightVision', kind: 'Enum', label: 'Night vision', allowedTokens: ['on', 'off', 'auto'], role: 'Setting' },
    { key: 'camera.nightVisionIllumination', kind: 'Enum', label: 'Night vision illumination', allowedTokens: ['on', 'off', 'auto'], role: 'Setting' },
    { key: 'camera.hdrMode', kind: 'Toggle', label: 'Hdr mode', role: 'Setting' },
    { key: 'camera.imageFlipHorizontal', kind: 'Toggle', label: 'Image flip horizontal', role: 'Setting' },
    { key: 'camera.imageFlipVertical', kind: 'Toggle', label: 'Image flip vertical', role: 'Setting' },
    { key: 'camera.imageRotation', kind: 'Number', label: 'Image rotation', unit: 'degree', min: 0, max: 359, role: 'Setting' },
    { key: 'camera.frameRate', kind: 'Number', label: 'Frame rate', unit: 'fps', role: 'Diagnostic' },
    { key: 'camera.pan', kind: 'Number', label: 'Pan', unit: 'degree' },
    { key: 'camera.tilt', kind: 'Number', label: 'Tilt', unit: 'degree' },
    { key: 'camera.zoom', kind: 'Number', label: 'Zoom', unit: 'percent', min: 0, max: 100 },
    { key: 'camera.ptzPreset', kind: 'OpenEnum', label: 'Ptz preset' },
    { key: 'camera.ptzMoving', kind: 'Toggle', label: 'Ptz moving', role: 'Diagnostic' },
    { key: 'camera.microphoneMuted', kind: 'Toggle', label: 'Microphone muted' },
    { key: 'camera.microphoneVolume', kind: 'Number', label: 'Microphone volume', unit: 'percent', min: 0, max: 100 },
    { key: 'camera.microphoneAgc', kind: 'Toggle', label: 'Microphone agc', role: 'Setting' },
    { key: 'camera.speakerMuted', kind: 'Toggle', label: 'Speaker muted' },
    { key: 'camera.speakerVolume', kind: 'Number', label: 'Speaker volume', unit: 'percent', min: 0, max: 100 },
    { key: 'camera.twoWayTalk', kind: 'Enum', label: 'Two way talk', allowedTokens: ['none', 'half_duplex', 'full_duplex'], role: 'Diagnostic' },
    { key: 'camera.statusLight', kind: 'Toggle', label: 'Status light', role: 'Setting' },
    { key: 'camera.statusLightBrightness', kind: 'Enum', label: 'Status light brightness', allowedTokens: ['auto', 'low', 'medium', 'high'], role: 'Setting' },
    { key: 'camera.chimeEnabled', kind: 'Toggle', label: 'Chime enabled', role: 'Setting' },
    { key: 'camera.chimeSound', kind: 'OpenEnum', label: 'Chime sound', role: 'Setting' },
    { key: 'camera.light', kind: 'Toggle', label: 'Light' },
    { key: 'camera.lightBrightness', kind: 'Number', label: 'Light brightness', unit: 'percent', min: 0, max: 100 },
  ],
  Chime: [
    { key: 'chime.command', kind: 'Enum', label: 'Command', allowedTokens: ['play'], isCommand: true },
    { key: 'chime.sound', kind: 'OpenEnum', label: 'Sound', role: 'Setting' },
    { key: 'chime.enabled', kind: 'Toggle', label: 'Enabled', role: 'Setting' },
  ],
  Appliance: [
    { key: 'appliance.deviceClass', kind: 'Enum', label: 'Device class', allowedTokens: ['microwave_oven', 'oven', 'cooktop', 'dishwasher', 'laundry_washer', 'laundry_dryer', 'refrigerator'] },
    { key: 'appliance.operationalState', kind: 'Enum', label: 'Operational state', allowedTokens: ['stopped', 'running', 'paused', 'error'] },
    { key: 'appliance.command', kind: 'Enum', label: 'Command', allowedTokens: ['start', 'pause', 'resume', 'stop'], isCommand: true },
    { key: 'appliance.mode', kind: 'OpenEnum', label: 'Mode' },
    { key: 'appliance.phase', kind: 'Text', label: 'Phase' },
    { key: 'appliance.remainingTime', kind: 'Number', label: 'Remaining time', unit: 'second', min: 0, max: 259200 },
    { key: 'appliance.error', kind: 'Text', label: 'Error' },
    { key: 'appliance.isOn', kind: 'Toggle', label: 'Is on' },
    { key: 'appliance.channels', kind: 'Channel', label: 'Channels' },
  ],
  AirPurifier: [
    { key: 'airpurifier.isOn', kind: 'Toggle', label: 'Is on' },
    { key: 'airpurifier.fanMode', kind: 'Enum', label: 'Fan mode', allowedTokens: ['stopped', 'low', 'medium', 'high', 'auto'] },
    { key: 'airpurifier.oscillating', kind: 'Toggle', label: 'Oscillating' },
    { key: 'airpurifier.percent', kind: 'Number', label: 'Percent', unit: 'percent', min: 0, max: 100, step: 1 },
    { key: 'airpurifier.presetMode', kind: 'OpenEnum', label: 'Preset mode' },
    { key: 'airpurifier.direction', kind: 'Enum', label: 'Direction', allowedTokens: ['forward', 'reverse'] },
    { key: 'airpurifier.temperature', kind: 'Number', label: 'Temperature', unit: 'celsius' },
    { key: 'airpurifier.humidity', kind: 'Number', label: 'Humidity', unit: 'percent', min: 0, max: 100 },
    { key: 'airpurifier.co2', kind: 'Number', label: 'Co2', unit: 'ppm' },
    { key: 'airpurifier.voc', kind: 'Number', label: 'Voc', unit: 'microgram_per_cubic_meter' },
    { key: 'airpurifier.pm1', kind: 'Number', label: 'Pm1', unit: 'microgram_per_cubic_meter' },
    { key: 'airpurifier.pm25', kind: 'Number', label: 'Pm25', unit: 'microgram_per_cubic_meter' },
    { key: 'airpurifier.pm10', kind: 'Number', label: 'Pm10', unit: 'microgram_per_cubic_meter' },
    { key: 'airpurifier.formaldehyde', kind: 'Number', label: 'Formaldehyde', unit: 'microgram_per_cubic_meter' },
    { key: 'airpurifier.airQualityIndex', kind: 'Number', label: 'Air quality index', unit: 'index' },
    { key: 'airpurifier.airQuality', kind: 'Enum', label: 'Air quality', allowedTokens: ['good', 'fair', 'moderate', 'poor', 'very_poor', 'extremely_poor'] },
    { key: 'airpurifier.hepaFilterLife', kind: 'Number', label: 'Hepa filter life', unit: 'percent', min: 0, max: 100 },
    { key: 'airpurifier.carbonFilterLife', kind: 'Number', label: 'Carbon filter life', unit: 'percent', min: 0, max: 100 },
    { key: 'airpurifier.hepaFilterChange', kind: 'Enum', label: 'Hepa filter change', allowedTokens: ['ok', 'warning', 'critical'] },
    { key: 'airpurifier.carbonFilterChange', kind: 'Enum', label: 'Carbon filter change', allowedTokens: ['ok', 'warning', 'critical'] },
    { key: 'airpurifier.command', kind: 'Enum', label: 'Command', allowedTokens: ['reset_hepa_filter', 'reset_carbon_filter'], isCommand: true },
  ],
  EvCharger: [
    { key: 'evcharger.state', kind: 'Enum', label: 'State', allowedTokens: ['not_plugged_in', 'plugged_in_no_demand', 'plugged_in_demand', 'plugged_in_charging', 'plugged_in_discharging', 'session_ending', 'fault'] },
    { key: 'evcharger.chargingEnabled', kind: 'Toggle', label: 'Charging enabled' },
    { key: 'evcharger.maximumChargeCurrent', kind: 'Number', label: 'Maximum charge current', unit: 'ampere', role: 'Setting' },
    { key: 'evcharger.circuitCapacity', kind: 'Number', label: 'Circuit capacity', unit: 'ampere', role: 'Diagnostic' },
    { key: 'evcharger.sessionEnergy', kind: 'Number', label: 'Session energy', unit: 'watt_hour' },
    { key: 'evcharger.sessionDuration', kind: 'Number', label: 'Session duration', unit: 'second' },
    { key: 'evcharger.power', kind: 'Number', label: 'Power', unit: 'watt' },
    { key: 'evcharger.energy', kind: 'Number', label: 'Energy', unit: 'watt_hour' },
    { key: 'evcharger.mode', kind: 'OpenEnum', label: 'Mode' },
    { key: 'evcharger.fault', kind: 'Text', label: 'Fault' },
    { key: 'evcharger.stateOfCharge', kind: 'Number', label: 'State of charge', unit: 'percent', min: 0, max: 100 },
  ],
} as const satisfies Record<string, readonly CanonicalCapabilityDescriptor[]>

export type CanonicalDeviceTypeKey = keyof typeof canonicalCapabilityCatalog

export const canonicalChannelMembers = {
  Switch: [
    { key: 'switch.channels[].isOn', kind: 'Toggle', label: 'Is on' },
  ],
  Outlet: [
    { key: 'outlet.channels[].isOn', kind: 'Toggle', label: 'Is on' },
    { key: 'outlet.channels[].brightness', kind: 'Number', label: 'Brightness', unit: 'percent', min: 0, max: 100 },
  ],
  Appliance: [
    { key: 'appliance.channels[].targetTemperature', kind: 'Number', label: 'Target temperature', unit: 'celsius' },
    { key: 'appliance.channels[].currentTemperature', kind: 'Number', label: 'Current temperature', unit: 'celsius', role: 'Reading' },
    { key: 'appliance.channels[].temperatureLevel', kind: 'OpenEnum', label: 'Temperature level' },
    { key: 'appliance.channels[].isOn', kind: 'Toggle', label: 'Is on' },
  ],
} as const satisfies Record<string, readonly CanonicalCapabilityDescriptor[]>
