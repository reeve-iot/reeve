import type {
  MeasurementKind,
  UtilityType,
  AvailableMeterPropertyResponse,
  UtilityMeterResponse,
} from '../../contracts/generated/dashboards'

export interface MeterTreeRow {
  meter: UtilityMeterResponse
  depth: number
  parentName: string | null
}

export function meterTree(meters: readonly UtilityMeterResponse[]): MeterTreeRow[] {
  const byId = new Map(meters.map((meter) => [meter.id, meter]))
  const children = new Map<string, UtilityMeterResponse[]>()
  const roots: UtilityMeterResponse[] = []
  for (const meter of meters) {
    const parent = meter.parentMeterId !== null && meter.parentMeterId !== meter.id ? byId.get(meter.parentMeterId) : undefined
    if (parent) children.set(parent.id, [...(children.get(parent.id) ?? []), meter])
    else roots.push(meter)
  }
  const rows: MeterTreeRow[] = []
  const placed = new Set<string>()
  const place = (meter: UtilityMeterResponse, depth: number, parentName: string | null) => {
    if (placed.has(meter.id)) return
    placed.add(meter.id)
    rows.push({ meter, depth, parentName })
    for (const child of children.get(meter.id) ?? []) place(child, depth + 1, meter.name)
  }
  for (const root of roots) place(root, 0, null)
  for (const meter of meters) place(meter, 0, null)
  return rows
}

export interface MeasurementKindInfo {
  value: MeasurementKind
  label: string
  description: string
}

export const measurementKindOptions: MeasurementKindInfo[] = [
  {
    value: 'CumulativeCounter',
    label: 'Total counter',
    description:
      'The sensor reports a lifetime total that only grows, like a physical meter dial (12 345 kWh). Usage is the difference between the first and last reading in the period. A counter that rolls over or resets is detected and its drop ignored.',
  },
  {
    value: 'DeltaUsage',
    label: 'Usage per report',
    description:
      'Each reading already is the usage since the previous one (0.02 kWh in the last minute). Usage is the sum of all readings in the period. Pick this only if the sensor resets to zero between reports.',
  },
  {
    value: 'InstantaneousPower',
    label: 'Current power draw',
    description:
      'The sensor reports how much is being drawn right now, in watts. Usage is found by integrating power over time: each reading counts until the next one, so a sensor that reports only changes is measured correctly. The last reading counts until now while the device is online and still reports power. While it is offline, usage stops at its last report, and the silence is counted at that reading if it is back within two days. Requires a unit of watts.',
  },
]

const measurementKindByValue = new Map(measurementKindOptions.map((option) => [option.value, option]))

export function measurementKindOptionsFor(
  utilityType: UtilityType,
  currentKind?: MeasurementKind | null,
): MeasurementKindInfo[] {
  if (!VOLUME_UTILITY_TYPES.has(utilityType)) return measurementKindOptions

  const offered = measurementKindOptions.filter((option) => option.value !== 'InstantaneousPower')
  const carried = measurementKindOptions.find(
    (option) => option.value === currentKind && !offered.includes(option),
  )
  return carried ? [...offered, carried] : offered
}

export function measurementKindOfferedFor(kind: MeasurementKind, utilityType: UtilityType): boolean {
  return measurementKindOptionsFor(utilityType).some((option) => option.value === kind)
}

export function measurementKindLabel(kind: MeasurementKind): string {
  return measurementKindByValue.get(kind)?.label ?? kind
}

export function measurementKindDescription(kind: MeasurementKind): string {
  return measurementKindByValue.get(kind)?.description ?? ''
}

const ENERGY_UNITS = ['Wh', 'kWh']
const VOLUME_UNITS = ['m3', 'L']
const POWER_UNITS = ['W']

const VOLUME_UTILITY_TYPES: ReadonlySet<UtilityType> = new Set(['Water', 'Gas', 'Sewage'])

export function unitOptionsFor(
  utilityType: UtilityType,
  measurementKind: MeasurementKind,
  currentUnit?: string | null,
): string[] {
  const offered =
    measurementKind === 'InstantaneousPower'
      ? POWER_UNITS
      : VOLUME_UTILITY_TYPES.has(utilityType)
        ? VOLUME_UNITS
        : ENERGY_UNITS

  const current = (currentUnit ?? '').trim()
  if (current.length === 0 || offered.includes(current)) return offered
  if (!NORMALIZABLE_UNITS.has(current.toLowerCase()) && !NORMALIZABLE_POWER_UNITS.has(current.toLowerCase())) {
    return offered
  }

  return [...offered, current]
}

const UNIT_DESCRIPTIONS: Record<string, string> = {
  Wh: 'Watt-hours — what smart plugs and outlets normally report.',
  kWh: 'Kilowatt-hours — what a household electricity meter reads.',
  m3: 'Cubic metres — what a household water or gas meter reads.',
  L: 'Litres — what most flow sensors report.',
  W: 'Watts — an instantaneous reading, integrated over time into kWh.',
}

export function unitOptionDescription(unit: string): string {
  return UNIT_DESCRIPTIONS[unit] ?? ''
}

const NORMALIZABLE_UNITS = new Set([
  'wh',
  'watt_hour',
  'kwh',
  'kilowatt_hour',
  'l',
  'liter',
  'litre',
  'm3',
  'cubic_meter',
])

const NORMALIZABLE_POWER_UNITS = new Set(['w', 'watt'])

const CANONICAL_SPELLING: Record<string, string> = {
  wh: 'Wh',
  watt_hour: 'Wh',
  kwh: 'kWh',
  kilowatt_hour: 'kWh',
  m3: 'm3',
  cubic_meter: 'm3',
  l: 'L',
  liter: 'L',
  litre: 'L',
  w: 'W',
  watt: 'W',
}

