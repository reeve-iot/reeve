import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../../../contracts/capabilityAvailability'
import { countsTowardsAverageTemperature, temperatureReadings } from '../../../devices/averageTemperature'
import { isDeviceUnavailable } from '../../../devices/basic/basicAvailability'
import { buildCapabilityModel, toggleValue, type CapabilityModelEntry } from '../../../devices/controls/capabilityRendering'
import { detectionOf, isAlarmStateKey, isCriticalAlarmState } from '../../../devices/detection'
import { DeviceCategory, normalizeDeviceCategory, presentedCategory } from '../../../devices/deviceCategory'
import { isLightOn } from '../../../home/homeSummary'

export interface RoomStatus {
  temperature: { avg: number | null; min: number | null; max: number | null; count: number }
  humidity: { avg: number | null; count: number }
  presence: { hasCapability: boolean; occupied: boolean; unavailable: number }
  safety: { hasCapability: boolean; alarm: boolean; unavailable: number }
  lights: { on: number; total: number }
  health: { unavailable: number; batteryLow: number; total: number }
}

const HUMIDITY_SUFFIXES = ['.humidity', '.currentHumidity']
const PRESENCE_SUFFIXES = ['.occupancyDetected', '.presenceDetected', '.motionDetected']
const HAZARD_SUFFIXES = ['.leakDetected', '.freezeDetected', '.gasDetected', '.smokeDetected', '.coDetected']
const TAMPER_SUFFIX = '.tamperDetected'
const BATTERY_LOW_SUFFIX = '.batteryLow'

const endsWithAny = (key: string, suffixes: string[]) => suffixes.some((s) => key.endsWith(s))
const round1 = (n: number) => Math.round(n * 10) / 10

export type DeclaredCapabilityKeys = ReadonlyMap<string, readonly string[]>

const NONE_DECLARED: DeclaredCapabilityKeys = new Map()

export function isUndescribedSensor(device: TypedDeviceSummary): boolean {
  return device.availabilityDescriptor == null && normalizeDeviceCategory(device.deviceType) === DeviceCategory.Sensor
}

function isUndescribedDetector(device: TypedDeviceSummary): boolean {
  if (device.retiredAtUtc != null) return false
  const category = normalizeDeviceCategory(device.deviceType)
  return device.availabilityDescriptor == null && (category === DeviceCategory.SmokeCoDetector || category === DeviceCategory.GasDetector)
}

interface ToggleReading {
  key: string
  value: boolean | null
}

interface RoomTally {
  temps: number[]
  humidities: number[]
  hasPresence: boolean
  occupied: boolean
  presenceUnavailable: number
  hasSafety: boolean
  alarm: boolean
  safetyUnavailable: number
  unidentifiedSensors: number
  lightsOn: number
  totalLights: number
  unavailable: number
  batteryLow: number
}

function tallyLight(tally: RoomTally, device: TypedDeviceSummary) {
  if (presentedCategory(device) === DeviceCategory.Light) {
    tally.totalLights += 1
    if (isLightOn(device)) tally.lightsOn += 1
  }
}

function toggleReadings(device: TypedDeviceSummary, entries: CapabilityModelEntry[], declaredKeys: DeclaredCapabilityKeys): ToggleReading[] {
  if (device.availabilityDescriptor == null) return (declaredKeys.get(device.id) ?? []).map((key) => ({ key, value: null }))
  return entries.filter((entry) => entry.kind === CapabilityKind.Toggle).map((entry) => ({ key: entry.key, value: toggleValue(entry) }))
}

function valuesOf(toggles: ToggleReading[], suffixes: string[]): (boolean | null)[] {
  return toggles.filter((toggle) => endsWithAny(toggle.key, suffixes)).map((toggle) => toggle.value)
}

function tallyPresence(tally: RoomTally, readings: (boolean | null)[], unavailable: boolean) {
  if (readings.length === 0) return
  tally.hasPresence = true
  const detection = unavailable ? 'unknown' : detectionOf(readings, false)
  if (detection === 'detected') tally.occupied = true
  if (detection === 'unknown') tally.presenceUnavailable += 1
}

