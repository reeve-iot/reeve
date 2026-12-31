import { useQuery } from '@tanstack/react-query'
import { useEffect, useRef } from 'react'

import type { HomeElectricityCount } from '../../contracts/generated/dashboards'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useHasAnyPermission } from '../auth/authStore'
import type { MainMeters } from './energyOverviewModel'

const REFETCH_INTERVAL_MS = 60_000

const NONE: MainMeters = []

export interface MainMetersAnswer {
  mains: MainMeters
  draw: HomeElectricityCount | null
  use: HomeElectricityCount | null
  isPending: boolean
  isError: boolean
}

export function useMainMeters(unavailableDeviceIds: ReadonlySet<string>): MainMetersAnswer {
  const canViewDevices = useHasAnyPermission('devices.view')
  const query = useQuery({
    queryKey: queryKeys.utility.mainMeterDevices,
    queryFn: ({ signal }) => apiClient.utility.meters.mainDevices(signal),
    enabled: canViewDevices,
    retry: false,
    refetchInterval: REFETCH_INTERVAL_MS,
  })

  const { data, refetch } = query
  const unavailableNamed = data?.mains
    .flatMap((main) => [main.deviceId, ...main.subMeterDeviceIds])
    .filter((deviceId) => unavailableDeviceIds.has(deviceId))
    .join('|')
  const seen = useRef(unavailableNamed)
  useEffect(() => {
    const previous = seen.current
    seen.current = unavailableNamed
    if (previous !== undefined && unavailableNamed !== undefined && previous !== unavailableNamed) void refetch()
  }, [unavailableNamed, refetch])

  return {
    mains: data?.mains ?? NONE,
    draw: data?.draw ?? null,
    use: data?.use ?? null,
    isPending: canViewDevices && query.isPending,
    isError: query.isLoadingError,
  }
}
