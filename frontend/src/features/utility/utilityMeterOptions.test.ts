import { describe, expect, it } from 'vitest'
import { measurementKindSchema, utilityTypeSchema, type UtilityMeterResponse } from '../../contracts/generated/dashboards'
import {
  canonicalizeUnit,
  measurementKindDescription,
  measurementKindLabel,
  measurementKindOptions,
  measurementKindOptionsFor,
  meterTree,
  propertyMatchesUtilityType,
  unitConversionNote,
  unitOptionDescription,
  unitOptionsFor,
  unitWarningFor,
} from './utilityMeterOptions'

describe('measurement kind copy', () => {
  it('covers every measurement kind', () => {
    expect(measurementKindOptions.map((option) => option.value)).toEqual(
      expect.arrayContaining(measurementKindSchema.options),
    )
    expect(measurementKindOptions).toHaveLength(measurementKindSchema.options.length)
  })

  it('labels a kind without leaking the raw enum name', () => {
    expect(measurementKindLabel('CumulativeCounter')).not.toBe('CumulativeCounter')
    expect(measurementKindLabel('InstantaneousPower')).toMatch(/power/i)
  })

  it('explains what each kind does with the readings', () => {
    expect(measurementKindDescription('CumulativeCounter')).toMatch(/difference/i)
    expect(measurementKindDescription('DeltaUsage')).toMatch(/sum/i)
    expect(measurementKindDescription('InstantaneousPower')).toMatch(/watt/i)
  })
})

describe('unitOptionsFor', () => {
  it('offers energy units for electricity counters', () => {
    expect(unitOptionsFor('Electricity', 'CumulativeCounter')).toContain('kWh')
  })

  it('offers volume units for water, gas and sewage', () => {
    for (const type of ['Water', 'Gas', 'Sewage']) {
      expect(unitOptionsFor(type, 'CumulativeCounter')).toContain('m3')
    }
  })

  it('offers only watts for instantaneous power', () => {
    expect(unitOptionsFor('Electricity', 'InstantaneousPower')).toEqual(['W'])
  })

  it('offers one spelling per quantity, not every alias the backend accepts', () => {
    expect(unitOptionsFor('Electricity', 'CumulativeCounter')).toEqual(['Wh', 'kWh'])
    expect(unitOptionsFor('Water', 'CumulativeCounter')).toEqual(['m3', 'L'])
  })

  it('keeps a saved off-list unit in the list rather than making the field look broken', () => {
    const options = unitOptionsFor('Electricity', 'CumulativeCounter', 'watt_hour')
    expect(options).toContain('watt_hour')
    expect(options).toContain('Wh')
    expect(options).toContain('kWh')
  })

  it('does not duplicate a current unit that is already offered', () => {
    expect(unitOptionsFor('Electricity', 'CumulativeCounter', 'Wh')).toEqual(['Wh', 'kWh'])
    expect(unitOptionsFor('Electricity', 'CumulativeCounter', '')).toEqual(['Wh', 'kWh'])
  })

  it('does not add an unconvertible current unit to the list', () => {
    expect(unitOptionsFor('Electricity', 'CumulativeCounter', 'bananas')).toEqual([
      'Wh',
      'kWh',
    ])
  })

  it('describes every offered unit in terms of the hardware that reports it', () => {
    for (const type of utilityTypeSchema.options) {
      for (const kind of measurementKindSchema.options) {
        for (const unit of unitOptionsFor(type, kind)) {
          expect(unitOptionDescription(unit)).not.toBe('')
        }
      }
    }
    expect(unitOptionDescription('Wh')).toMatch(/watt-hours/i)
    expect(unitOptionDescription('kWh')).toMatch(/kilowatt-hours/i)
  })

  it('only offers units the backend can convert', () => {
    for (const type of utilityTypeSchema.options) {
      for (const option of measurementKindOptionsFor(type)) {
        for (const unit of unitOptionsFor(type, option.value)) {
          expect(unitWarningFor(unit, option.value, type), `${type} / ${option.value} / ${unit}`).toBeNull()
        }
      }
    }
  })
})

