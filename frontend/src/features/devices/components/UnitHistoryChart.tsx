import {
  LineChart,
  Line,
  XAxis,
  YAxis,
  CartesianGrid,
  Tooltip,
  ResponsiveContainer,
  ReferenceDot,
} from 'recharts'
import Box from '@mui/material/Box'
import ButtonBase from '@mui/material/ButtonBase'
import Typography from '@mui/material/Typography'
import { useChartTheme } from '../../dashboard/widgets/chartTheme'
import { unitFractionDigits } from '../../../lib/formatNumber'
import {
  formatAxisValue,
  formatChartValue,
  hasPlottableData,
  isSingleReading,
  niceAxis,
  seriesLabel,
  seriesLine,
  seriesDrawn,
  unitAxisBounds,
  type TimeAxis,
  type UnitChart,
} from './historyChartPlan'

interface Props {
  chart: UnitChart
  colors: ReadonlyMap<string, string>
  hidden: ReadonlySet<string>
  onToggle: (key: string) => void
  formatBucket: (bucket: string) => string
  groupLabel: string
  axis: TimeAxis
  syncId: string
  showTimeLabels: boolean
  height?: number
  aspect?: number
  singleReadingAsText?: boolean
}

const TIME_LABEL_HEIGHT = 22

export function UnitHistoryChart({
  chart,
  colors,
  hidden,
  onToggle,
  formatBucket,
  groupLabel,
  axis,
  syncId,
  showTimeLabels,
  height = 100,
  aspect,
  singleReadingAsText = false,
}: Props) {
  const ct = useChartTheme()
  const showing = chart.series.filter((s) => !hidden.has(s.key))
  const hasPoints = showing.some(hasPlottableData)
  const colorOf = (key: string) => colors.get(key) ?? ct.series[0]

  const entries = chart.series.map((series) => ({
    key: series.key,
    label: seriesLabel(series.name, chart),
    color: colorOf(series.key),
    hidden: hidden.has(series.key),
  }))

  if (singleReadingAsText && isSingleReading(chart, hidden)) {
    return (
      <Box data-testid="device-history-single-reading" sx={{ width: '100%', mt: 1.5 }}>
        {showing.flatMap((series) =>
          series.points.map((point) => (
            <Typography key={series.key} variant="body2" color="textSecondary">
              {`${series.name}: ${formatChartValue(point.value, chart)} at ${formatBucket(point.bucket)}`}
            </Typography>
          )),
        )}
      </Box>
    )
  }

  const rowsByTime = new Map<number, Record<string, number>>()
  const carriedTimes = new Set(chart.series.flatMap((s) => (s.carryIn ? [Date.parse(s.carryIn.bucket)] : [])))
  const lines = chart.series.map((series) => {
    const drawn = seriesDrawn(series)
    for (const point of drawn) {
      const t = Date.parse(point.bucket)
      const row = rowsByTime.get(t) ?? { t }
      row[series.key] = point.value
      rowsByTime.set(t, row)
    }
    const stopsEarly = series.heldUntilMs != null && axis.toMs - series.heldUntilMs > (axis.toMs - axis.fromMs) * 0.02
    const tail = (series.step || stopsEarly) && drawn.length > 1 ? drawn[drawn.length - 1] : undefined
    return { series, key: series.key, single: drawn.length === 1, tail }
  })
  const rows = [...rowsByTime.values()].sort((a, b) => a.t - b.t)
  const values = showing.flatMap((s) => seriesLine(s).map((p) => p.value))
  const yAxis = niceAxis(
    Math.min(...values),
    Math.max(...values),
    unitFractionDigits(chart.unit, Math.max(...values.map(Math.abs))),
    unitAxisBounds(chart.unit),
  )

  return (
    <Box data-testid="device-history-unit-chart" sx={{ width: '100%', mt: 1.5 }}>
      <SeriesLegend entries={entries} onToggle={onToggle} groupLabel={groupLabel} />
      {chart.kind === 'consumption' && (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
          Used since the previous reading
        </Typography>
      )}
      {showing.length > 0 && !hasPoints && (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
          Not enough data in this window.
        </Typography>
      )}
      {hasPoints && (
        <Box sx={{ width: '100%', height: aspect ? undefined : height + (showTimeLabels ? TIME_LABEL_HEIGHT : 0) }}>
          <ResponsiveContainer width="100%" height={aspect ? undefined : '100%'} aspect={aspect}>
            <LineChart
              data={rows}
              syncId={syncId}
              syncMethod="value"
              margin={{ top: 6, right: 12, left: 0, bottom: showTimeLabels ? 0 : 6 }}
            >
              <CartesianGrid strokeDasharray="3 3" stroke={ct.grid} />
              <XAxis
                type="number"
                scale="time"
                dataKey="t"
                domain={[axis.fromMs, axis.toMs]}
                ticks={axis.ticks}
                allowDataOverflow
                hide={!showTimeLabels}
                height={TIME_LABEL_HEIGHT}
                tickFormatter={(t) => axis.formatTick(Number(t))}
                tick={{ fill: ct.axisTick, fontSize: 11 }}
              />
              <YAxis
                width={48}
                tick={{ fill: ct.axisTick, fontSize: 11 }}
                domain={yAxis.domain}
                ticks={yAxis.ticks}
                interval={0}
                tickFormatter={(tick) => formatAxisValue(Number(tick), chart)}
              />
              <Tooltip
                contentStyle={ct.tooltip}
                labelFormatter={(label) =>
                  carriedTimes.has(Number(label)) ? 'Before this window' : axis.formatPoint(Number(label))
                }
                formatter={(value, name) => [
                  typeof value === 'number' ? formatChartValue(value, chart) : String(value),
                  String(name),
                ]}
              />
              {lines.map(({ series, key, single }) => (
                <Line
                  key={key}
                  type={series.step ? 'stepAfter' : 'monotone'}
                  dataKey={key}
                  name={seriesLabel(series.name, chart)}
                  stroke={colorOf(series.key)}
                  dot={single ? { r: 3 } : false}
                  strokeWidth={2}
                  connectNulls
                  hide={hidden.has(series.key)}
                />
              ))}
              {lines.map(({ series, key, tail }) =>
                tail && !hidden.has(series.key) ? (
                  <ReferenceDot key={`${key}-now`} x={Date.parse(tail.bucket)} y={tail.value} r={3} fill={colorOf(series.key)} stroke="none" />
                ) : null,
              )}
            </LineChart>
          </ResponsiveContainer>
        </Box>
      )}
    </Box>
  )
}

