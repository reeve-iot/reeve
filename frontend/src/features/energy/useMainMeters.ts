import { useQuery } from '@tanstack/react-query'
import { useEffect, useMemo, useRef } from 'react'

import type { HomeElectricityCount } from '../../contracts/generated/dashboards'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { namedDevicesGivingDraw, type MainMeters } from './energyOverviewModel'

const REFETCH_INTERVAL_MS = 60_000
const REFETCH_SPACING_MS = 5_000

const NONE: MainMeters = []

export interface MainMetersAnswer {
  mains: MainMeters
  draw: HomeElectricityCount | null
  use: HomeElectricityCount | null
  isPending: boolean
  isError: boolean
}

export function useMainMeters(
  devices: readonly TypedDeviceSummary[],
  unavailableDeviceIds: ReadonlySet<string>,
): MainMetersAnswer {
  const query = useQuery({
    queryKey: queryKeys.utility.mainMeterDevices,
    queryFn: ({ signal }) => apiClient.utility.meters.mainDevices(signal),
    retry: false,
    refetchInterval: REFETCH_INTERVAL_MS,
  })

  const { data, refetch } = query
  const giving = useMemo(
    () => namedDevicesGivingDraw(devices, unavailableDeviceIds, data?.mains ?? NONE),
    [devices, unavailableDeviceIds, data?.mains],
  )
  const seen = useRef(giving)
  const askedAt = useRef(0)
  const due = useRef<number | undefined>(undefined)
  useEffect(() => {
    const previous = seen.current
    seen.current = giving
    const changed = [...giving].some(([deviceId, gives]) => previous.has(deviceId) && previous.get(deviceId) !== gives)
    if (!changed || due.current !== undefined) return
    due.current = window.setTimeout(
      () => {
        due.current = undefined
        askedAt.current = Date.now()
        void refetch()
      },
      Math.max(0, askedAt.current + REFETCH_SPACING_MS - Date.now()),
    )
  }, [giving, refetch])
  useEffect(
    () => () => {
      window.clearTimeout(due.current)
      due.current = undefined
    },
    [],
  )

  return {
    mains: data?.mains ?? NONE,
    draw: data?.draw ?? null,
    use: data?.use ?? null,
    isPending: query.isPending,
    isError: query.isLoadingError,
  }
}