describe('unitWarningFor', () => {
  it('stays silent for the energy units NormalizeUnit understands on an energy utility', () => {
    for (const unit of ['kWh', 'kwh', 'Wh', 'watt_hour', 'kilowatt_hour']) {
      expect(unitWarningFor(unit, 'CumulativeCounter', 'Electricity')).toBeNull()
      expect(unitWarningFor(unit, 'CumulativeCounter', 'Heat')).toBeNull()
    }
  })

  it('stays silent for the volume units NormalizeUnit understands on a volume utility', () => {
    for (const unit of ['l', 'L', 'liter', 'litre', 'm3', 'cubic_meter']) {
      for (const type of ['Water', 'Gas', 'Sewage']) {
        expect(unitWarningFor(unit, 'CumulativeCounter', type)).toBeNull()
      }
    }
  })

  it('warns when a convertible unit measures the wrong quantity for the utility', () => {
    expect(unitWarningFor('watt_hour', 'CumulativeCounter', 'Water')).toMatch(
      /measures energy, not volume/i,
    )
    expect(unitWarningFor('kWh', 'DeltaUsage', 'Gas')).toMatch(/should read in m3 or L/i)
    expect(unitWarningFor('m3', 'CumulativeCounter', 'Electricity')).toMatch(
      /measures volume, not energy/i,
    )
  })

  it('warns that an unconvertible unit reports raw values', () => {
    expect(unitWarningFor('BTU', 'DeltaUsage', 'Electricity')).toMatch(/raw sensor values/i)
  })

  it('warns about the superscript spelling of cubic metres and names the one that works', () => {
    const warning = unitWarningFor('m³', 'CumulativeCounter', 'Water')
    expect(warning).not.toBeNull()
    expect(warning).toContain('m3')
  })

  it('warns that current power draw cannot measure a volume utility, whatever the unit', () => {
    for (const type of ['Water', 'Gas', 'Sewage']) {
      for (const unit of ['watt', 'W', 'm3', 'L']) {
        const warning = unitWarningFor(unit, 'InstantaneousPower', type)
        expect(warning, `${type} + ${unit}`).toMatch(/power draw/i)
        expect(warning, `${type} + ${unit}`).toMatch(/kWh/)
      }
    }
  })

  it('still accepts current power draw on the energy utilities', () => {
    for (const type of ['Electricity', 'Heat']) {
      expect(unitWarningFor('W', 'InstantaneousPower', type)).toBeNull()
      expect(unitWarningFor('watt', 'InstantaneousPower', type)).toBeNull()
    }
  })

  it('warns that a non-watt instantaneous meter reports zero', () => {
    expect(unitWarningFor('kWh', 'InstantaneousPower', 'Electricity')).toMatch(/report 0/i)
    expect(unitWarningFor('kW', 'InstantaneousPower', 'Electricity')).toMatch(/report 0/i)
    expect(unitWarningFor('W', 'InstantaneousPower', 'Electricity')).toBeNull()
    expect(unitWarningFor('watt', 'InstantaneousPower', 'Electricity')).toBeNull()
  })

  it('says nothing about an empty field — that is the required-field error to raise', () => {
    expect(unitWarningFor('', 'CumulativeCounter', 'Electricity')).toBeNull()
    expect(unitWarningFor('   ', 'CumulativeCounter', 'Electricity')).toBeNull()
  })
})

describe('unitWarningFor against the sensor’s own unit', () => {
  const kind = 'CumulativeCounter'
  const elec = 'Electricity'

  it('warns that reading a watt-hour sensor as kWh inflates usage 1000×', () => {
    const warning = unitWarningFor('kWh', kind, elec, 'watt_hour')
    expect(warning).toMatch(/1000/)
    expect(warning).toMatch(/too high/i)
    expect(warning).toContain('watt_hour')
  })

  it('warns in the other direction too', () => {
    expect(unitWarningFor('Wh', kind, elec, 'kilowatt_hour')).toMatch(/1000× too low/i)
  })

  it('stays silent when the unit agrees with the sensor, whatever the spelling', () => {
    for (const [chosen, reported] of [
      ['Wh', 'watt_hour'],
      ['watt_hour', 'Wh'],
      ['kWh', 'kilowatt_hour'],
    ]) {
      expect(unitWarningFor(chosen, kind, elec, reported)).toBeNull()
    }
    for (const [chosen, reported] of [
      ['m3', 'cubic_meter'],
      ['L', 'liter'],
      ['litre', 'L'],
    ]) {
      expect(unitWarningFor(chosen, kind, 'Water', reported)).toBeNull()
    }
  })

  it('stays silent for an instantaneous watt sensor whichever watt spelling is chosen', () => {
    expect(unitWarningFor('W', 'InstantaneousPower', elec, 'watt')).toBeNull()
    expect(unitWarningFor('watt', 'InstantaneousPower', elec, 'W')).toBeNull()
  })

  it('raises no scale warning when the sensor publishes no unit', () => {
    for (const reported of [null, undefined, '', '   ']) {
      expect(unitWarningFor('kWh', kind, elec, reported)).toBeNull()
    }
  })

  it('keeps reporting the more fundamental problem first', () => {
    expect(unitWarningFor('BTU', kind, elec, 'watt_hour')).toMatch(/raw sensor values/i)
    expect(unitWarningFor('m3', kind, elec, 'watt_hour')).toMatch(/measures volume, not energy/i)
    expect(unitWarningFor('kWh', 'InstantaneousPower', elec, 'watt')).toMatch(/report 0/i)
  })

  it('uses the right indefinite article for the utility type', () => {
    expect(unitWarningFor('m3', kind, 'Electricity')).toContain('An Electricity meter')
    expect(unitWarningFor('kWh', kind, 'Water')).toContain('A Water meter')
  })
})

