import { describe, it, expect } from 'vitest'
import {
  SENSOR_TREATMENTS,
  getTreatment,
  genericNumberTreatment,
  genericToggleTreatment,
  formatLinkQualityPercent,
  metricImportance,
} from './sensorCapabilityTreatments'
import { describeCoverPosition } from './coverPresentation'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { formatCanonicalNumber } from './capabilityRendering'
import type { CapabilityModelEntry } from './capabilityRendering'

function numberEntry(key: string, value: number | null, unit?: string): CapabilityModelEntry {
  return {
    key,
    kind: CapabilityKind.Number,
    controllable: false,
    label: key,
    value: value !== null ? { kind: CapabilityKind.Number, number: value } : null,
    unit: unit ?? null,
  }
}

function toggleEntry(key: string, value: boolean | null): CapabilityModelEntry {
  return {
    key,
    kind: CapabilityKind.Toggle,
    controllable: false,
    label: key,
    value: value !== null ? { kind: CapabilityKind.Toggle, toggle: value } : null,
  }
}

describe('sensorCapabilityTreatments — co2 threshold tones', () => {
  const co2 = SENSOR_TREATMENTS['sensor.co2']!

  it.each([
    [500, 'success.main', 'ok'],
    [799, 'success.main', 'ok boundary'],
    [800, 'warning.main', 'moderate'],
    [1199, 'warning.main', 'moderate boundary'],
    [1200, 'warning.main', 'poor'],
    [1999, 'warning.main', 'poor boundary'],
    [2000, 'error.main', 'bad'],
    [2500, 'error.main', 'bad (spec example)'],
    [1500, 'warning.main', 'poor (spec example)'],
  ])('co2=%i → fg=%s (%s)', (ppm, expectedFg) => {
    const entry = numberEntry('sensor.co2', ppm, 'ppm')
    const tone = co2.tone!(entry)
    expect(tone.fg).toBe(expectedFg)
  })

  it('co2=null → text.disabled (no value)', () => {
    const entry = numberEntry('sensor.co2', null)
    const tone = co2.tone!(entry)
    expect(tone.fg).toBe('text.disabled')
  })
})

describe('sensorCapabilityTreatments — pm25 threshold tones', () => {
  const pm25 = SENSOR_TREATMENTS['sensor.pm25']!

  it.each([
    [5, 'success.main', 'ok (spec example)'],
    [11, 'success.main', 'ok boundary'],
    [12, 'warning.main', 'moderate start'],
    [20, 'warning.main', 'moderate (spec example)'],
    [34, 'warning.main', 'moderate boundary'],
    [35, 'warning.main', 'poor start'],
    [54, 'warning.main', 'poor boundary'],
    [55, 'error.main', 'bad start'],
    [60, 'error.main', 'bad (spec example)'],
  ])('pm25=%i → fg=%s (%s)', (value, expectedFg) => {
    const entry = numberEntry('sensor.pm25', value, 'ug/m3')
    const tone = pm25.tone!(entry)
    expect(tone.fg).toBe(expectedFg)
  })
})

describe('sensorCapabilityTreatments — airQualityIndex threshold tones', () => {
  const aqi = SENSOR_TREATMENTS['sensor.airQualityIndex']!

  it.each([
    [0, 'success.main', 'ok start'],
    [30, 'success.main', 'ok (spec example)'],
    [50, 'success.main', 'ok boundary'],
    [51, 'warning.main', 'moderate start'],
    [100, 'warning.main', 'moderate boundary'],
    [101, 'warning.main', 'poor start'],
    [120, 'warning.main', 'poor (spec example)'],
    [150, 'warning.main', 'poor boundary'],
    [151, 'error.main', 'bad start'],
    [200, 'error.main', 'bad'],
  ])('aqi=%i → fg=%s (%s)', (value, expectedFg) => {
    const entry = numberEntry('sensor.airQualityIndex', value)
    const tone = aqi.tone!(entry)
    expect(tone.fg).toBe(expectedFg)
  })
})