function hasCriticalAlarmState(entries: CapabilityModelEntry[]): boolean {
  return entries.some(
    (entry) => isAlarmStateKey(entry.key) && entry.value?.kind === CapabilityKind.Enum && isCriticalAlarmState(entry.value.text),
  )
}

function tallySafety(tally: RoomTally, device: TypedDeviceSummary, toggles: ToggleReading[], critical: boolean, unavailable: boolean) {
  const hazards = valuesOf(toggles, HAZARD_SUFFIXES)
  const tampers = valuesOf(toggles, [TAMPER_SUFFIX])
  if (hazards.length === 0 && tampers.length === 0 && !critical && !isUndescribedDetector(device)) return
  tally.hasSafety = true
  if (critical || tampers.includes(true) || hazards.includes(true)) tally.alarm = true
  if (detectionOf(hazards.length > 0 ? hazards : tampers, unavailable) === 'unknown') tally.safetyUnavailable += 1
}

function tallyClimate(tally: RoomTally, device: TypedDeviceSummary, entries: CapabilityModelEntry[]) {
  if (countsTowardsAverageTemperature(device)) tally.temps.push(...temperatureReadings(device).map((reading) => reading.celsius))
  for (const { key, value } of entries) {
    if (value?.kind === CapabilityKind.Number && value.number != null && endsWithAny(key, HUMIDITY_SUFFIXES)) tally.humidities.push(value.number)
  }
}

export function computeRoomStatus(devices: TypedDeviceSummary[], declaredKeys: DeclaredCapabilityKeys = NONE_DECLARED): RoomStatus {
  const tally: RoomTally = {
    temps: [],
    humidities: [],
    hasPresence: false,
    occupied: false,
    presenceUnavailable: 0,
    hasSafety: false,
    alarm: false,
    safetyUnavailable: 0,
    unidentifiedSensors: 0,
    lightsOn: 0,
    totalLights: 0,
    unavailable: 0,
    batteryLow: 0,
  }

  for (const device of devices) {
    const unavailable = isDeviceUnavailable(device)
    const entries = [...(buildCapabilityModel(device)?.values() ?? [])]
    if (unavailable) tally.unavailable += 1
    else tallyClimate(tally, device, entries)
    tallyLight(tally, device)
    const toggles = toggleReadings(device, entries, declaredKeys)
    if (isUndescribedSensor(device) && !declaredKeys.has(device.id)) tally.unidentifiedSensors += 1
    tallyPresence(tally, valuesOf(toggles, PRESENCE_SUFFIXES), unavailable)
    tallySafety(tally, device, toggles, hasCriticalAlarmState(entries), unavailable)
    tally.batteryLow += valuesOf(toggles, [BATTERY_LOW_SUFFIX]).filter((low) => low === true).length
  }

  const { temps, humidities, unidentifiedSensors } = tally
  const tempAvg = temps.length ? round1(temps.reduce((a, b) => a + b, 0) / temps.length) : null
  const humAvg = humidities.length ? round1(humidities.reduce((a, b) => a + b, 0) / humidities.length) : null

  return {
    temperature: {
      avg: tempAvg,
      min: temps.length ? Math.min(...temps) : null,
      max: temps.length ? Math.max(...temps) : null,
      count: temps.length,
    },
    humidity: { avg: humAvg, count: humidities.length },
    presence: { hasCapability: tally.hasPresence, occupied: tally.occupied, unavailable: tally.hasPresence ? tally.presenceUnavailable + unidentifiedSensors : 0 },
    safety: { hasCapability: tally.hasSafety, alarm: tally.alarm, unavailable: tally.hasSafety ? tally.safetyUnavailable + unidentifiedSensors : 0 },
    lights: { on: tally.lightsOn, total: tally.totalLights },
    health: { unavailable: tally.unavailable, batteryLow: tally.batteryLow, total: devices.length },
  }
}