describe('unitConversionNote', () => {
  it('reads back what a good unit converts to', () => {
    expect(unitConversionNote('watt_hour', 'CumulativeCounter', 'Electricity')).toMatch(
      /reported in kWh/i,
    )
    expect(unitConversionNote('L', 'CumulativeCounter', 'Water')).toMatch(/reported in m3/i)
    expect(unitConversionNote('W', 'InstantaneousPower', 'Electricity')).toMatch(
      /reported in kWh/i,
    )
  })

  it('does not restate a unit that is already the reported one', () => {
    expect(unitConversionNote('m3', 'CumulativeCounter', 'Water')).toBe(
      'Readings are already in m3.',
    )
    expect(unitConversionNote('kWh', 'CumulativeCounter', 'Electricity')).toBe(
      'Readings are already in kWh.',
    )
    expect(unitConversionNote('cubic_meter', 'CumulativeCounter', 'Water')).toMatch(
      /^Readings in cubic_meter; usage is reported in m3\.$/,
    )
  })

  it('says nothing when there is a warning to show instead', () => {
    expect(unitConversionNote('BTU', 'CumulativeCounter', 'Electricity')).toBeNull()
    expect(unitConversionNote('kWh', 'InstantaneousPower', 'Electricity')).toBeNull()
    expect(unitConversionNote('', 'CumulativeCounter', 'Electricity')).toBeNull()
  })
})

describe('measurementKindOptionsFor', () => {
  it('offers every kind for the energy utilities', () => {
    for (const type of ['Electricity', 'Heat']) {
      expect(measurementKindOptionsFor(type).map((o) => o.value)).toEqual(
        measurementKindOptions.map((o) => o.value),
      )
    }
  })

  it('withholds instantaneous power from the volume utilities', () => {
    for (const type of ['Water', 'Gas', 'Sewage']) {
      const values = measurementKindOptionsFor(type).map((o) => o.value)
      expect(values).not.toContain('InstantaneousPower')
      expect(values).toContain('CumulativeCounter')
      expect(values).toContain('DeltaUsage')
    }
  })

  it('keeps a saved off-list kind in the list rather than silently rewriting it', () => {
    const values = measurementKindOptionsFor('Water', 'InstantaneousPower').map(
      (o) => o.value,
    )
    expect(values).toContain('InstantaneousPower')
    expect(values).toContain('CumulativeCounter')
  })

  it('does not duplicate a current kind that is already offered', () => {
    expect(measurementKindOptionsFor('Water', 'CumulativeCounter').map((o) => o.value))
      .toEqual(['CumulativeCounter', 'DeltaUsage'])
  })

  it('never offers a kind whose only units would warn for that utility', () => {
    for (const type of utilityTypeSchema.options) {
      for (const option of measurementKindOptionsFor(type)) {
        const units = unitOptionsFor(type, option.value)
        expect(units.length).toBeGreaterThan(0)
        for (const unit of units) {
          expect(unitWarningFor(unit, option.value, type)).toBeNull()
        }
      }
    }
  })
})

