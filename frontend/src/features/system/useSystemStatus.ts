import { useEffect } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { subscribeToAdminHub } from '../../lib/adminHub'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'

const REFRESH_MS = 60_000

export function useSystemStatus(refreshMs = REFRESH_MS) {
  const user = useAuthStore((state) => state.user)
  const queryClient = useQueryClient()
  const enabled = !!user
  const query = useQuery({
    queryKey: queryKeys.systemStatus,
    queryFn: ({ signal }) => apiClient.system.getStatus(signal),
    enabled,
    refetchInterval: refreshMs,
  })
  useEffect(() => {
    if (!enabled) return undefined
    const refresh = () => { void queryClient.invalidateQueries({ queryKey: queryKeys.systemStatus }) }
    return subscribeToAdminHub(['AlertsChanged'], refresh, refresh)
  }, [queryClient, enabled])
  return query
}
