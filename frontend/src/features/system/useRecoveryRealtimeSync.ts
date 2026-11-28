import { useEffect } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useAuthStore } from '../auth/authStore'
import { queryKeys } from '../../lib/queryKeys'
import { subscribeToAdminHub } from '../../lib/adminHub'

export function useRecoveryRealtimeSync(): void {
  const user = useAuthStore((state) => state.user)
  const queryClient = useQueryClient()

  useEffect(() => {
    if (!user) {
      return undefined
    }

    const invalidate = () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.recovery.status })
    }

    return subscribeToAdminHub(['RecoveryStatusChanged'], invalidate, invalidate)
  }, [user, queryClient])
}
