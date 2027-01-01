import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { inheritedUtilityCurrency, tariffCurrencyOf, type InheritedCurrency } from '../widgets/utilityCurrency'

export function useInheritedUtilityCurrency(tariffPlanId: string | null): InheritedCurrency {
  const tariffs = useQuery({
    queryKey: queryKeys.utility.tariffs,
    queryFn: ({ signal }) => apiClient.utility.tariffs.list(signal),
    enabled: tariffPlanId !== null,
  })
  const code = tariffCurrencyOf(tariffPlanId, tariffs.data)
  const pending = tariffPlanId !== null && tariffs.isPending
  const home = useQuery({
    queryKey: queryKeys.home,
    queryFn: ({ signal }) => apiClient.home.get(signal),
    enabled: code === null && !pending,
    retry: false,
  })
  return inheritedUtilityCurrency({ code, pending }, { code: home.data?.currency, pending: home.isPending })
}
