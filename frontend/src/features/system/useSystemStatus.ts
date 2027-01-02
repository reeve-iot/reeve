import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'

const REFRESH_MS = 60_000

export function useSystemStatus(refreshMs = REFRESH_MS) {
  const user = useAuthStore((state) => state.user)
  return useQuery({
    queryKey: queryKeys.systemStatus,
    queryFn: ({ signal }) => apiClient.system.getStatus(signal),
    enabled: !!user,
    refetchInterval: refreshMs,
  })
}
