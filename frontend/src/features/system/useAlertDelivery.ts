import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'

export function useAlertDelivery(enabled: boolean) {
  return useQuery({
    queryKey: queryKeys.alertDelivery,
    queryFn: ({ signal }) => apiClient.alerts.getDelivery(signal),
    enabled,
  })
}
