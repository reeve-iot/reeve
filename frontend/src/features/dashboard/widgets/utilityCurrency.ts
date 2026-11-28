import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'

const OLD_DEFAULT_CURRENCY = 'USD'

export function utilityCurrencyOverride(
  stored: string | null | undefined,
  inherited: string | null | undefined,
  inheritedLoading = false,
): string | null {
  const code = stored?.trim()
  if (!code) return null
  if (code.toUpperCase() !== OLD_DEFAULT_CURRENCY) return code
  const fromParent = inherited?.trim()
  if (inheritedLoading || (fromParent && fromParent.toUpperCase() !== OLD_DEFAULT_CURRENCY)) return null
  return code
}

export interface InheritedCurrency {
  code: string | null
  source: 'tariff' | 'home' | null
  loading: boolean
}

export function useInheritedUtilityCurrency(tariffPlanId: string | null, enabled = true): InheritedCurrency {
  const tariffs = useQuery({
    queryKey: queryKeys.utility.tariffs,
    queryFn: ({ signal }) => apiClient.utility.tariffs.list(signal),
    enabled: enabled && tariffPlanId !== null,
  })
  const tariffCurrency = tariffs.data?.find((plan) => plan.id === tariffPlanId)?.currency.trim() || null
  const needsHome = enabled && tariffCurrency === null && (tariffPlanId === null || !tariffs.isPending)
  const home = useQuery({
    queryKey: queryKeys.home,
    queryFn: ({ signal }) => apiClient.home.get(signal),
    enabled: needsHome,
    retry: false,
  })
  if (tariffCurrency) return { code: tariffCurrency, source: 'tariff', loading: false }
  const loading = (enabled && tariffPlanId !== null && tariffs.isPending) || (needsHome && home.isPending)
  const homeCurrency = needsHome ? home.data?.currency?.trim() || null : null
  return homeCurrency ? { code: homeCurrency, source: 'home', loading } : { code: null, source: null, loading }
}

function isCurrencyCode(code: string): boolean {
  try {
    new Intl.NumberFormat(undefined, { style: 'currency', currency: code })
    return true
  } catch {
    return false
  }
}

export function currencyFieldNote(stored: string | null | undefined, inherited: InheritedCurrency): { text: string; error: boolean } {
  const code = stored?.trim() ?? ''
  const parent = inherited.source === 'tariff' ? "the tariff's" : "the home's"
  if (code === '') {
    return inherited.code
      ? { text: `Empty shows ${parent} currency, ${inherited.code}.`, error: false }
      : { text: 'Empty shows plain amounts: pick a tariff plan to price them.', error: false }
  }
  if (utilityCurrencyOverride(code, inherited.code) === null) {
    return { text: `Not applied: amounts are in ${inherited.code}, ${parent} currency, and are not converted.`, error: true }
  }
  if (!isCurrencyCode(code)) {
    return { text: 'Not an ISO 4217 code: costs display as plain numbers.', error: true }
  }
  return { text: 'Labels the amounts (ISO 4217, e.g. EUR, PLN); nothing is converted.', error: false }
}
