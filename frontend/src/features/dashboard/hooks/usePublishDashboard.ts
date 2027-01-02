import { useMutation } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'

export function usePublishDashboard() {

  const mutation = useMutation({
    mutationFn: (dashboardId: string) => apiClient.dashboards.publishPersonal(dashboardId),
  })

  return {
    publish: (dashboardId: string, onSuccess?: () => void) =>
      mutation.mutate(dashboardId, { onSuccess }),
    isPublishing: mutation.isPending,
    publishError: mutation.error,
    resetPublish: mutation.reset,
  }
}
