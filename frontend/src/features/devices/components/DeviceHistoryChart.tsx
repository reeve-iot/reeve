import { historyWindowPhrase } from './historyRanges'
import { useQuery } from '@tanstack/react-query'
import { useId, useState } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import type { SvgIconComponent } from '@mui/icons-material'
import ExpandMoreOutlined from '@mui/icons-material/ExpandMoreOutlined'
import ExpandLessOutlined from '@mui/icons-material/ExpandLessOutlined'
import ShowChartOutlined from '@mui/icons-material/ShowChartOutlined'
import HistoryToggleOffOutlined from '@mui/icons-material/HistoryToggleOffOutlined'
import ErrorOutlineOutlined from '@mui/icons-material/ErrorOutlineOutlined'
import VisibilityOffOutlined from '@mui/icons-material/VisibilityOffOutlined'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { formatTimestamp } from '../../../lib/formatDate'
import { useHomeTimeZone } from '../../home/useHomeTimeZone'
import { pickMostDistantColor } from '../../dashboard/widgets/chartColors'
import { useChartTheme } from '../../dashboard/widgets/chartTheme'
import { formatCanonicalToken } from '../controls/capabilityRendering'
import { metricImportance } from '../controls/sensorCapabilityTreatments'
import { typedDevicesQueryOptions } from '../typedDevicesQuery'
import { chartsControls, readableSeriesName, selectResidentSeries, type HistoryChartSurface } from './residentHistorySeries'
import { buildTimeAxis, hasPlottableData, isSingleReading, planUnitCharts, plotSeriesFromChart } from './historyChartPlan'
import { UnitHistoryChart } from './UnitHistoryChart'
import { pluralize } from '../../../lib/plural'

interface Props {
  deviceId: string
  timeRangeHours?: number
  surface?: HistoryChartSurface
}

const seriesKey = (series: { deviceId: string; metricName: string }) => `${series.deviceId}::${series.metricName}`

const MAX_CHART_SERIES = 10

function useDeviceHistory(deviceId: string, timeRangeHours: number, surface: HistoryChartSurface) {
  const ct = useChartTheme()
  const { timeZone } = useHomeTimeZone()
  const isResident = surface === 'resident'
  const syncId = useId()
  const [showMore, setShowMore] = useState(false)
  const [hiddenSeriesKeys, setHiddenSeriesKeys] = useState<ReadonlySet<string>>(() => new Set<string>())
  const toggleSeries = (key: string) =>
    setHiddenSeriesKeys((previous) => {
      const next = new Set(previous)
      if (!next.delete(key)) next.add(key)
      return next
    })
  const { data: properties, isPending: propertiesPending } = useQuery({
    queryKey: queryKeys.analyticsProperties,
    queryFn: ({ signal }) => apiClient.analytics.getNumericProperties(signal),
  })
  const { data: device, isPending: devicePending } = useQuery({
    ...typedDevicesQueryOptions,
    select: (devices) => devices.find((candidate) => candidate.id === deviceId) ?? null,
    enabled: isResident,
  })

  const allDeviceProperties = properties?.filter((p) => p.deviceId === deviceId) ?? []
  const plottableProperties = isResident
    ? selectResidentSeries(allDeviceProperties, chartsControls(device))
    : allDeviceProperties
  const deviceProperties = plottableProperties.slice(0, MAX_CHART_SERIES)
  const withheldCount = allDeviceProperties.length - deviceProperties.length
  const enabled = deviceProperties.length > 0

  const residentNameByMetric = new Map(deviceProperties.map((p) => [p.metricName, readableSeriesName(p.displayName, p.metricName) ?? p.displayName]))

  const seriesFingerprint = deviceProperties
    .map((p) => `${p.deviceId}:${p.metricName}`)
    .join('|')

  const { data, isLoading, isError } = useQuery({
    queryKey: ['analytics', 'device-chart', deviceId, timeRangeHours, seriesFingerprint],
    queryFn: ({ signal }) => {
      const now = new Date()
      const fromUtc = new Date(now.getTime() - timeRangeHours * 3600 * 1000).toISOString()
      const toUtc = now.toISOString()
      return apiClient.analytics.getChartData({
        fromUtc,
        toUtc,
        series: deviceProperties.map((p) => ({ deviceId: p.deviceId, metricName: p.metricName })),
      }, signal)
    },
    enabled: !!deviceId && enabled,
    staleTime: 60_000,
  })

  return {
    ct,
    timeZone,
    isResident,
    syncId,
    showMore,
    setShowMore,
    hiddenSeriesKeys,
    toggleSeries,
    propertiesPending,
    devicePending,
    allDeviceProperties,
    deviceProperties,
    withheldCount,
    enabled,
    residentNameByMetric,
    data,
    isLoading,
    isError,
  }
}

