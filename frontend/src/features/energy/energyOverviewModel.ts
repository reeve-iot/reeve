import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import {
  canonicalCapabilityCatalog,
  type CanonicalCapabilityDescriptor,
} from '../../contracts/generated/canonicalDevices'
import type {
  MainMeterDevice,
  NumericDevicePropertyResponse,
  StatisticsRowResult,
} from '../../contracts/generated/dashboards'
import { normalizeMetricToken } from '../devices/components/residentHistorySeries'
import { EvChargerCapabilityKeys } from '../devices/controls/evChargerState'
import { dayInZone, startOfDayInZone } from '../utility/householdDays'

export type MainMeters = readonly MainMeterDevice[]

export const NO_MAIN_METERS: MainMeters = []

const WATT_UNIT = 'watt'
const WATT_HOUR_UNIT = 'watt_hour'

function catalogNumberKeysWithUnit(unit: string): readonly string[] {
  const catalog: Record<string, readonly CanonicalCapabilityDescriptor[]> = canonicalCapabilityCatalog
  const keys = new Set<string>()
  for (const descriptors of Object.values(catalog)) {
    for (const descriptor of descriptors) {
      if (descriptor.kind === CapabilityKind.Number && descriptor.unit === unit) keys.add(descriptor.key)
    }
  }
  return [...keys]
}

export const CURRENT_DRAW_CAPABILITY_KEYS = catalogNumberKeysWithUnit(WATT_UNIT)

export const ENERGY_SERIES_CAPABILITY_KEYS = catalogNumberKeysWithUnit(WATT_HOUR_UNIT)

const ENERGY_SERIES_TOKENS: ReadonlySet<string> = new Set(
  ENERGY_SERIES_CAPABILITY_KEYS.map(normalizeMetricToken),
)

export function isEnergySeriesMetric(metricName: string): boolean {
  return ENERGY_SERIES_TOKENS.has(normalizeMetricToken(metricName))
}

function countedUnderMains<T>(reporting: readonly T[], deviceOf: (item: T) => string, mains: MainMeters): T[] {
  if (mains.length === 0) return [...reporting]
  const reportingDevices = new Set(reporting.map(deviceOf))
  const countedDevices = new Set<string>()
  for (const main of mains) {
    if (reportingDevices.has(main.deviceId)) countedDevices.add(main.deviceId)
    else for (const sub of main.subMeterDeviceIds) countedDevices.add(sub)
  }
  const counted = reporting.filter((item) => countedDevices.has(deviceOf(item)))
  return counted.length > 0 ? counted : [...reporting]
}

function readByMain<T>(
  items: readonly T[],
  deviceOf: (item: T) => string,
  keyOf: (item: T) => string,
  mains: MainMeters,
): T[] {
  const readKeys = new Map(mains.map((main) => [main.deviceId, main.sourceProperty]))
  return items.filter((item) => {
    const readKey = readKeys.get(deviceOf(item))
    if (readKey === undefined) return true
    const readsThisKey = items.some((other) => deviceOf(other) === deviceOf(item) && keyOf(other) === readKey)
    return !readsThisKey || keyOf(item) === readKey
  })
}

export function selectEnergySeries(
  properties: readonly NumericDevicePropertyResponse[],
  mains: MainMeters = NO_MAIN_METERS,
): NumericDevicePropertyResponse[] {
  const energy = properties.filter((property) => isEnergySeriesMetric(property.metricName))
  const deviceOf = (property: NumericDevicePropertyResponse) => property.deviceId
  const metricOf = (property: NumericDevicePropertyResponse) => property.metricName
  return countedUnderMains(chargedOnce(readByMain(energy, deviceOf, metricOf, mains)), deviceOf, mains)
}

function chargedOnce(energy: readonly NumericDevicePropertyResponse[]): NumericDevicePropertyResponse[] {
  const lifetimeCounted = new Set(
    energy.filter((property) => property.metricName === EvChargerCapabilityKeys.energy).map((property) => property.deviceId),
  )
  return energy.filter(
    (property) =>
      property.metricName !== EvChargerCapabilityKeys.sessionEnergy || !lifetimeCounted.has(property.deviceId),
  )
}

export function deviceCurrentDrawWatts(device: TypedDeviceSummary, readKey?: string): number | null {
  const state = device.canonicalState
  if (state == null) return null
  const keys =
    readKey !== undefined && CURRENT_DRAW_CAPABILITY_KEYS.includes(readKey) && state[readKey] != null
      ? [readKey]
      : CURRENT_DRAW_CAPABILITY_KEYS
  let total: number | null = null
  for (const key of keys) {
    const value = state[key]
    if (value?.kind !== CapabilityKind.Number) continue
    const watts = value.number
    if (typeof watts !== 'number' || !Number.isFinite(watts)) continue
    total = (total ?? 0) + watts
  }
  return total
}

export interface CurrentDrawConsumer {
  deviceId: string
  friendlyName: string
  watts: number
}

export interface CurrentDrawSummary {
  totalWatts: number | null
  consumers: CurrentDrawConsumer[]
}

export function summariseCurrentDraw(
  devices: readonly TypedDeviceSummary[],
  unavailableDeviceIds: ReadonlySet<string>,
  mains: MainMeters = NO_MAIN_METERS,
): CurrentDrawSummary {
  const readKeys = new Map(mains.map((main) => [main.deviceId, main.sourceProperty]))
  const consumers: CurrentDrawConsumer[] = []
  for (const device of devices) {
    if (unavailableDeviceIds.has(device.id)) continue
    const watts = deviceCurrentDrawWatts(device, readKeys.get(device.id))
    if (watts === null) continue
    if (watts < 0) continue
    consumers.push({ deviceId: device.id, friendlyName: device.friendlyName, watts })
  }
  if (consumers.length === 0) return { totalWatts: null, consumers: [] }
  consumers.sort((left, right) => right.watts - left.watts)
  const counted = countedUnderMains(consumers, (consumer) => consumer.deviceId, mains)
  const totalWatts = counted.reduce((sum, consumer) => sum + consumer.watts, 0)
  return { totalWatts, consumers }
}

export const TOP_CONSUMER_LIMIT = 5

export function topCurrentDrawConsumers(
  consumers: readonly CurrentDrawConsumer[],
  mains: MainMeters = NO_MAIN_METERS,
): CurrentDrawConsumer[] {
  const mainDevices = new Set(mains.map((main) => main.deviceId))
  return consumers.filter((consumer) => !mainDevices.has(consumer.deviceId)).slice(0, TOP_CONSUMER_LIMIT)
}

export function rowWattHours(row: StatisticsRowResult): number | null {
  if (row.use == null || !Number.isFinite(row.use)) return null
  return row.use
}

export function sumEnergyRowsWattHours(rows: readonly StatisticsRowResult[]): number | null {
  let total: number | null = null
  for (const row of rows) {
    const wattHours = rowWattHours(row)
    if (wattHours === null) continue
    total = (total ?? 0) + wattHours
  }
  return total
}

export function homeMidnightIso(now: Date, timeZone: string | undefined): string {
  return (startOfDayInZone(dayInZone(now, timeZone), timeZone) ?? now).toISOString()
}

export const STATISTICS_SERIES_BATCH_LIMIT = 20

export const ENERGY_STATISTICS_METRICS: readonly string[] = ['use']

export function batchSeries<T>(
  items: readonly T[],
  size: number = STATISTICS_SERIES_BATCH_LIMIT,
): T[][] {
  const batches: T[][] = []
  for (let index = 0; index < items.length; index += size) {
    batches.push(items.slice(index, index + size))
  }
  return batches
}
