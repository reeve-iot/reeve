import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../../../contracts/capabilityAvailability'
import { countsTowardsAverageTemperature, temperatureReadings } from '../../../devices/averageTemperature'
import { buildCapabilityModel, type CapabilityModelEntry } from '../../../devices/controls/capabilityRendering'
import { DeviceCategory, presentedCategory } from '../../../devices/deviceCategory'
import { isLightOn } from '../../../home/homeSummary'

export interface RoomStatus {
  temperature: { avg: number | null; min: number | null; max: number | null; count: number }
  humidity: { avg: number | null; count: number }
  presence: { hasCapability: boolean; occupied: boolean }
  safety: { hasCapability: boolean; alarm: boolean }
  lights: { on: number; total: number }
  health: { offline: number; stale: number; batteryLow: number; total: number }
}

const HUMIDITY_SUFFIXES = ['.humidity', '.currentHumidity']
const PRESENCE_SUFFIXES = ['.occupancyDetected', '.presenceDetected', '.motionDetected']
const SAFETY_SUFFIXES = ['.leakDetected', '.freezeDetected', '.gasDetected', '.smokeDetected', '.coDetected', '.tamperDetected']
const BATTERY_LOW_SUFFIX = '.batteryLow'

const endsWithAny = (key: string, suffixes: string[]) => suffixes.some((s) => key.endsWith(s))
const round1 = (n: number) => Math.round(n * 10) / 10

interface RoomTally {
  temps: number[]
  humidities: number[]
  hasPresence: boolean
  occupied: boolean
  hasSafety: boolean
  alarm: boolean
  lightsOn: number
  totalLights: number
  offline: number
  stale: number
  batteryLow: number
}

function tallyLight(tally: RoomTally, device: TypedDeviceSummary) {
  if (presentedCategory(device) === DeviceCategory.Light) {
    tally.totalLights += 1
    if (isLightOn(device)) tally.lightsOn += 1
  }
}

function tallyFreshness(tally: RoomTally, device: TypedDeviceSummary) {
  const fresh = device.freshness.trim().toLowerCase()
  if (fresh === 'stale') tally.stale += 1
  else if (fresh !== 'fresh') tally.offline += 1
}

function tallyToggleValue(tally: RoomTally, entry: CapabilityModelEntry, on: boolean) {
  if (endsWithAny(entry.key, PRESENCE_SUFFIXES)) {
    tally.hasPresence = true
    if (on) tally.occupied = true
  }
  if (endsWithAny(entry.key, SAFETY_SUFFIXES)) {
    tally.hasSafety = true
    if (on) tally.alarm = true
  }
  if (entry.key.endsWith(BATTERY_LOW_SUFFIX) && on) tally.batteryLow += 1
}

function tallyUnreadToggle(tally: RoomTally, entry: CapabilityModelEntry) {
  if (endsWithAny(entry.key, PRESENCE_SUFFIXES)) tally.hasPresence = true
  if (endsWithAny(entry.key, SAFETY_SUFFIXES)) tally.hasSafety = true
}

function tallyEntry(tally: RoomTally, entry: CapabilityModelEntry) {
  if (entry.value?.kind === CapabilityKind.Number && entry.value.number != null) {
    if (endsWithAny(entry.key, HUMIDITY_SUFFIXES)) tally.humidities.push(entry.value.number)
  }
  if (entry.value?.kind === CapabilityKind.Toggle) tallyToggleValue(tally, entry, entry.value.toggle === true)
  if (entry.value == null && entry.kind === CapabilityKind.Toggle) tallyUnreadToggle(tally, entry)
}

export function computeRoomStatus(devices: TypedDeviceSummary[]): RoomStatus {
  const tally: RoomTally = {
    temps: [],
    humidities: [],
    hasPresence: false,
    occupied: false,
    hasSafety: false,
    alarm: false,
    lightsOn: 0,
    totalLights: 0,
    offline: 0,
    stale: 0,
    batteryLow: 0,
  }

  for (const device of devices) {
    const model = buildCapabilityModel(device)
    if (countsTowardsAverageTemperature(device)) tally.temps.push(...temperatureReadings(device).map((reading) => reading.celsius))
    tallyLight(tally, device)
    tallyFreshness(tally, device)
    if (model) {
      for (const entry of model.values()) tallyEntry(tally, entry)
    }
  }

  const { temps, humidities, hasPresence, occupied, hasSafety, alarm, lightsOn, totalLights, offline, stale, batteryLow } = tally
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
    presence: { hasCapability: hasPresence, occupied },
    safety: { hasCapability: hasSafety, alarm },
    lights: { on: lightsOn, total: totalLights },
    health: { offline, stale, batteryLow, total: devices.length },
  }
}
