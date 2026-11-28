import type { AlertListFilter } from '../../contracts/alertContracts'
import { useAlerts } from './useAlerts'
import { worstSeverity } from './severity'

export const ATTENTION_LIST_SIZE = 10
const ATTENTION_FILTER: AlertListFilter = { needsAttention: true, state: 'Open', limit: ATTENTION_LIST_SIZE }
const CRITICAL_SHOWN = 3
const ACKNOWLEDGED_FILTER: AlertListFilter = { needsAttention: false, suppressed: false, state: 'Open', minSeverity: 'Warning', limit: 1 }
const SNOOZED_FILTER: AlertListFilter = { suppression: 'Snoozed', state: 'Open', limit: 1 }
const SILENCED_FILTER: AlertListFilter = { suppression: 'Silenced', state: 'Open', limit: 1 }

export function useAttention(options: { enabled?: boolean } = {}) {
  const query = useAlerts(ATTENTION_FILTER, options)
  const items = query.data?.items ?? []
  return { query, items, count: query.data?.total ?? 0, worst: worstSeverity(items.map((item) => item.severity)) }
}

export function useCriticalAlerts(options: { enabled?: boolean } = {}) {
  const query = useAlerts(ATTENTION_FILTER, options)
  const items = (query.data?.items ?? []).filter((item) => item.severity === 'Critical').slice(0, CRITICAL_SHOWN)
  return { query, items, count: query.data?.criticalCount ?? 0 }
}

export function useSuppressionTally(options: { enabled?: boolean } = {}) {
  const acknowledged = useAlerts(ACKNOWLEDGED_FILTER, options)
  const snoozed = useAlerts(SNOOZED_FILTER, options)
  const silenced = useAlerts(SILENCED_FILTER, options)
  return {
    loaded: acknowledged.isSuccess && snoozed.isSuccess && silenced.isSuccess,
    acknowledged: acknowledged.data?.total ?? 0,
    snoozed: snoozed.data?.total ?? 0,
    silenced: silenced.data?.total ?? 0,
  }
}