export function canonicalizeUnit(unit: string | null | undefined): string {
  const trimmed = (unit ?? '').trim()
  if (trimmed.length === 0) return ''

  const folded = trimmed.replaceAll('³', '3')
  return CANONICAL_SPELLING[folded.toLowerCase()] ?? trimmed
}

const NORMALIZABLE_ENERGY_UNITS = new Set(['wh', 'watt_hour', 'kwh', 'kilowatt_hour'])
const NORMALIZABLE_VOLUME_UNITS = new Set(['l', 'liter', 'litre', 'm3', 'cubic_meter'])

const UNIT_SCALE: Record<string, number> = {
  wh: 1,
  watt_hour: 1,
  kwh: 1000,
  kilowatt_hour: 1000,
  l: 1,
  liter: 1,
  litre: 1,
  m3: 1000,
  cubic_meter: 1000,
  w: 1,
  watt: 1,
}

function normalizedUnitOf(unit: string): 'kWh' | 'm3' | null {
  const folded = unit.trim().toLowerCase()
  if (NORMALIZABLE_ENERGY_UNITS.has(folded) || NORMALIZABLE_POWER_UNITS.has(folded)) return 'kWh'
  if (NORMALIZABLE_VOLUME_UNITS.has(folded)) return 'm3'
  return null
}

function scaleMismatchWarning(unit: string, sensorUnit: string): string | null {
  const chosen = UNIT_SCALE[unit.trim().toLowerCase()]
  const reported = UNIT_SCALE[sensorUnit.trim().toLowerCase()]
  if (chosen === undefined || reported === undefined) return null
  if (normalizedUnitOf(unit) !== normalizedUnitOf(sensorUnit)) return null
  if (chosen === reported) return null

  const factor = chosen / reported
  const direction = factor > 1 ? 'too high' : 'too low'
  const magnitude = factor > 1 ? factor : 1 / factor
  return `The sensor reports "${sensorUnit}". Reading it as "${unit}" makes usage ${magnitude}× ${direction}.`
}

function articleFor(word: string): string {
  return /^[aeiou]/i.test(word) ? 'An' : 'A'
}

function powerKindWarning(unit: string, normalized: string, expectsVolume: boolean, utilityType: UtilityType): string | null {
  if (expectsVolume) {
    return `Current power draw is integrated into kWh, which cannot measure ${utilityType.toLowerCase()}. Use a total counter or usage-per-report meter reading in ${VOLUME_UNITS.join(' or ')}.`
  }

  return NORMALIZABLE_POWER_UNITS.has(normalized)
    ? null
    : `Current power draw is only integrated from watts. With "${unit}" this meter will report 0.`
}

function unexpectedUnitWarning(unit: string, normalized: string, expectsVolume: boolean, utilityType: UtilityType): string {
  if (NORMALIZABLE_UNITS.has(normalized)) {
    const suggestion = (expectsVolume ? VOLUME_UNITS : ENERGY_UNITS).join(' or ')
    return `"${unit}" measures ${expectsVolume ? 'energy' : 'volume'}, not ${expectsVolume ? 'volume' : 'energy'}. ${articleFor(utilityType)} ${utilityType} meter should read in ${suggestion}.`
  }

  const folded = canonicalizeUnit(unit)
  const hint =
    folded !== unit.trim() && NORMALIZABLE_UNITS.has(folded.toLowerCase())
      ? ` Write it as "${folded}" instead.`
      : ''
  return `Reeve cannot convert "${unit}", so usage is reported as raw sensor values and cannot be combined with other meters.${hint}`
}

export function unitWarningFor(
  unit: string,
  measurementKind: MeasurementKind,
  utilityType: UtilityType,
  sensorUnit?: string | null,
): string | null {
  const normalized = unit.trim().toLowerCase()
  if (normalized.length === 0) return null

  const expectsVolume = VOLUME_UTILITY_TYPES.has(utilityType)

  if (measurementKind === 'InstantaneousPower') {
    return powerKindWarning(unit, normalized, expectsVolume, utilityType)
  }

  const expected = expectsVolume ? NORMALIZABLE_VOLUME_UNITS : NORMALIZABLE_ENERGY_UNITS

  if (!expected.has(normalized)) {
    return unexpectedUnitWarning(unit, normalized, expectsVolume, utilityType)
  }

  return sensorUnit ? scaleMismatchWarning(unit, sensorUnit) : null
}

export function unitConversionNote(
  unit: string,
  measurementKind: MeasurementKind,
  utilityType: UtilityType,
  sensorUnit?: string | null,
): string | null {
  if (unit.trim().length === 0) return null
  if (unitWarningFor(unit, measurementKind, utilityType, sensorUnit) !== null) return null

  const normalizedUnit = normalizedUnitOf(unit)
  if (normalizedUnit === null) return null

  const trimmed = unit.trim()
  return trimmed.toLowerCase() === normalizedUnit.toLowerCase()
    ? `Readings are already in ${normalizedUnit}.`
    : `Readings in ${trimmed}; usage is reported in ${normalizedUnit}.`
}

export function propertyMatchesUtilityType(
  property: AvailableMeterPropertyResponse,
  utilityType: UtilityType,
): boolean {
  return property.matchingUtilityTypes.includes(utilityType)
}

export function propertyLabel(property: AvailableMeterPropertyResponse): string {
  const name = property.displayName || property.propertyName
  return `${property.deviceFriendlyName} — ${name}`
}
