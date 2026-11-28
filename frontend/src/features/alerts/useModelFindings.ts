import { useEffect, useMemo } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { subscribeToDeviceModelFindings } from '../../lib/deviceFindingsEvents'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'
import { findingPushAffects, type FindingSource } from './findingPush'

export function useCanViewModelFindings() {
  return useAuthStore((state) => state.user?.permissions.includes('devices.view') ?? false)
}

export function useModelFindings(source: FindingSource, options: { enabled?: boolean } = {}) {
  const canView = useCanViewModelFindings()
  const queryClient = useQueryClient()
  const deviceId = 'deviceId' in source ? source.deviceId : undefined
  const objectType = 'objectType' in source ? source.objectType : undefined
  const objectId = 'objectId' in source ? source.objectId : undefined
  const stableSource = useMemo<FindingSource>(
    () => (objectType !== undefined && objectId !== undefined ? { objectType, objectId } : { deviceId: deviceId ?? '' }),
    [deviceId, objectType, objectId],
  )
  const queryKey = useMemo(
    () => ('deviceId' in stableSource
      ? queryKeys.modelFindingsForDevice(stableSource.deviceId)
      : queryKeys.modelFindingsForObject(stableSource.objectType, stableSource.objectId)),
    [stableSource],
  )
  const enabled = canView && (options.enabled ?? true) && ('deviceId' in stableSource ? stableSource.deviceId : stableSource.objectId) !== ''
  const query = useQuery({
    queryKey,
    queryFn: ({ signal }) => ('deviceId' in stableSource
      ? apiClient.modelFindings.forDevice(stableSource.deviceId, signal)
      : apiClient.modelFindings.forObject(stableSource.objectType, stableSource.objectId, signal)),
    enabled,
  })
  useEffect(() => {
    if (!enabled) return undefined
    const refresh = () => { void queryClient.invalidateQueries({ queryKey }) }
    return subscribeToDeviceModelFindings((payload) => { if (findingPushAffects(stableSource, payload)) refresh() }, refresh)
  }, [queryClient, queryKey, stableSource, enabled])
  return query
}
