import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../../../contracts/capabilityAvailability'
import { countsTowardsAverageTemperature, temperatureReadings } from '../../../devices/averageTemperature'
import { isDeviceUnavailable } from '../../../devices/basic/basicAvailability'
import { buildCapabilityModel, toggleValue, type CapabilityModelEntry } from '../../../devices/controls/capabilityRendering'
import { detectionOf } from '../../../devices/detection'
import { DeviceCategory, presentedCategory } from '../../../devices/deviceCategory'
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

interface RoomTally {
  temps: number[]
  humidities: number[]
  hasPresence: boolean
  occupied: boolean
  presenceUnavailable: number
  hasSafety: boolean
  alarm: boolean
  safetyUnavailable: number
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

function togglesEndingWith(entries: CapabilityModelEntry[], suffixes: string[]): (boolean | null)[] {
  return entries
    .filter((entry) => entry.kind === CapabilityKind.Toggle && endsWithAny(entry.key, suffixes))
    .map((entry) => toggleValue(entry))
}

function tallyPresence(tally: RoomTally, entries: CapabilityModelEntry[], unavailable: boolean) {
  const readings = togglesEndingWith(entries, PRESENCE_SUFFIXES)
  if (readings.length === 0) return
  tally.hasPresence = true
  const detection = unavailable ? 'unknown' : detectionOf(readings, false)
  if (detection === 'detected') tally.occupied = true
  if (detection === 'unknown') tally.presenceUnavailable += 1
}

function tallySafety(tally: RoomTally, entries: CapabilityModelEntry[], unavailable: boolean) {
  const hazards = togglesEndingWith(entries, HAZARD_SUFFIXES)
  const tampers = togglesEndingWith(entries, [TAMPER_SUFFIX])
  if (hazards.length === 0 && tampers.length === 0) return
  tally.hasSafety = true
  if (tampers.includes(true) || hazards.includes(true)) tally.alarm = true
  if (detectionOf(hazards.length > 0 ? hazards : tampers, unavailable) === 'unknown') tally.safetyUnavailable += 1
}

function tallyClimate(tally: RoomTally, device: TypedDeviceSummary, entries: CapabilityModelEntry[]) {
  if (countsTowardsAverageTemperature(device)) tally.temps.push(...temperatureReadings(device).map((reading) => reading.celsius))
  for (const { key, value } of entries) {
    if (value?.kind === CapabilityKind.Number && value.number != null && endsWithAny(key, HUMIDITY_SUFFIXES)) tally.humidities.push(value.number)
  }
}

export function computeRoomStatus(devices: TypedDeviceSummary[]): RoomStatus {
  const tally: RoomTally = {
    temps: [],
    humidities: [],
    hasPresence: false,
    occupied: false,
    presenceUnavailable: 0,
    hasSafety: false,
    alarm: false,
    safetyUnavailable: 0,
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
    tallyPresence(tally, entries, unavailable)
    tallySafety(tally, entries, unavailable)
    tally.batteryLow += togglesEndingWith(entries, [BATTERY_LOW_SUFFIX]).filter((low) => low === true).length
  }

  const { temps, humidities } = tally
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
    presence: { hasCapability: tally.hasPresence, occupied: tally.occupied, unavailable: tally.presenceUnavailable },
    safety: { hasCapability: tally.hasSafety, alarm: tally.alarm, unavailable: tally.safetyUnavailable },
    lights: { on: tally.lightsOn, total: tally.totalLights },
    health: { unavailable: tally.unavailable, batteryLow: tally.batteryLow, total: devices.length },
  }
}
