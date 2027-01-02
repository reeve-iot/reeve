import { notifyManager, queryOptions, type QueryClient } from '@tanstack/react-query'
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

export const BASIC_AVAILABILITY_REFETCH_MS = 5 * 60_000

export const deviceListQueryOptions = queryOptions({
  queryKey: queryKeys.typedDevices,
  queryFn: async ({ client, signal }) => {
    const devices = await apiClient.devices.getTypedDevices(signal)
    if (!signal.aborted) fillDevices(client, devices)
    return devices.map((device) => device.id)
  },
  staleTime: BASIC_AVAILABILITY_REFETCH_MS,
})

export const basicDeviceListQueryOptions = {
  ...deviceListQueryOptions,
  refetchInterval: BASIC_AVAILABILITY_REFETCH_MS,
}
