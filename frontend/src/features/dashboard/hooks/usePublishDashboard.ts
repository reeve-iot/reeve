import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'

export function usePublishDashboard() {
  const queryClient = useQueryClient()

  const mutation = useMutation({
    mutationFn: (dashboardId: string) => apiClient.dashboards.publishPersonal(dashboardId),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.shared })
    },
  })

  return {
    publish: (dashboardId: string, onSuccess?: () => void) =>
      mutation.mutate(dashboardId, { onSuccess }),
    isPublishing: mutation.isPending,
    publishError: mutation.error,
    resetPublish: mutation.reset,
  }
}