function SeriesLegend({
  entries,
  onToggle,
  groupLabel,
}: {
  entries: { key: string; label: string; color: string; hidden: boolean }[]
  onToggle: (key: string) => void
  groupLabel: string
}) {
  return (
    <Box
      role="group"
      aria-label={groupLabel}
      data-testid="device-history-legend"
      sx={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 1 }}
    >
      {entries.map((entry) => (
        <ButtonBase
          key={entry.key}
          onClick={() => onToggle(entry.key)}
          aria-pressed={!entry.hidden}
          sx={{
            display: 'flex',
            alignItems: 'center',
            gap: 0.75,
            px: 0.75,
            py: 0.25,
            borderRadius: 1,
            opacity: entry.hidden ? 0.5 : 1,
            '&:hover': { bgcolor: 'action.hover' },
          }}
        >
          <Box
            aria-hidden
            sx={{
              width: 10,
              height: 10,
              flexShrink: 0,
              borderRadius: '2px',
              backgroundColor: entry.color,
            }}
          />
          <Typography
            variant="caption"
            sx={{
              color: entry.hidden ? 'text.disabled' : 'text.primary',
              textDecoration: entry.hidden ? 'line-through' : 'none',
            }}
          >
            {entry.label}
          </Typography>
        </ButtonBase>
      ))}
    </Box>
  )
}
