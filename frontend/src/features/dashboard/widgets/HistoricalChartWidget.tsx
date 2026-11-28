import { useQuery } from '@tanstack/react-query'
import { useId, useState } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import CircularProgress from '@mui/material/CircularProgress'
import type { HistoricalChartWidget as HistoricalChartWidgetType } from '../types'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { pickMostDistantColor } from './chartColors'
import { useChartTheme } from './chartTheme'
import { formatTimestamp } from '../../../lib/formatDate'
import { useHomeTimeZone } from '../../home/useHomeTimeZone'
import { buildTimeAxis, hasPlottableData, planUnitCharts, plotSeriesFromChart } from '../../devices/components/historyChartPlan'
import { readableSeriesName } from '../../devices/components/residentHistorySeries'
import { UnitHistoryChart } from '../../devices/components/UnitHistoryChart'

const WIDGET_ASPECT = 2.2

interface Props {
  widget: HistoricalChartWidgetType
}

export function HistoricalChartWidget({ widget }: Props) {
  const ct = useChartTheme()
  const { timeZone } = useHomeTimeZone()
  const syncId = useId()
  const [hiddenKeys, setHiddenKeys] = useState<ReadonlySet<string>>(() => new Set<string>())
  const toggleSeries = (key: string) =>
    setHiddenKeys((previous) => {
      const next = new Set(previous)
      if (!next.delete(key)) next.add(key)
      return next
    })
  const enabled = widget.series.length > 0
  const seriesFingerprint = widget.series
    .map((s) => `${s.id}:${s.deviceId}:${s.metricName}:${s.color ?? 'auto'}`)
    .join('|')

  const { data, isLoading, isError } = useQuery({
    queryKey: queryKeys.analyticsChart(widget.id, widget.timeRangeHours, seriesFingerprint),
    queryFn: () => {
      const now = new Date()
      const fromUtc = new Date(now.getTime() - widget.timeRangeHours * 3600 * 1000).toISOString()
      const toUtc = now.toISOString()
      return apiClient.analytics.getChartData({
        fromUtc,
        toUtc,
        series: widget.series.map((s) => ({ deviceId: s.deviceId, metricName: s.metricName })),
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
          No series configured. Edit widget to add series.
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
          Failed to load chart data.
        </Typography>
      </Box>
    )
  }

  const plotted = data.series.map((series) => {
    const metric = readableSeriesName(series.displayName, series.metricName) ?? series.metricName
    return plotSeriesFromChart(series, {
      key: `${series.deviceId}::${series.metricName}`,
      name: series.deviceFriendlyName ? `${series.deviceFriendlyName} / ${metric}` : metric,
      unit: series.unit,
    })
  })

  if (!plotted.some(hasPlottableData)) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100%', p: 2 }}>
        <Typography variant="body2" color="textSecondary">
          No data in selected time range.
        </Typography>
      </Box>
    )
  }

  const resolvedSeriesColors = new Map<string, string>()
  const usedColors: string[] = []
  let seriesIndex = 0
  for (const series of widget.series) {
    const key = `${series.deviceId}::${series.metricName}`
    const color = series.color ?? ct.series[seriesIndex] ?? pickMostDistantColor(usedColors, ct.isDark)
    resolvedSeriesColors.set(key, color)
    usedColors.push(color)
    seriesIndex++
  }

  const formatBucket = (bucket: string) => formatTimestamp(bucket, { variant: widget.timeRangeHours <= 24 ? 'time' : 'absolute', fallback: '', timeZone })

  const unitCharts = planUnitCharts(plotted, { splitFlattened: false })

  const axis = buildTimeAxis(
    data.fromUtc,
    data.toUtc,
    data.series.flatMap((series) => series.points.map((p) => p.bucket ?? '')),
    timeZone,
  )

  return (
    <Box sx={{ width: '100%', height: '100%', minHeight: 180, overflowY: 'auto' }}>
      {unitCharts.map((chart, index) => (
        <UnitHistoryChart
          key={chart.id}
          chart={chart}
          colors={resolvedSeriesColors}
          hidden={hiddenKeys}
          onToggle={toggleSeries}
          formatBucket={formatBucket}
          groupLabel="Series shown in this chart"
          axis={axis}
          syncId={syncId}
          showTimeLabels={index === unitCharts.length - 1}
          aspect={WIDGET_ASPECT * unitCharts.length}
        />
      ))}
    </Box>
  )
}