type DeviceHistory = ReturnType<typeof useDeviceHistory>
type HistoryData = NonNullable<DeviceHistory['data']>

function renderHistoryGate(h: DeviceHistory) {
  const { propertiesPending, isResident, devicePending, isLoading, enabled, allDeviceProperties, isError, data } = h
  if (propertiesPending || (isResident && devicePending) || isLoading) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: 200 }}>
        <CircularProgress size={32} aria-label={HISTORY_LOADING_LABEL} />
      </Box>
    )
  }

  if (!enabled) {
    const everythingWithheld = isResident && allDeviceProperties.length > 0
    return (
      <HistoryPlaceholder
        icon={ShowChartOutlined}
        heading={NO_HISTORY_HEADING}
        copy={
          everythingWithheld
            ? 'This device reports no readings that can be shown here.'
            : 'No historical data available for this device.'
        }
      />
    )
  }

  if (isError || !data) {
    return (
      <HistoryPlaceholder
        icon={ErrorOutlineOutlined}
        heading={HISTORY_UNAVAILABLE_HEADING}
        copy="Failed to load history chart."
        tone="error"
      />
    )
  }

  return null
}

function seriesDisplayName(h: DeviceHistory, series: HistoryData['series'][number]): string {
  return h.isResident
    ? h.residentNameByMetric.get(series.metricName) ?? ''
    : readableSeriesName(series.displayName, series.metricName) ?? formatCanonicalToken(series.metricName)
}

function resolveSeriesColors(ct: DeviceHistory['ct'], unitCharts: ReturnType<typeof planUnitCharts>) {
  const resolvedSeriesColors = new Map<string, string>()
  for (const chart of unitCharts) {
    const used: string[] = []
    chart.series.forEach((series, index) => {
      const color = ct.series[index] ?? pickMostDistantColor(used, ct.isDark)
      resolvedSeriesColors.set(series.key, color)
      used.push(color)
    })
  }
  return resolvedSeriesColors
}

function renderHistoryNotes(h: DeviceHistory, unrecorded: string[], everySeriesHidden: boolean) {
  const { isResident, withheldCount, deviceProperties, allDeviceProperties } = h
  return (
    <>
      {!isResident && withheldCount > 0 && (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
          {withheldSeriesCaption(deviceProperties.length, allDeviceProperties.length)}
        </Typography>
      )}
      {unrecorded.length > 0 && (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
          {`No readings in this window: ${unrecorded.join(', ')}.`}
        </Typography>
      )}
      {everySeriesHidden && (
        <HistoryPlaceholder
          icon={VisibilityOffOutlined}
          heading={EVERYTHING_HIDDEN_HEADING}
          copy={`Select a ${isResident ? 'reading' : 'metric'} in the legend below to show it again.`}
        />
      )}
    </>
  )
}

