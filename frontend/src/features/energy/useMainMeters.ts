import { useQuery } from '@tanstack/react-query'

import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useHasAnyPermission } from '../auth/authStore'
import { NO_MAIN_METERS, type MainMeters } from './energyOverviewModel'

export function useMainMeters(): MainMeters | null {
  const canViewDevices = useHasAnyPermission('devices.view')
  const mainDevicesQuery = useQuery({
    queryKey: queryKeys.utility.mainMeterDevices,
    queryFn: ({ signal }) => apiClient.utility.meters.mainDevices(signal),
    enabled: canViewDevices,
    retry: false,
  })
  if (!canViewDevices || mainDevicesQuery.isError) return NO_MAIN_METERS
  return mainDevicesQuery.data?.mains ?? null
}
