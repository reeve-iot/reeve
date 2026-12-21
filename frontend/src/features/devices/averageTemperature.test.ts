import { describe, expect, it } from 'vitest'

import { CapabilityKind } from '../../contracts/capabilityAvailability'
import type { CanonicalCapabilitySource } from './controls/capabilityRendering'
import { hasTemperatureReading, temperatureReadings } from './averageTemperature'

function source(declared: string[], state: Record<string, number | null>): CanonicalCapabilitySource {
  return {
    availabilityDescriptor: {
      capabilities: declared.map((key) => ({ key, kind: CapabilityKind.Number, controllable: false, label: key })),
    },
    canonicalState: Object.fromEntries(
      Object.entries(state).map(([key, number]) => [key, { kind: CapabilityKind.Number, number }]),
    ),
  } as unknown as CanonicalCapabilitySource
}

describe('temperatureReadings', () => {
  it('reads measured temperatures, not targets or colour temperature', () => {
    const readings = temperatureReadings(
      source([], {
        'climate.currentTemperature': 21,
        'climate.targetTemperature': 23,
        'sensor.temperature': 19.5,
        'light.colorTemperature': 4000,
        'waterheater.currentTemperature': 55,
        'sensor.humidity': 40,
      }),
    )
    expect(readings).toEqual([
      { key: 'climate.currentTemperature', celsius: 21 },
      { key: 'sensor.temperature', celsius: 19.5 },
      { key: 'waterheater.currentTemperature', celsius: 55 },
    ])
  })

  it('skips a reading with no value yet', () => {
    expect(temperatureReadings(source([], { 'sensor.temperature': null }))).toEqual([])
  })
})

describe('hasTemperatureReading', () => {
  it('is true for every device a reading is counted from, declared or not', () => {
    const reportedOnly = source([], { 'sensor.temperature': 20 })
    expect(temperatureReadings(reportedOnly)).toHaveLength(1)
    expect(hasTemperatureReading(reportedOnly)).toBe(true)
  })

  it('is true for a declared reading that has not reported yet', () => {
    expect(hasTemperatureReading(source(['waterheater.currentTemperature'], {}))).toBe(true)
  })

  it('is false for a device with only a target or colour temperature', () => {
    expect(hasTemperatureReading(source(['climate.targetTemperature', 'light.colorTemperature'], {
      'climate.targetTemperature': 22,
      'light.colorTemperature': 3000,
    }))).toBe(false)
  })
})

describe('channel member temperatures', () => {
  it('never counts a channel member, so a freezer does not drag a room average down', () => {
    const device = source(['appliance.channels[2].currentTemperature'], {
      'appliance.channels[2].currentTemperature': -18.4,
      'appliance.channels[1].currentTemperature': 3.8,
      'sensor.temperature': 20,
    })

    expect(temperatureReadings(device)).toEqual([{ key: 'sensor.temperature', celsius: 20 }])
    expect(hasTemperatureReading(source(['appliance.channels[2].currentTemperature'], {}))).toBe(false)
  })
})
