import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import {
  countsTowardsAverageTemperature,
  temperatureReadings,
  THERMOSTAT_TEMPERATURE_KEY,
  type TemperatureReading,
} from '../devices/averageTemperature'
import type { HomeElectricityBasis, HomeElectricityCount } from '../../contracts/generated/dashboards'
import { summariseCurrentDraw } from '../energy/energyOverviewModel'
import { DeviceCategory, normalizeDeviceCategory, presentedCategory } from '../devices/deviceCategory'
import { isChannelGang } from './tileHeadline'

export interface HomeSummary {
  lights: { onCount: number; rooms: string[] } | null
  temperature: { celsius: number; fromThermostats: boolean } | null
  power: { watts: number; basis: HomeElectricityBasis } | null
  openings: { openNames: string[]; openRooms: (string | null)[] } | null
}

function toggleOf(device: TypedDeviceSummary, key: string): boolean | null {
  const value = device.canonicalState?.[key]
  return value?.kind === CapabilityKind.Toggle ? (value.toggle ?? null) : null
}

export function isLightOn(device: TypedDeviceSummary): boolean {
  if (normalizeDeviceCategory(device.deviceType) === DeviceCategory.Light) return toggleOf(device, 'light.isOn') === true
  return Object.keys(device.canonicalState ?? {}).some((key) => isChannelGang(key) && toggleOf(device, key) === true)
}

function average(values: number[]): number | null {
  return values.length === 0 ? null : values.reduce((sum, value) => sum + value, 0) / values.length
}

export function summariseHome(
  devices: readonly TypedDeviceSummary[],
  unavailableIds: ReadonlySet<string>,
  draw: HomeElectricityCount | null = null,
): HomeSummary {
  const live = devices.filter((device) => !unavailableIds.has(device.id))

  const liveLights = live.filter((device) => presentedCategory(device) === DeviceCategory.Light)
  const lightsOn = liveLights.filter(isLightOn)
  const rooms: string[] = []
  for (const light of lightsOn) {
    const room = light.roomName?.trim()
    if (room && !rooms.includes(room)) rooms.push(room)
  }

  const readings = live.filter(countsTowardsAverageTemperature).flatMap(temperatureReadings)
  const isThermostat = (reading: TemperatureReading) => reading.key === THERMOSTAT_TEMPERATURE_KEY
  const thermostat = average(readings.filter(isThermostat).map((reading) => reading.celsius))
  const otherReadings = average(readings.filter((reading) => !isThermostat(reading)).map((reading) => reading.celsius))
  const celsius = thermostat ?? otherReadings

  const watts = summariseCurrentDraw(live, new Set(), draw).totalWatts

  const contacts = live.filter((device) => toggleOf(device, 'sensor.contactOpen') !== null)
  const openContacts = contacts.filter((device) => toggleOf(device, 'sensor.contactOpen') === true)

  return {
    lights: liveLights.length === 0 ? null : { onCount: lightsOn.length, rooms },
    temperature: celsius === null ? null : { celsius, fromThermostats: thermostat !== null },
    power: watts === null || draw === null ? null : { watts, basis: draw.basis },
    openings:
      contacts.length === 0
        ? null
        : {
            openNames: openContacts.map((device) => device.friendlyName),
            openRooms: openContacts.map((device) => device.roomName?.trim() || null),
          },
  }
}
