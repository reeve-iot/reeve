import { CapabilityKind } from '../../contracts/capabilityAvailability'
import type { CanonicalCapabilitySource } from './controls/capabilityRendering'

const TEMPERATURE_READING_SUFFIXES = ['.temperature', '.currentTemperature']

const CHANNEL_MEMBER_KEY = /\.channels\[\d+\]\./

export const THERMOSTAT_TEMPERATURE_KEY = 'climate.currentTemperature'

export interface TemperatureReading {
  key: string
  celsius: number
}

export function isTemperatureReadingKey(key: string): boolean {
  return !CHANNEL_MEMBER_KEY.test(key) && TEMPERATURE_READING_SUFFIXES.some((suffix) => key.endsWith(suffix))
}

export function temperatureReadings(device: CanonicalCapabilitySource): TemperatureReading[] {
  return Object.entries(device.canonicalState ?? {}).flatMap(([key, value]) => {
    const celsius = value?.kind === CapabilityKind.Number ? value.number : null
    return isTemperatureReadingKey(key) && typeof celsius === 'number' && Number.isFinite(celsius) ? [{ key, celsius }] : []
  })
}

export function hasTemperatureReading(device: CanonicalCapabilitySource): boolean {
  return (
    temperatureReadings(device).length > 0 ||
    (device.availabilityDescriptor?.capabilities ?? []).some(
      (capability) => capability.kind === CapabilityKind.Number && isTemperatureReadingKey(capability.key),
    )
  )
}

export function countsTowardsAverageTemperature(device: { excludeFromAverageTemperature?: boolean }): boolean {
  return device.excludeFromAverageTemperature !== true
}
