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

export function tariffCurrencyOf(
  tariffPlanId: string | null,
  plans: readonly { id: string; currency: string }[] | undefined,
): string | null {
  return plans?.find((plan) => plan.id === tariffPlanId)?.currency.trim() || null
}

export function inheritedUtilityCurrency(
  tariff: { code: string | null; pending: boolean },
  home: { code: string | null | undefined; pending: boolean },
): InheritedCurrency {
  if (tariff.code) return { code: tariff.code, source: 'tariff', loading: false }
  const loading = tariff.pending || home.pending
  const code = tariff.pending ? null : home.code?.trim() || null
  return code ? { code, source: 'home', loading } : { code: null, source: null, loading }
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