describe('canonicalizeUnit', () => {
  it('folds a superscript cubic metre into the spelling the backend matches', () => {
    expect(canonicalizeUnit('m³')).toBe('m3')
    expect(unitWarningFor(canonicalizeUnit('m³'), 'CumulativeCounter', 'Water')).toBeNull()
  })

  it('folds every alias onto the spelling the picker actually offers', () => {
    expect(canonicalizeUnit('watt_hour')).toBe('Wh')
    expect(canonicalizeUnit('kilowatt_hour')).toBe('kWh')
    expect(canonicalizeUnit('cubic_meter')).toBe('m3')
    expect(canonicalizeUnit('liter')).toBe('L')
    expect(canonicalizeUnit('litre')).toBe('L')
    expect(canonicalizeUnit('watt')).toBe('W')
  })

  it('normalises the casing of a unit that is already canonical', () => {
    expect(canonicalizeUnit('kwh')).toBe('kWh')
    expect(canonicalizeUnit('WH')).toBe('Wh')
    expect(canonicalizeUnit('l')).toBe('L')
    expect(canonicalizeUnit('  kWh  ')).toBe('kWh')
  })

  it('keeps a unit it cannot improve, so nothing is silently rewritten', () => {
    expect(canonicalizeUnit('BTU')).toBe('BTU')
    expect(canonicalizeUnit('gal')).toBe('gal')
  })

  it('maps a missing unit to an empty string', () => {
    expect(canonicalizeUnit(null)).toBe('')
    expect(canonicalizeUnit(undefined)).toBe('')
  })

  it('lands every sensor unit on one of the offered options', () => {
    const sensorUnits = ['watt_hour', 'kilowatt_hour', 'Wh', 'kWh', 'watt', 'W', 'm3', 'm³', 'cubic_meter', 'liter', 'litre', 'L']
    for (const sensorUnit of sensorUnits) {
      const folded = canonicalizeUnit(sensorUnit)
      const offeredSomewhere = utilityTypeSchema.options.some((type) =>
        measurementKindSchema.options.some((kind) => unitOptionsFor(type, kind).includes(folded)),
      )
      expect(offeredSomewhere, `"${sensorUnit}" folded to "${folded}", which no picker offers`).toBe(true)
    }
  })
})

describe('propertyMatchesUtilityType', () => {
  const property = {
    deviceId: 'dev-1',
    deviceFriendlyName: 'Sensor',
    propertyName: 'energy',
    displayName: 'Energy',
    unit: 'kWh',
    roomId: null,
    roomName: null,
    matchingUtilityTypes: ['Electricity', 'Heat'],
    suggestedMeasurementKind: 'CumulativeCounter',
  }

  it('matches the types the backend classified it into', () => {
    expect(propertyMatchesUtilityType(property, 'Electricity')).toBe(true)
    expect(propertyMatchesUtilityType(property, 'Heat')).toBe(true)
    expect(propertyMatchesUtilityType(property, 'Water')).toBe(false)
  })

  it('never matches an unclassified property', () => {
    const unclassified = { ...property, matchingUtilityTypes: [] }
    for (const type of utilityTypeSchema.options) {
      expect(propertyMatchesUtilityType(unclassified, type)).toBe(false)
    }
  })
})

describe('meterTree', () => {
  const meter = (id: string, name: string, parentMeterId: string | null = null): UtilityMeterResponse => ({
    id,
    name,
    utilityType: 'Electricity',
    sourceDeviceId: '00000000-0000-4000-8000-0000000000ff',
    sourceProperty: 'sensor.energy',
    unit: 'kWh',
    measurementKind: 'CumulativeCounter',
    locationId: null,
    locationName: null,
    parentMeterId,
    includeInCalculations: true,
    description: null,
    createdAtUtc: '2026-11-01T00:00:00Z',
    updatedAtUtc: '2026-11-01T00:00:00Z',
    sourceDeviceAvailable: true,
    measuresWholeSupply: false,
  })

  it('lists each sub-meter under its parent, one level deeper', () => {
    const rows = meterTree([
      meter('c', 'Coffee plug', 'm'),
      meter('w', 'Water'),
      meter('m', 'Main'),
      meter('k', 'Kettle', 'c'),
    ])

    expect(rows.map((row) => [row.meter.name, row.depth, row.parentName])).toEqual([
      ['Water', 0, null],
      ['Main', 0, null],
      ['Coffee plug', 1, 'Main'],
      ['Kettle', 2, 'Coffee plug'],
    ])
  })

  it('keeps every meter when a parent is missing or the links loop', () => {
    const rows = meterTree([meter('a', 'A', 'b'), meter('b', 'B', 'a'), meter('o', 'Orphan', 'gone')])

    expect(rows.map((row) => row.meter.name).sort()).toEqual(['A', 'B', 'Orphan'])
  })
})
