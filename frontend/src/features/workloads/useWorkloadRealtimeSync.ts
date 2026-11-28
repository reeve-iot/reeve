import { useEffect } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useAuthStore } from '../auth/authStore'
import { subscribeToAdminHub } from '../../lib/adminHub'
import { workloadQueryKeys } from './queryKeys'

export function useWorkloadRealtimeSync(): void {
  const user = useAuthStore((state) => state.user)
  const queryClient = useQueryClient()

  useEffect(() => {
    if (!user) {
      return undefined
    }

    const invalidate = () => {
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })
    }

    return subscribeToAdminHub(['WorkloadStatusChanged'], invalidate, invalidate)
  }, [user, queryClient])
}
