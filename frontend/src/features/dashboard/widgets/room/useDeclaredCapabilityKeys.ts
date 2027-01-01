import { useMemo } from 'react'
import { keepPreviousData, useQuery } from '@tanstack/react-query'
import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import { BASIC_AVAILABILITY_REFETCH_MS } from '../../../devices/typedDevicesQuery'
import { isUndescribedSensor } from '../../../devices/undescribedSensor'
import type { DeclaredCapabilityKeys } from './roomAggregates'

export function useDeclaredCapabilityKeys(devices: readonly TypedDeviceSummary[]): DeclaredCapabilityKeys {
  const deviceIds = devices.filter(isUndescribedSensor).map((device) => device.id)
  const { data: details } = useQuery({
    queryKey: queryKeys.typedDevicesBulk(deviceIds),
    queryFn: () => apiClient.devices.getTypedDevicesBulk(deviceIds),
    enabled: deviceIds.length > 0,
    placeholderData: keepPreviousData,
    refetchInterval: (query) => (query.state.status === 'error' ? BASIC_AVAILABILITY_REFETCH_MS : false),
  })
  return useMemo(
    () => new Map((details ?? []).map((detail) => [detail.id, detail.capabilities.map((capability) => capability.capabilityKey)])),
    [details],
  )
}
