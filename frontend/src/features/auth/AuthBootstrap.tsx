import { useEffect } from 'react'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { isAdmissionRefusal, isProviderUnavailable, PROVIDER_UNAVAILABLE_RETRY_DELAY_MS } from '../../lib/http'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from './authStore'
import { endSession } from './endSession'

const PROVIDER_UNAVAILABLE_ATTEMPTS = 3

function isSessionStillAlive(error: unknown): boolean {
  return isProviderUnavailable(error) || isAdmissionRefusal(error)
}

export function AuthBootstrap() {
  const status = useAuthStore((state) => state.status)
  const setAuthenticated = useAuthStore((state) => state.setAuthenticated)

  const meQuery = useQuery({
    queryKey: queryKeys.auth.me,
    queryFn: ({ signal }) => apiClient.auth.me(signal),
    enabled: status === 'unknown',
    retry: (failureCount, error) =>
      isSessionStillAlive(error) && failureCount < PROVIDER_UNAVAILABLE_ATTEMPTS,
    retryDelay: PROVIDER_UNAVAILABLE_RETRY_DELAY_MS,
    refetchInterval: (query) =>
      isSessionStillAlive(query.state.error) ? PROVIDER_UNAVAILABLE_RETRY_DELAY_MS : false,
    staleTime: 60_000,
  })

  useEffect(() => {
    if (meQuery.data) {
      setAuthenticated(meQuery.data)
    }
  }, [meQuery.data, setAuthenticated])

  useEffect(() => {
    if (meQuery.isError && !isSessionStillAlive(meQuery.error)) {
      endSession()
    }
  }, [meQuery.isError, meQuery.error])

  return null
}
