import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { ENERGY_STATISTICS_METRICS, homeMidnightIso, sumEnergyRowsWattHours } from '../../energy/energyOverviewModel'
import { useHomeTimeZone } from '../../home/useHomeTimeZone'
import { normalizeMetricToken } from '../components/residentHistorySeries'
import type { CapabilityModelEntry } from './capabilityRendering'

export function useEnergyUsedToday(deviceId: string, counters: readonly CapabilityModelEntry[]): number | null {
  const enabled = counters.length > 0
  const counterTokens = new Set(counters.map((entry) => normalizeMetricToken(entry.key)))
  const propertiesQuery = useQuery({
    queryKey: queryKeys.analyticsProperties,
    queryFn: ({ signal }) => apiClient.analytics.getNumericProperties(signal),
    enabled,
  })
  const series = (propertiesQuery.data ?? []).filter(
    (property) => property.deviceId === deviceId && counterTokens.has(normalizeMetricToken(property.metricName)),
  )
  const fingerprint = series.map((property) => property.metricName).join('|')

  const { timeZone, isPending: zonePending } = useHomeTimeZone({ enabled: enabled && series.length > 0 })

  const usedTodayQuery = useQuery({
    queryKey: ['device-energy', 'used-today', deviceId, fingerprint, timeZone ?? ''] as const,
    enabled: enabled && series.length > 0 && !zonePending,
    retry: false,
    refetchInterval: 60_000,
    queryFn: async () => {
      const now = new Date()
      const response = await apiClient.analytics.getStatistics({
        fromUtc: homeMidnightIso(now, timeZone),
        toUtc: now.toISOString(),
        series: series.map((property) => ({ deviceId: property.deviceId, metricName: property.metricName })),
        metrics: [...ENERGY_STATISTICS_METRICS],
      })
      return sumEnergyRowsWattHours(response.rows)
    },
  })

  return enabled && series.length > 0 ? (usedTodayQuery.data ?? null) : null
}
