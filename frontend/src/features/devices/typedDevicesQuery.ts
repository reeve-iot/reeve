import { queryOptions } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'

export const typedDevicesQueryOptions = queryOptions({
  queryKey: queryKeys.typedDevices,
  queryFn: ({ signal }) => apiClient.devices.getTypedDevices(signal),
})

export const BASIC_AVAILABILITY_REFETCH_MS = 5 * 60_000

export const basicTypedDevicesQueryOptions = {
  ...typedDevicesQueryOptions,
  refetchInterval: BASIC_AVAILABILITY_REFETCH_MS,
}