function renderHistoryChart(h: DeviceHistory, data: HistoryData, timeRangeHours: number) {
  const { ct, timeZone, isResident, syncId, showMore, setShowMore, hiddenSeriesKeys, toggleSeries } = h
  const plottedSeries = isResident
    ? data.series.filter((s) => h.residentNameByMetric.has(s.metricName))
    : data.series

  const plotted = plottedSeries.map((series) =>
    plotSeriesFromChart(series, {
      key: seriesKey(series),
      name: seriesDisplayName(h, series),
      unit: series.unit,
      rank: metricImportance(series.metricName),
    }),
  )

  if (!plotted.some(hasPlottableData)) {
    return (
      <HistoryPlaceholder
        icon={HistoryToggleOffOutlined}
        heading={NOTHING_RECORDED_HEADING}
        copy={`No data in the ${historyWindowPhrase(timeRangeHours)}.`}
      />
    )
  }

  const charted = plotted.filter(hasPlottableData)
  const unrecorded = isResident ? [] : plotted.filter((series) => !hasPlottableData(series)).map((series) => series.name)
  const unitCharts = planUnitCharts(charted)

  const resolvedSeriesColors = resolveSeriesColors(ct, unitCharts)

  const axis = buildTimeAxis(
    data.fromUtc,
    data.toUtc,
    plottedSeries.flatMap((series) => series.points.map((p) => p.bucket ?? '')),
    timeZone,
  )

  const visibleCharts = isResident && !showMore ? unitCharts.slice(0, 1) : unitCharts
  const hiddenChartCount = unitCharts.length - visibleCharts.length
  const lastPlotted = visibleCharts.findLastIndex((chart) => !(isResident && isSingleReading(chart, hiddenSeriesKeys)))
  const everySeriesHidden = charted.every((series) => hiddenSeriesKeys.has(series.key))
  const groupLabel = isResident ? 'Readings shown in this chart' : 'Series shown in this chart'

  const formatBucket = (bucket: string) => formatTimestamp(bucket, { variant: timeRangeHours <= 24 ? 'time' : 'absolute', fallback: '', timeZone })

  return (
    <Box sx={{ width: '100%', mt: 2 }}>
      {renderHistoryNotes(h, unrecorded, everySeriesHidden)}
      {visibleCharts.map((chart, index) => (
        <UnitHistoryChart
          key={chart.id}
          chart={chart}
          colors={resolvedSeriesColors}
          hidden={hiddenSeriesKeys}
          onToggle={toggleSeries}
          formatBucket={formatBucket}
          groupLabel={groupLabel}
          axis={axis}
          syncId={syncId}
          showTimeLabels={index === lastPlotted}
          height={unitCharts.length === 1 ? SOLO_CHART_HEIGHT : CHART_HEIGHT}
          singleReadingAsText={isResident}
        />
      ))}
      {isResident && unitCharts.length > 1 && (
        <Button
          size="small"
          onClick={() => setShowMore((open) => !open)}
          aria-expanded={showMore}
          endIcon={showMore ? <ExpandLessOutlined /> : <ExpandMoreOutlined />}
          sx={{ mt: 1 }}
        >
          {hiddenChartCount > 0 ? 'More readings' : 'Fewer readings'}
        </Button>
      )}
    </Box>
  )
}

export function DeviceHistoryChart({ deviceId, timeRangeHours = 24, surface = 'operator' }: Props) {
  const history = useDeviceHistory(deviceId, timeRangeHours, surface)

  const gate = renderHistoryGate(history)
  if (gate !== null || !history.data) return gate

  return renderHistoryChart(history, history.data, timeRangeHours)
}

const HISTORY_LOADING_LABEL = 'Loading history'

const NO_HISTORY_HEADING = 'No history'
const NOTHING_RECORDED_HEADING = 'Nothing recorded'
const HISTORY_UNAVAILABLE_HEADING = 'History unavailable'
const EVERYTHING_HIDDEN_HEADING = 'Nothing selected'

const CHART_HEIGHT = 100
const SOLO_CHART_HEIGHT = 140

function withheldSeriesCaption(shown: number, total: number): string {
  return `Showing ${shown} of ${pluralize(total, 'metric')}.`
}

function HistoryPlaceholder({
  icon: Icon,
  heading,
  copy,
  tone = 'text.secondary',
}: {
  icon: SvgIconComponent
  heading: string
  copy: string
  tone?: 'text.secondary' | 'error'
}) {
  return (
    <Box
      role={tone === 'error' ? 'alert' : 'status'}
      data-testid="device-history-placeholder"
      sx={{
        display: 'flex',
        flexDirection: 'column',
        alignItems: 'center',
        justifyContent: 'center',
        textAlign: 'center',
        gap: 0.5,
        height: 200,
        px: 2,
      }}
    >
      <Icon aria-hidden fontSize="large" sx={{ color: tone === 'error' ? 'error.main' : 'text.disabled' }} />
      <Typography variant="subtitle2" component="p" sx={{ fontWeight: 600 }}>
        {heading}
      </Typography>
      <Typography variant="body2" sx={{ color: tone === 'error' ? 'errorText.main' : 'text.secondary' }}>
        {copy}
      </Typography>
    </Box>
  )
}
