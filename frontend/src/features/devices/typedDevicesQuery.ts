import { queryOptions, type FetchStatus } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'

export const typedDevicesQueryOptions = queryOptions({
  queryKey: queryKeys.typedDevices,
  queryFn: ({ signal }) => apiClient.devices.getTypedDevices(signal),
})

export const BASIC_AVAILABILITY_REFETCH_MS = 5 * 60_000

const OVERDUE_READ_RETRY_MS = 1_000

const lastReadSeenAt = new WeakMap<object, number>()

function untilNextRead(query: { state: { fetchStatus: FetchStatus } }): number {
  const now = Date.now()
  const seenAt = query.state.fetchStatus === 'idle' ? (lastReadSeenAt.get(query) ?? now) : now
  lastReadSeenAt.set(query, seenAt)
  return Math.max(OVERDUE_READ_RETRY_MS, seenAt + BASIC_AVAILABILITY_REFETCH_MS - now)
}

export const basicTypedDevicesQueryOptions = {
  ...typedDevicesQueryOptions,
  refetchInterval: untilNextRead,
}
