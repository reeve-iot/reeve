import { useQuery, useQueryClient } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'

export function useOnboardingStatus() {
  const isAuthenticated = useAuthStore((state) => state.status === 'authenticated')

  const query = useQuery({
    queryKey: queryKeys.onboarding.status,
    queryFn: ({ signal }) => apiClient.users.getOnboardingStatus(signal),
    enabled: isAuthenticated,
    refetchOnMount: 'always',
    staleTime: Infinity,
    retry: false,
  })

  return query
}

export function useInvalidateOnboardingStatus() {
  const queryClient = useQueryClient()
  return () => queryClient.invalidateQueries({ queryKey: queryKeys.onboarding.status })
}