describe('sensorCapabilityTreatments — generic fallback for unknown keys', () => {
  it('an unknown Number key returns a treatment with a group (not dropped)', () => {
    const entry = numberEntry('sensor.future', 42, 'unit')
    const treatment = getTreatment(entry)
    expect(treatment).toBeDefined()
    expect(treatment.group).toBeDefined()
  })

  it('genericNumberTreatment formats value+unit for a number entry', () => {
    const entry = numberEntry('sensor.future', 42, 'lux')
    const result = genericNumberTreatment.format(entry)
    expect(result).not.toBeNull()
    expect(result).toContain('42')
  })

  it('genericNumberTreatment returns null for a null-value number entry', () => {
    const entry = numberEntry('sensor.future', null)
    const result = genericNumberTreatment.format(entry)
    expect(result).toBeNull()
  })

  it('an unknown Toggle key returns a generic toggle treatment', () => {
    const entry = toggleEntry('sensor.futureBool', true)
    const treatment = getTreatment(entry)
    expect(treatment).toBeDefined()
    expect(treatment.group).toBeDefined()
    const formatted = treatment.format(entry)
    expect(formatted).not.toBeNull()
  })

  it('genericToggleTreatment formats true → "On"', () => {
    const entry = toggleEntry('sensor.future', true)
    const result = genericToggleTreatment.format(entry)
    expect(result).toBe('On')
  })

  it('genericToggleTreatment formats false → "Off"', () => {
    const entry = toggleEntry('sensor.future', false)
    const result = genericToggleTreatment.format(entry)
    expect(result).toBe('Off')
  })

  it('getTreatment for unknown Number key uses device group (not undefined)', () => {
    const entry = numberEntry('sensor.future', 99)
    const treatment = getTreatment(entry)
    expect(treatment.group).toBe('device')
  })
})

describe('sensorCapabilityTreatments — spec examples spot-check', () => {
  it.each([
    ['sensor.co2', 500, 'success.main'],
    ['sensor.co2', 1500, 'warning.main'],
    ['sensor.co2', 2500, 'error.main'],
    ['sensor.pm25', 5, 'success.main'],
    ['sensor.pm25', 20, 'warning.main'],
    ['sensor.pm25', 60, 'error.main'],
    ['sensor.airQualityIndex', 30, 'success.main'],
    ['sensor.airQualityIndex', 120, 'warning.main'],
  ])('%s=%d gives the %s tone (spec example)', (key, reading, foreground) => {
    const entry = numberEntry(key, reading)
    const tone = SENSOR_TREATMENTS[key]!.tone!(entry)
    expect(tone.fg).toBe(foreground)
  })
})

describe('sensorCapabilityTreatments — MUI icon registry', () => {
  it.each([
    ['PM1, PM2.5 and PM10', ['sensor.pm1', 'sensor.pm25', 'sensor.pm10']],
    ['humidity and leak', ['sensor.humidity', 'sensor.leakDetected']],
    ['leak, rain and freeze', ['sensor.leakDetected', 'sensor.rainDetected', 'sensor.freezeDetected']],
    ['illuminance and uvIndex', ['sensor.illuminance', 'sensor.uvIndex']],
    ['power, energy, voltage and current', ['sensor.power', 'sensor.energy', 'sensor.voltage', 'sensor.current']],
    ['energy and energy price', ['sensor.energy', 'sensor.energyPrice']],
    ['occupancy and presence', ['sensor.occupancyDetected', 'sensor.presenceDetected']],
  ])('%s each use a distinct icon', (_name, keys) => {
    const icons = keys.map((k) => SENSOR_TREATMENTS[k]!.icon)
    expect(new Set(icons).size).toBe(keys.length)
  })
})

describe('sensorCapabilityTreatments — canonical number formatting', () => {
  it('energy scales Wh→kWh with grouping: 284500 Wh → "284.5 kWh"', () => {
    const entry = numberEntry('sensor.energy', 284500, 'watt_hour')
    expect(SENSOR_TREATMENTS['sensor.energy']!.format(entry)).toBe('284.5\u00a0kWh')
  })

  it('an energy price keeps three decimals per kilowatt-hour and names no currency: 0.27345 → "0.273 /kWh"', () => {
    const entry = numberEntry('sensor.energyPrice', 0.27345, 'currency_per_kilowatt_hour')
    expect(SENSOR_TREATMENTS['sensor.energyPrice']!.format(entry)).toBe('0.273\u00a0/kWh')
  })

  it('illuminance gets a space + thousands separator: 52859.2 lux → "52,859 lx"', () => {
    const entry = numberEntry('sensor.illuminance', 52859.2, 'lux')
    expect(SENSOR_TREATMENTS['sensor.illuminance']!.format(entry)).toBe('52,859\u00a0lx')
  })

  it('temperature falls back to °C with a space when the unit is omitted', () => {
    const entry = numberEntry('sensor.temperature', 21.5)
    expect(SENSOR_TREATMENTS['sensor.temperature']!.format(entry)).toBe('21.5\u00a0°C')
  })

  it('AQI (unit "index") renders the bare number with no unit symbol', () => {
    const entry = numberEntry('sensor.airQualityIndex', 23, 'index')
    expect(SENSOR_TREATMENTS['sensor.airQualityIndex']!.format(entry)).toBe('23')
  })
})

