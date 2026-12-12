import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../../../contracts/capabilityAvailability'
import { countsTowardsAverageTemperature, temperatureReadings } from '../../../devices/averageTemperature'
import { buildCapabilityModel } from '../../../devices/controls/capabilityRendering'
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

export function computeRoomStatus(devices: TypedDeviceSummary[]): RoomStatus {
  const temps: number[] = []
  const humidities: number[] = []
  let hasPresence = false
  let occupied = false
  let hasSafety = false
  let alarm = false
  let lightsOn = 0
  let totalLights = 0
  let offline = 0
  let stale = 0
  let batteryLow = 0

  for (const device of devices) {
    const model = buildCapabilityModel(device)
    if (countsTowardsAverageTemperature(device)) temps.push(...temperatureReadings(device).map((reading) => reading.celsius))

    if (presentedCategory(device) === DeviceCategory.Light) {
      totalLights += 1
      if (isLightOn(device)) lightsOn += 1
    }

    const fresh = device.freshness.trim().toLowerCase()
    if (fresh === 'stale') stale += 1
    else if (fresh !== 'fresh') offline += 1

    if (model) {
      for (const entry of model.values()) {
        if (entry.value?.kind === CapabilityKind.Number && entry.value.number != null) {
          if (endsWithAny(entry.key, HUMIDITY_SUFFIXES)) humidities.push(entry.value.number)
        }
        if (entry.value?.kind === CapabilityKind.Toggle) {
          if (endsWithAny(entry.key, PRESENCE_SUFFIXES)) {
            hasPresence = true
            if (entry.value.toggle === true) occupied = true
          }
          if (endsWithAny(entry.key, SAFETY_SUFFIXES)) {
            hasSafety = true
            if (entry.value.toggle === true) alarm = true
          }
          if (entry.key.endsWith(BATTERY_LOW_SUFFIX) && entry.value.toggle === true) batteryLow += 1
        }
        if (entry.value == null && entry.kind === CapabilityKind.Toggle) {
          if (endsWithAny(entry.key, PRESENCE_SUFFIXES)) hasPresence = true
          if (endsWithAny(entry.key, SAFETY_SUFFIXES)) hasSafety = true
        }
      }
    }
  }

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
