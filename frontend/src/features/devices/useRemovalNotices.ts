import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { PluginRemovalNotice } from './PluginRemovalNotices'

const NONE: readonly PluginRemovalNotice[] = []

export function useLogicalRemovalNotices(deviceId: string, open: boolean): readonly PluginRemovalNotice[] {
  const query = useQuery({
    queryKey: queryKeys.logicalDevices.removalNotices(deviceId),
    queryFn: ({ signal }) => apiClient.logicalDevices.removalNotices(deviceId, signal),
    enabled: open,
    staleTime: 0,
    retry: false,
  })
  return query.data ?? NONE
}

export function usePhysicalRemovalNotices(deviceSourceId: string, open: boolean): readonly PluginRemovalNotice[] {
  const query = useQuery({
    queryKey: queryKeys.physicalDeviceRemovalNotices(deviceSourceId),
    queryFn: ({ signal }) => apiClient.physicalDevices.removalNotices(deviceSourceId, signal),
    enabled: open,
    staleTime: 0,
    retry: false,
  })
  return query.data ?? NONE
}
