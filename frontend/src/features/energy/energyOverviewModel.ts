import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import {
  canonicalCapabilityCatalog,
  type CanonicalCapabilityDescriptor,
} from '../../contracts/generated/canonicalDevices'
import type {
  HomeElectricityCount,
  MainMeterDevice,
  StatisticsRowResult,
} from '../../contracts/generated/dashboards'
import { dayInZone, startOfDayInZone } from '../utility/householdDays'

export type MainMeters = readonly MainMeterDevice[]

const WATT_UNIT = 'watt'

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

function drawKeys(device: TypedDeviceSummary, readKey: string | undefined): readonly string[] {
  return readKey !== undefined && CURRENT_DRAW_CAPABILITY_KEYS.includes(readKey) && device.canonicalState?.[readKey] != null
    ? [readKey]
    : CURRENT_DRAW_CAPABILITY_KEYS
}

function givenDrawWatts(
  device: TypedDeviceSummary,
  unavailableDeviceIds: ReadonlySet<string>,
  keys: readonly string[],
): number | null {
  if (unavailableDeviceIds.has(device.id)) return null
  let total: number | null = null
  for (const key of keys) {
    const value = device.canonicalState?.[key]
    if (value?.kind !== CapabilityKind.Number) continue
    const watts = value.number
    if (typeof watts !== 'number' || !Number.isFinite(watts)) continue
    total = (total ?? 0) + watts
  }
  return total === null || total < 0 ? null : total
}

export function namedDevicesGivingDraw(
  devices: readonly TypedDeviceSummary[],
  unavailableDeviceIds: ReadonlySet<string>,
  mains: MainMeters,
): ReadonlyMap<string, boolean> {
  const readKeys = new Map(mains.map((main) => [main.deviceId, main.sourceProperty]))
  const named = new Set(mains.flatMap((main) => [main.deviceId, ...main.subMeterDeviceIds]))
  return new Map(
    devices
      .filter((device) => named.has(device.id))
      .map((device) => [
        device.id,
        givenDrawWatts(device, unavailableDeviceIds, drawKeys(device, readKeys.get(device.id))) !== null,
      ]),
  )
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

function countedDrawWatts(
  devices: readonly TypedDeviceSummary[],
  unavailableDeviceIds: ReadonlySet<string>,
  draw: HomeElectricityCount,
): number | null {
  const listed = new Map<string, string[]>()
  for (const { deviceId, property } of draw.readings) {
    listed.set(deviceId, [...(listed.get(deviceId) ?? []), property])
  }
  const counted = devices
    .map((device) => givenDrawWatts(device, unavailableDeviceIds, listed.get(device.id) ?? []))
    .filter((watts) => watts !== null)
  return counted.length === 0 ? null : counted.reduce((sum, watts) => sum + watts, 0)
}

export function summariseCurrentDraw(
  devices: readonly TypedDeviceSummary[],
  unavailableDeviceIds: ReadonlySet<string>,
  draw: HomeElectricityCount | null,
  mains: MainMeters = [],
): CurrentDrawSummary {
  const readKeys = new Map(mains.map((main) => [main.deviceId, main.sourceProperty]))
  const consumers: CurrentDrawConsumer[] = []
  for (const device of devices) {
    const watts = givenDrawWatts(device, unavailableDeviceIds, drawKeys(device, readKeys.get(device.id)))
    if (watts === null) continue
    consumers.push({ deviceId: device.id, friendlyName: device.friendlyName, watts })
  }
  consumers.sort((left, right) => right.watts - left.watts)
  const totalWatts = draw === null ? null : countedDrawWatts(devices, unavailableDeviceIds, draw)
  return { totalWatts, consumers }
}

export const TOP_CONSUMER_LIMIT = 5

export function topCurrentDrawConsumers(
  consumers: readonly CurrentDrawConsumer[],
  mains: MainMeters = [],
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
