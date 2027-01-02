import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'
import { isDemoRunActive } from '../../contracts/onboardingContracts'

export function useLatestDemoRun() {
  const canManageHome = useAuthStore(
    (state) => state.status === 'authenticated' && (state.user?.permissions.includes('home.manage') ?? false),
  )

  return useQuery({
    queryKey: queryKeys.demoContentLatest,
    queryFn: ({ signal }) => apiClient.home.getLatestDemoContentRun(signal),
    enabled: canManageHome,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
    retry: false,
    refetchInterval: (query) => (isDemoRunActive(query.state.data) ? 1000 : false),
  })
}
