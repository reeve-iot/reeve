import { useEffect } from 'react'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { isUnauthenticated } from '../../lib/http'
import { createRestartLoop } from '../../lib/hubConnection'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from './authStore'
import { endSession } from './endSession'

export function AuthBootstrap() {
  const status = useAuthStore((state) => state.status)
  const setAuthenticated = useAuthStore((state) => state.setAuthenticated)

  const { data, error, errorUpdateCount, refetch } = useQuery({
    queryKey: queryKeys.auth.me,
    queryFn: ({ signal }) => apiClient.auth.me(signal),
    enabled: status === 'unknown',
    networkMode: 'always',
    retry: false,
    staleTime: 60_000,
  })

  useEffect(() => {
    if (data) {
      setAuthenticated(data)
    }
  }, [data, setAuthenticated])

  useEffect(() => {
    if (status !== 'unknown' || error === null) {
      return undefined
    }
    if (isUnauthenticated(error)) {
      endSession()
      return undefined
    }
    const retryLoop = createRestartLoop(() => void refetch())
    retryLoop.schedule()
    return () => retryLoop.cancel()
  }, [status, error, errorUpdateCount, refetch])

  return null
}