describe('sensorCapabilityTreatments — battery + signal helpers', () => {
  it.each([
    [0, '0\u00a0%'],
    [142, '56\u00a0%'],
    [255, '100\u00a0%'],
    [300, '100\u00a0%'],
    [-5, '0\u00a0%'],
  ])('formatLinkQualityPercent(%i) → %s', (lqi, expected) => {
    expect(formatLinkQualityPercent(lqi)).toBe(expected)
  })

  it('linkQuality treatment formats as a percentage, not the raw LQI integer', () => {
    const entry = numberEntry('sensor.linkQuality', 142, 'lqi')
    const out = SENSOR_TREATMENTS['sensor.linkQuality']!.format(entry)
    expect(out).toBe('56\u00a0%')
    expect(out).not.toContain('142')
  })
})

describe('one percent spelling, taken from the shared formatter', () => {
  const PERCENT_SPEAKERS: ReadonlyArray<{
    module: string
    producer: string
    samples: ReadonlyArray<{ magnitude: number; text: string }>
  }> = [
    {
      module: 'src/features/devices/controls/sensorCapabilityTreatments.ts',
      producer: 'formatLinkQualityPercent',
      samples: [
        { magnitude: 0, text: formatLinkQualityPercent(0) },
        { magnitude: 56, text: formatLinkQualityPercent(142) },
        { magnitude: 100, text: formatLinkQualityPercent(255) },
      ],
    },
    {
      module: 'src/features/devices/controls/coverPresentation.ts',
      producer: 'describeCoverPosition',
      samples: [0, 30, 42, 100].map((position) => ({
        magnitude: position,
        text: describeCoverPosition({ position, positionUnit: '%', deviceClass: null }) as string,
      })),
    },
  ]

  it.each(PERCENT_SPEAKERS)(
    '$producer states a percentage exactly the way the shared formatter does',
    ({ samples }) => {
      expect(samples.length, 'no samples — the assertions below would be vacuous').toBeGreaterThan(0)
      for (const { magnitude, text } of samples) {
        expect(text).toContain(formatCanonicalNumber(magnitude, 'percent'))
        expect(text, 'no value uses the no-space spelling').not.toMatch(/\d%/u)
      }
    },
  )

  it('the two assertions above are rejecting the no-space spellings', () => {
    for (const magnitude of [0, 56, 100]) {
      const noSpace = `${magnitude}%`
      expect(
        noSpace.includes(formatCanonicalNumber(magnitude, 'percent')),
        `"${noSpace}" does not satisfy the shared-spelling check`,
      ).toBe(false)
      expect(
        /\d%/u.test(noSpace),
        `the no-space sweep matches "${noSpace}"`,
      ).toBe(true)
    }
    expect(/\d%/u.test('56 %'), 'the no-space sweep matches the CONTRACTED spelling').toBe(false)
  })
})

describe('sensorCapabilityTreatments — the catalogue role decides the group', () => {
  it('groups a Diagnostic-role measurement with the device, not with the home readings it measures like', () => {
    expect(getTreatment(numberEntry('sensor.voltage', 2.5, 'volt')).group).toBe('device')
    expect(getTreatment(numberEntry('sensor.power', 40, 'watt')).group).toBe('power')
  })

  it('ranks a Diagnostic-role series after every home reading, a mains reading among them', () => {
    const order = ['sensor.voltage', 'outlet.power.voltage', 'sensor.gasDetected', 'sensor.temperature'].sort(
      (a, b) => metricImportance(a) - metricImportance(b),
    )

    expect(order.at(-1)).toBe('sensor.voltage')
    expect(order.indexOf('outlet.power.voltage')).toBeLessThan(order.indexOf('sensor.gasDetected'))
  })
})

describe('sensorCapabilityTreatments — air purifier readings and filters', () => {
  it.each([
    ['airpurifier.pm25', 'sensor.pm25', 20],
    ['airpurifier.co2', 'sensor.co2', 1500],
    ['airpurifier.airQualityIndex', 'sensor.airQualityIndex', 120],
    ['airpurifier.temperature', 'sensor.temperature', 21.5],
  ])('%s is read like %s', (purifierKey, sensorKey, reading) => {
    const purifier = SENSOR_TREATMENTS[purifierKey]!
    const sensor = SENSOR_TREATMENTS[sensorKey]!
    const unit = sensorKey === 'sensor.temperature' ? 'celsius' : undefined
    expect(purifier.format(numberEntry(purifierKey, reading, unit))).toBe(sensor.format(numberEntry(sensorKey, reading, unit)))
    expect(purifier.tone!(numberEntry(purifierKey, reading)).fg).toBe(sensor.tone!(numberEntry(sensorKey, reading)).fg)
  })

  it.each([
    [80, 'success.main'],
    [20, 'warning.main'],
    [5, 'error.main'],
  ])('a filter with %d%% life left gives the %s tone', (life, foreground) => {
    const entry = numberEntry('airpurifier.hepaFilterLife', life, 'percent')
    expect(SENSOR_TREATMENTS['airpurifier.hepaFilterLife']!.tone!(entry).fg).toBe(foreground)
  })
})
