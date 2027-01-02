import { useSeedQuery } from '../../lib/useSeedQuery'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'

export function useAlertDelivery(enabled: boolean) {
  return useSeedQuery({
    queryKey: queryKeys.alertDelivery,
    queryFn: ({ signal }) => apiClient.alerts.getDelivery(signal),
    enabled,
  })
}
