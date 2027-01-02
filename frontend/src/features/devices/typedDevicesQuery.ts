import { notifyManager, queryOptions, type FetchStatus, type QueryClient } from '@tanstack/react-query'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { deviceOfSummary, isDeviceEntry, writeDevice } from './deviceStore'
import { deviceQueryOptions } from './joinedDeviceRead'

export function fillDevices(client: QueryClient, devices: readonly TypedDeviceSummary[]): void {
  const cache = client.getQueryCache()
  const listed = new Set<unknown>(devices.map((device) => device.id))
  notifyManager.batch(() => {
    for (const device of devices) {
      const entry = cache.build(client, deviceQueryOptions(device.id))
      writeDevice(entry, deviceOfSummary(device, entry.state.data))
    }
    for (const entry of cache.findAll({ predicate: isDeviceEntry })) {
      const unwatched = entry.getObserversCount() === 0 && entry.state.fetchStatus === 'idle'
      if (unwatched && !listed.has(entry.queryKey[1])) cache.remove(entry)
    }
  })
}

export const deviceListQueryOptions = queryOptions({
  queryKey: queryKeys.typedDevices,
  queryFn: async ({ client, signal }) => {
    const devices = await apiClient.devices.getTypedDevices(signal)
    if (!signal.aborted) fillDevices(client, devices)
    return devices.map((device) => device.id)
  },
})

export const BASIC_AVAILABILITY_REFETCH_MS = 5 * 60_000

const READ_AT_ONCE_MS = 1

const lastReadSeenAt = new WeakMap<object, number>()

function untilNextRead(query: { state: { fetchStatus: FetchStatus } }): number {
  const now = Date.now()
  const seenAt = query.state.fetchStatus === 'idle' ? (lastReadSeenAt.get(query) ?? now) : now
  lastReadSeenAt.set(query, seenAt)
  return Math.max(READ_AT_ONCE_MS, seenAt + BASIC_AVAILABILITY_REFETCH_MS - now)
}

export const basicDeviceListQueryOptions = {
  ...deviceListQueryOptions,
  refetchInterval: untilNextRead,
}
