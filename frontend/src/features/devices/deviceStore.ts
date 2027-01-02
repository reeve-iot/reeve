import { replaceEqualDeep, type Query, type QueryClient } from '@tanstack/react-query'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { queryKeys } from '../../lib/queryKeys'

export type DeviceDetails = Pick<
  TypedDeviceDetail,
  | 'state'
  | 'capabilities'
  | 'unmappedProperties'
  | 'recentCommands'
  | 'freshnessTtlSecondsOverride'
  | 'freshnessTtlSecondsEffective'
>

export type Device = Omit<TypedDeviceSummary, 'capabilities' | 'unmappedProperties'> & { details?: DeviceDetails }

const MAX_QUEUED_REPLAYS = 256

const queuedReplays = new WeakMap<object, Array<() => void>>()
const detailViews = new WeakMap<Device, TypedDeviceDetail>()

export function deviceOfSummary(summary: TypedDeviceSummary, held: Device | undefined): Device {
  const device: Device & Partial<Pick<TypedDeviceSummary, 'capabilities' | 'unmappedProperties'>> = { ...summary }
  delete device.capabilities
  delete device.unmappedProperties
  if (held?.details) device.details = held.details
  if (held && hasLaterReading(held, summary)) {
    const { canonicalState, capturedAtUtc, lastSeenAtUtc, freshness, silent } = held
    Object.assign(device, { canonicalState, capturedAtUtc, lastSeenAtUtc, freshness, silent })
  }
  return device
}

function hasLaterReading(held: Device, summary: TypedDeviceSummary): boolean {
  if (held.activeSourceId !== summary.activeSourceId || !held.capturedAtUtc) return false
  return !summary.capturedAtUtc || new Date(held.capturedAtUtc) > new Date(summary.capturedAtUtc)
}

export function deviceOfDetail(detail: TypedDeviceDetail, held: Device | undefined): Device {
  const {
    state,
    capabilities,
    unmappedProperties,
    recentCommands,
    freshnessTtlSecondsOverride,
    freshnessTtlSecondsEffective,
    ...core
  } = detail
  return {
    ...core,
    ...(held?.lastEvent && { lastEvent: held.lastEvent }),
    ...(held?.lastRotation && { lastRotation: held.lastRotation }),
    details: {
      state,
      capabilities,
      unmappedProperties,
      recentCommands,
      freshnessTtlSecondsOverride,
      freshnessTtlSecondsEffective,
    },
  }
}

export function detailOf(device: Device | undefined): TypedDeviceDetail | undefined {
  if (!device?.details) return undefined
  const known = detailViews.get(device)
  if (known) return known
  const { details, ...core } = device
  const view: TypedDeviceDetail = { ...core, ...details }
  detailViews.set(device, view)
  return view
}

export function isDeviceEntry(query: Query): boolean {
  return query.queryKey.length === 2 && query.queryKey[0] === queryKeys.typedDevices[0]
}

export function writeDevice(query: Query<Device>, next: Device): void {
  const current = query.state.data
  if (current === undefined) {
    query.setData(next, { manual: true })
    return
  }
  const shared = replaceEqualDeep(current, next)
  const recovered = query.state.status === 'error' && next.details !== undefined
  if (shared === current && !recovered) return
  query.setState(recovered ? { data: shared, error: null, status: 'success' } : { data: shared })
}

interface ReadUnderWay {
  state: { fetchStatus: string }
  promise?: Promise<unknown>
}

export function replayAfterRead(query: ReadUnderWay | undefined, apply: () => void): void {
  if (query?.state.fetchStatus !== 'fetching') return
  const queued = queuedReplays.get(query)
  if (queued) {
    if (queued.length >= MAX_QUEUED_REPLAYS) queued.shift()
    queued.push(apply)
    return
  }
  const inFlight = query.promise
  if (!inFlight) return
  const queue = [apply]
  queuedReplays.set(query, queue)
  const settled = () => {
    queuedReplays.delete(query)
    for (const replay of queue) replay()
  }
  void inFlight.then(settled, settled)
}

function findDevice(client: QueryClient, id: string): Query<Device> | undefined {
  return client.getQueryCache().find<Device>({ queryKey: queryKeys.typedDevice(id), exact: true })
}

function findList(client: QueryClient) {
  return client.getQueryCache().find({ queryKey: queryKeys.typedDevices, exact: true })
}

function applyToEntry(client: QueryClient, id: string, update: (device: Device) => Device): void {
  const query = findDevice(client, id)
  const current = query?.state.data
  if (query && current) writeDevice(query, update(current))
}

export function patchDevice(client: QueryClient, id: string, update: (device: Device) => Device): void {
  const apply = () => applyToEntry(client, id, update)
  apply()
  replayAfterRead(findDevice(client, id), apply)
  replayAfterRead(findList(client), apply)
}
