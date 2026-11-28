import { useQuery, useQueryClient } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'
import { isDemoRunActive } from '../../contracts/onboardingContracts'
import type { DemoContentSeedStatusResponse } from '../../contracts/generated/ops'

export function useLatestDemoRun() {
  const queryClient = useQueryClient()
  const canManageHome = useAuthStore(
    (state) => state.status === 'authenticated' && (state.user?.permissions.includes('home.manage') ?? false),
  )

  return useQuery({
    queryKey: queryKeys.demoContentLatest,
    queryFn: async ({ signal }): Promise<DemoContentSeedStatusResponse> => {
      const previous = queryClient.getQueryData<DemoContentSeedStatusResponse>(queryKeys.demoContentLatest)
      const next = await apiClient.home.getLatestDemoContentRun(signal)
      if (previous?.runId != null && previous.runId === next.runId && isDemoRunActive(previous) && next.state === 'succeeded') {
        void queryClient.invalidateQueries({ queryKey: queryKeys.logicalDevices.list({}) })
        void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, exact: true })
      }
      return next
    },
    enabled: canManageHome,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
    retry: false,
    refetchInterval: (query) => (isDemoRunActive(query.state.data) ? 1000 : false),
  })
}
