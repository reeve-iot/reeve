import { useEffect } from 'react'
import { useQueryClient, type Query } from '@tanstack/react-query'
import { subscribeToAdminHub } from '../../lib/adminHub'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'

export function useRefreshAutomationsOnAlerts() {
  const signedIn = useAuthStore((state) => !!state.user)
  const queryClient = useQueryClient()
  useEffect(() => {
    if (!signedIn) return undefined
    const listAndDetails = { queryKey: queryKeys.automations, predicate: (query: Query) => query.queryKey.length <= 2 }
    return subscribeToAdminHub(
      ['AlertsChanged'],
      () => { void queryClient.invalidateQueries(listAndDetails) },
      ({ firstStart }) => { if (!firstStart) void queryClient.invalidateQueries(listAndDetails, { cancelRefetch: false }) },
    )
  }, [queryClient, signedIn])
}
