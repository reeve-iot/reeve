import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import CircularProgress from '@mui/material/CircularProgress'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import type { StatisticsTableWidget as StatisticsTableWidgetType, StatMetric } from '../types'
import { STAT_METRIC_LABELS } from '../types'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { StatisticsRowResult } from '../../../contracts/generated/dashboards'
import { formatNumberValue } from '../../../lib/formatNumber'

interface Props {
  widget: StatisticsTableWidgetType
}

function getMetricValue(row: StatisticsRowResult, metric: StatMetric): number | null {
  switch (metric) {
    case 'min': return row.min
    case 'max': return row.max
    case 'avg': return row.avg
    case 'median': return row.median
    case 'stddev': return row.stddev
    case 'count': return row.count
    case 'sum': return row.sum
    case 'first': return row.first
    case 'last': return row.last
    case 'range': return row.range
    case 'p95': return row.p95
    default: return null
  }
}

function formatValue(value: number | null, metric: StatMetric, unit?: string | null): string {
  if (value === null || value === undefined) return '—'
  if (metric === 'count') return formatNumberValue(value, 'count')
  return formatNumberValue(value, unit)
}

function buildRowLabel(row: StatisticsRowResult): string {
  const metricLabel = `${row.displayName ?? row.metricName}${row.unit ? ' (' + row.unit + ')' : ''}`
  return row.deviceFriendlyName ? `${row.deviceFriendlyName} / ${metricLabel}` : metricLabel
}

export function StatisticsTableWidget({ widget }: Props) {
  const enabled = widget.series.length > 0 && widget.metrics.length > 0
  const seriesFingerprint = widget.series
    .map((s) => `${s.id}:${s.deviceId}:${s.metricName}`)
    .join('|')
  const metricsFingerprint = widget.metrics.join('|')

  const { data, isLoading, isError } = useQuery({
    queryKey: queryKeys.analyticsStatistics(widget.id, widget.timeRangeHours, seriesFingerprint, metricsFingerprint),
    queryFn: () => {
      const now = new Date()
      const fromUtc = new Date(now.getTime() - widget.timeRangeHours * 3600 * 1000).toISOString()
      const toUtc = now.toISOString()
      return apiClient.analytics.getStatistics({
        fromUtc,
        toUtc,
        series: widget.series.map((s) => ({ deviceId: s.deviceId, metricName: s.metricName })),
        metrics: widget.metrics,
      })
    },
    enabled,
    staleTime: 60_000,
    refetchInterval: 120_000,
  })

  if (!enabled) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100%', p: 2 }}>
        <Typography variant="body2" color="textSecondary">
          No series or metrics configured.
        </Typography>
      </Box>
    )
  }

  if (isLoading) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100%' }}>
        <CircularProgress size={32} />
      </Box>
    )
  }

  if (isError || !data) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100%', p: 2 }}>
        <Typography variant="body2" color="errorText">
          Failed to load statistics.
        </Typography>
      </Box>
    )
  }

  if (data.rows.length === 0) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100%', p: 2 }}>
        <Typography variant="body2" color="textSecondary">
          No data in selected time range.
        </Typography>
      </Box>
    )
  }

  const metrics = widget.metrics

  return (
    <TableContainer sx={{ height: '100%' }}>
      <Table size="small" stickyHeader>
        <TableHead>
          <TableRow>
            <TableCell sx={{ fontWeight: 'bold', whiteSpace: 'nowrap' }}>Series</TableCell>
            {metrics.map((m) => (
              <TableCell key={m} align="right" sx={{ fontWeight: 'bold', whiteSpace: 'nowrap' }}>
                {STAT_METRIC_LABELS[m as StatMetric] ?? m}
              </TableCell>
            ))}
          </TableRow>
        </TableHead>
        <TableBody>
          {data.rows.map((row) => {
            const label = buildRowLabel(row)
            return (
              <TableRow key={`${row.deviceId}::${row.metricName}`} hover>
                <TableCell sx={{ whiteSpace: 'nowrap', maxWidth: 160, overflow: 'hidden', textOverflow: 'ellipsis' }}>
                  {label}
                </TableCell>
                {metrics.map((m) => (
                  <TableCell key={m} align="right" sx={{ whiteSpace: 'nowrap' }}>
                    {formatValue(getMetricValue(row, m as StatMetric), m as StatMetric, row.unit)}
                  </TableCell>
                ))}
              </TableRow>
            )
          })}
        </TableBody>
      </Table>
    </TableContainer>
  )
}
