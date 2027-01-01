import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import Tabs from '@mui/material/Tabs'
import Tab from '@mui/material/Tab'
import IconButton from '@mui/material/IconButton'
import KeyboardArrowDownIcon from '@mui/icons-material/KeyboardArrowDown'
import KeyboardArrowUpIcon from '@mui/icons-material/KeyboardArrowUp'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Grid from '@mui/material/Grid'
import Alert from '@mui/material/Alert'
import { LineChart, Line, BarChart, Bar, XAxis, YAxis, CartesianGrid, Tooltip, ResponsiveContainer } from 'recharts'
import { useChartTheme } from './chartTheme'
import { apiClient } from '../../../lib/api'
import { formatCanonicalUnit, formatMoney, formatNumberValue, formatRatioPercent, roundRatioPercent } from '../../../lib/formatNumber'
import {
  type UtilityWidget as UtilityWidgetType,
} from '../types'
import type {
  UtilityAggregationResponse,
  UtilityAggregationRow,
  UtilityType,
  UtilityGranularity,
  UtilityGroupBy,
} from '../../../contracts/generated/dashboards'
import { formatTimestamp } from '../../../lib/formatDate'
import { useInheritedUtilityCurrency, utilityCurrencyOverride } from './utilityCurrency'
import { queryKeys } from '../../../lib/queryKeys'
import { usableTimeZone } from '../../home/startGreeting'
import { addDays, dayInZone, startOfDayInZone } from '../../utility/householdDays'
import { buildTimeAxis } from '../../devices/components/historyChartPlan'
import { shortfallSentence } from '../../energy/countedSentences'

interface UtilityWidgetProps {
  widget: UtilityWidgetType
}

function fmtCost(amount: number, currency: string | null): string {
  return formatMoney(amount, currency)
}

function changeColor(deltaPercent: number | null): string {
  const rounded = deltaPercent === null ? 0 : roundRatioPercent(deltaPercent)
  return rounded > 0 ? 'errorText.main' : rounded < 0 ? 'successText.main' : 'text.primary'
}

function monthDay(day: string, monthsLater: number, dayOfMonth: number): string {
  const [year, month] = day.split('-').map(Number)
  const shifted = new Date(Date.UTC(year, month - 1 + monthsLater, dayOfMonth))
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${shifted.getUTCFullYear()}-${pad(shifted.getUTCMonth() + 1)}-${pad(shifted.getUTCDate())}`
}

function calculatePeriodDates(
  now: Date,
  periodMode: 'month' | 'billingCycle',
  billingCycleDay: number | undefined,
  timeZone: string,
): { start: Date; end: Date; periodEnd: Date; prevStart: Date; prevEnd: Date } {
  const today = dayInZone(now, timeZone)
  const cycleDay = periodMode === 'billingCycle' ? Math.max(1, Math.min(28, billingCycleDay ?? 1)) : 1
  const thisMonths = monthDay(today, 0, cycleDay)
  const startDay = thisMonths > today ? monthDay(today, -1, cycleDay) : thisMonths
  const midnight = (day: string) => startOfDayInZone(day, timeZone) ?? now

  const start = midnight(startDay)
  return {
    start,
    end: new Date(midnight(addDays(today, 1)).getTime() - 1),
    periodEnd: midnight(monthDay(startDay, 1, cycleDay)),
    prevStart: midnight(monthDay(startDay, -1, cycleDay)),
    prevEnd: start,
  }
}

function linearProjection(points: Array<{ x: number; y: number }>): { fn: (x: number) => number; slope: number } {
  if (points.length < 2) {
    return { fn: () => 0, slope: 0 }
  }

  const n = points.length
  const sumX = points.reduce((s, p) => s + p.x, 0)
  const sumY = points.reduce((s, p) => s + p.y, 0)
  const sumXY = points.reduce((s, p) => s + p.x * p.y, 0)
  const sumX2 = points.reduce((s, p) => s + p.x * p.x, 0)

  const denominator = n * sumX2 - sumX * sumX
  if (denominator === 0) {
    return { fn: () => sumY / n, slope: 0 }
  }

  const slope = (n * sumXY - sumX * sumY) / denominator
  const intercept = (sumY - slope * sumX) / n

  return { fn: (x: number) => slope * x + intercept, slope }
}

function nextBucketStart(bucket: Date, granularity: string, timeZone: string): Date {
  if (granularity === 'Hour') return new Date(bucket.getTime() + 3_600_000)
  const day = dayInZone(bucket, timeZone)
  const next = granularity === 'Day' ? addDays(day, 1)
    : granularity === 'Week' ? addDays(day, 7)
    : monthDay(day, 1, Number(day.slice(8, 10)))
  return startOfDayInZone(next, timeZone) ?? new Date(bucket.getTime() + 86_400_000)
}

function projectEndOfPeriod(
  timeSeries: Array<{ bucket: string | null; usage: number; estimatedCost: number }>,
  currentTotal: number,
  remainingFixedCost: number,
  periodEnd: Date,
  now: Date,
  granularity: string,
  timeZone: string,
): { projectedCost: number; projectionLine: Array<{ bucket: string; actual: number | null; projected: number }> } {
  const validSeries = (timeSeries ?? []).filter(
    (p): p is { bucket: string; usage: number; estimatedCost: number } => p.bucket !== null,
  )
  const step = (bucket: Date) => nextBucketStart(bucket, granularity, timeZone)
  const closed = validSeries.filter((p) => step(new Date(p.bucket)).getTime() <= now.getTime())

  if (validSeries.length === 0 || closed.length < 2) {
    return { projectedCost: currentTotal + remainingFixedCost, projectionLine: [] }
  }

  const lastBucket = new Date(validSeries.at(-1)!.bucket)
  const { fn: projectionFn } = linearProjection(closed.map((p, i) => ({ x: i, y: p.estimatedCost })))

  const projectionLine: Array<{ bucket: string; actual: number | null; projected: number }> = validSeries.map((p, i) => ({
    bucket: p.bucket,
    actual: p.estimatedCost,
    projected: Math.max(0, projectionFn(i)),
  }))

  const maxChartPoints = validSeries.length + 400
  let projectedCost = currentTotal + remainingFixedCost
  validSeries.forEach((p, i) => {
    if (step(new Date(p.bucket)).getTime() > now.getTime()) {
      projectedCost += Math.max(0, projectionFn(i) - p.estimatedCost)
    }
  })
  for (let futureIdx = validSeries.length, future = step(lastBucket); future.getTime() < periodEnd.getTime(); futureIdx++, future = step(future)) {
    const projected = Math.max(0, projectionFn(futureIdx))
    projectedCost += projected
    if (projectionLine.length < maxChartPoints) {
      projectionLine.push({ bucket: future.toISOString(), actual: null, projected })
    }
  }

  return { projectedCost, projectionLine }
}

const HISTORY_PENDING_REFETCH_MS = 5_000
const HISTORY_PENDING_SLOW_REFETCH_MS = 60_000
const HISTORY_PENDING_FAST_ANSWERS = 24

function refetchWhileHistoryPending(
  query: { state: { data?: UtilityAggregationResponse; dataUpdateCount: number } },
): number | false {
  if (!query.state.data?.historyPending) return false
  return query.state.dataUpdateCount <= HISTORY_PENDING_FAST_ANSWERS
    ? HISTORY_PENDING_REFETCH_MS
    : HISTORY_PENDING_SLOW_REFETCH_MS
}

function totalCost(data: UtilityAggregationResponse): number {
  return data.estimatedTotalCost ?? data.rows.reduce((sum, row) => sum + row.estimatedTotalCost, 0)
}

function isAnyPeriodLoading(
  periodKnown: boolean,
  currentLoading: boolean,
  comparisonLoading: boolean,
  restLoading: boolean,
): boolean {
  return !periodKnown || currentLoading || comparisonLoading || restLoading
}

function deltaPercentOf(currentCost: number, prevCost: number): number | null {
  return prevCost > 0 ? ((currentCost - prevCost) / prevCost) * 100 : null
}

function restFixedCostOf(restOfPeriodData: UtilityAggregationResponse | undefined): number {
  return restOfPeriodData ? restOfPeriodData.rows.reduce((sum, row) => sum + row.estimatedFixedCost, 0) : 0
}

export function UtilityWidget({ widget }: UtilityWidgetProps) {
  const [view, setView] = useState<'table' | 'chart' | 'dashboard'>('dashboard')
  const [metric, setMetric] = useState<'usage' | 'cost'>('cost')

  const homeQuery = useQuery({
    queryKey: queryKeys.home,
    queryFn: ({ signal }) => apiClient.home.get(signal),
    retry: false,
  })
  const followsPlan = widget.periodMode === 'billingCycle' && widget.tariffPlanId !== null
  const planQuery = useQuery({
    queryKey: queryKeys.utility.tariff(widget.tariffPlanId ?? ''),
    queryFn: ({ signal }) => apiClient.utility.tariffs.get(widget.tariffPlanId ?? '', signal),
    enabled: followsPlan,
    retry: false,
  })
  const periodKnown = !homeQuery.isPending && (!followsPlan || !planQuery.isPending)
  const homeZone = usableTimeZone(homeQuery.data?.timeZoneId) ?? 'UTC'
  const planStartDay = followsPlan ? planQuery.data?.billingPeriodStartDay : undefined
  const now = new Date()
  const { start: periodStart, end: todayEnd, periodEnd, prevStart: prevPeriodStart, prevEnd: prevPeriodEnd } =
    calculatePeriodDates(now, widget.periodMode, planStartDay ?? widget.billingCycleDay, homeZone)

  const { data: currentPeriodData, isLoading: currentLoading } = useQuery({
    queryKey: [
      ...queryKeys.utility.aggregation, widget.id, 'current',
      periodStart.toISOString(), todayEnd.toISOString(),
      widget.meterIds, widget.tariffPlanId, widget.utilityTypes,
      widget.granularity, widget.groupBy, widget.multiMeter, widget.includeFixedCosts,
    ],
    queryFn: ({ signal }) => apiClient.utility.aggregation.get({
      utilityTypes: widget.utilityTypes as UtilityType[],
      meterIds: widget.meterIds,
      deviceIds: null,
      locationIds: null,
      tariffPlanId: widget.tariffPlanId,
      fromUtc: periodStart.toISOString(),
      toUtc: todayEnd.toISOString(),
      granularity: widget.granularity as UtilityGranularity,
      groupBy: widget.multiMeter ? 'UtilityType' : (widget.groupBy as UtilityGroupBy),
      includeFixedCosts: widget.includeFixedCosts,
    }, signal),
    enabled: periodKnown,
    refetchInterval: refetchWhileHistoryPending,
  })

  const restStart = new Date(todayEnd.getTime() + 1)
  const needsRestFixedCost = widget.showProjection && widget.includeFixedCosts && widget.tariffPlanId !== null
    && restStart.getTime() < periodEnd.getTime()
  const { data: restOfPeriodData, isLoading: restLoading } = useQuery({
    queryKey: [
      ...queryKeys.utility.aggregation, widget.id, 'rest',
      restStart.toISOString(), periodEnd.toISOString(),
      widget.meterIds, widget.tariffPlanId, widget.utilityTypes, widget.multiMeter,
    ],
    queryFn: ({ signal }) => apiClient.utility.aggregation.get({
      utilityTypes: widget.utilityTypes as UtilityType[],
      meterIds: widget.meterIds,
      deviceIds: null,
      locationIds: null,
      tariffPlanId: widget.tariffPlanId,
      fromUtc: restStart.toISOString(),
      toUtc: periodEnd.toISOString(),
      granularity: 'BillingPeriod',
      groupBy: 'UtilityType',
      includeFixedCosts: true,
    }, signal),
    enabled: periodKnown && needsRestFixedCost,
    refetchInterval: refetchWhileHistoryPending,
  })

  const { data: prevPeriodData, isLoading: prevLoading } = useQuery({
    queryKey: [
      ...queryKeys.utility.aggregation, widget.id, 'prev',
      prevPeriodStart.toISOString(), prevPeriodEnd.toISOString(),
      widget.meterIds, widget.tariffPlanId, widget.utilityTypes,
      widget.granularity, widget.groupBy, widget.multiMeter, widget.includeFixedCosts,
    ],
    queryFn: ({ signal }) => apiClient.utility.aggregation.get({
      utilityTypes: widget.utilityTypes as UtilityType[],
      meterIds: widget.meterIds,
      deviceIds: null,
      locationIds: null,
      tariffPlanId: widget.tariffPlanId,
      fromUtc: prevPeriodStart.toISOString(),
      toUtc: prevPeriodEnd.toISOString(),
      granularity: widget.granularity as UtilityGranularity,
      groupBy: widget.multiMeter ? 'UtilityType' : (widget.groupBy as UtilityGroupBy),
      includeFixedCosts: widget.includeFixedCosts,
    }, signal),
    enabled: periodKnown && widget.showComparison,
    refetchInterval: refetchWhileHistoryPending,
  })

  const isLoading = isAnyPeriodLoading(periodKnown, currentLoading, widget.showComparison && prevLoading, needsRestFixedCost && restLoading)
  const inherited = useInheritedUtilityCurrency(widget.tariffPlanId)
  const currency = utilityCurrencyOverride(widget.currency, inherited.code, inherited.loading) ?? inherited.code

  if (isLoading) return <Box sx={{ p: 2 }}>Loading utility data...</Box>
  if (!currentPeriodData || currentPeriodData.rows.length === 0) return <Box sx={{ p: 2 }}>No data available.</Box>

  const { basis, silentMeters } = currentPeriodData.scope
  const homeShortfall = basis == null ? null : shortfallSentence(basis, silentMeters ?? [])
  const currentCost = totalCost(currentPeriodData)
  const prevCost = prevPeriodData ? totalCost(prevPeriodData) : 0
  const deltaPercent = deltaPercentOf(currentCost, prevCost)

  const { projectedCost, projectionLine } = widget.showProjection
    ? projectEndOfPeriod(
      currentPeriodData.timeSeries,
      currentCost,
      restFixedCostOf(restOfPeriodData),
      periodEnd,
      now,
      widget.granularity,
      homeZone,
    )
    : { projectedCost: currentCost, projectionLine: [] }

  const isBudgetExceeded = widget.budgetLimit !== null && projectedCost > widget.budgetLimit

  return (
    <Box data-testid="utility-widget" sx={{ height: '100%', display: 'flex', flexDirection: 'column' }}>
      <Box sx={{ px: 2, pt: 1, display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <Tabs data-testid="utility-view-tabs" value={view} onChange={(_, v) => setView(v)} sx={{ minHeight: 32 }}>
          <Tab label="Dashboard" value="dashboard" sx={{ py: 0.5, minHeight: 32, fontSize: '0.75rem' }} />
          <Tab label="Table" value="table" sx={{ py: 0.5, minHeight: 32, fontSize: '0.75rem' }} />
          <Tab label="Chart" value="chart" sx={{ py: 0.5, minHeight: 32, fontSize: '0.75rem' }} />
        </Tabs>
        {view === 'chart' && (
          <Tabs data-testid="utility-metric-tabs" value={metric} onChange={(_, v) => setMetric(v)} sx={{ minHeight: 32 }}>
            <Tab label="Usage" value="usage" sx={{ py: 0.5, minHeight: 32, fontSize: '0.75rem' }} />
            <Tab label="Cost" value="cost" sx={{ py: 0.5, minHeight: 32, fontSize: '0.75rem' }} />
          </Tabs>
        )}
      </Box>

      <Box sx={{ flex: 1, overflow: 'auto', p: 1 }}>
        {view === 'dashboard' && (
          <UtilityDashboard
            currentCost={currentCost}
            projectedCost={projectedCost}
            prevCost={prevCost}
            deltaPercent={deltaPercent}
            rows={currentPeriodData.rows}
            budgetLimit={widget.budgetLimit}
            isBudgetExceeded={isBudgetExceeded}
            showProjection={widget.showProjection}
            showComparison={widget.showComparison}
            projectionLine={projectionLine}
            groupBy={widget.multiMeter ? 'UtilityType' : (widget.groupBy as UtilityGroupBy)}
            granularity={widget.granularity}
            currency={currency}
            homeZone={homeZone}
          />
        )}
        {view === 'table' && (
          <UtilityTable
            rows={currentPeriodData.rows}
            displayMode={widget.displayMode}
            currency={currency}
            hasTariff={widget.tariffPlanId !== null}
          />
        )}
        {view === 'chart' && <UtilityChart rows={currentPeriodData.rows} metric={metric} currency={currency} />}
      </Box>

      {currentPeriodData.scope.coveragePercentage !== null && currentPeriodData.scope.coveragePercentage < 100 && (
        <Box sx={{ px: 2, py: 0.5, bgcolor: 'warning.light', color: 'warning.contrastText' }}>
          <Typography variant="caption" sx={{ fontWeight: 700 }}>
            Partial coverage: {formatRatioPercent(currentPeriodData.scope.coveragePercentage)}
          </Typography>
          <Typography variant="caption" sx={{ display: 'block' }}>
            Sub-meters measure this share of the main meter&apos;s use; the rest is not metered separately.
          </Typography>
        </Box>
      )}

      {homeShortfall !== null && (
        <Typography
          data-testid="utility-widget-home-basis"
          variant="caption"
          component="p"
          color="textSecondary"
          sx={{ px: 2, py: 0.5 }}
        >
          {homeShortfall}
        </Typography>
      )}
    </Box>
  )
}

interface UtilityDashboardProps {
  currentCost: number
  projectedCost: number
  prevCost: number
  deltaPercent: number | null
  rows: UtilityAggregationRow[]
  budgetLimit: number | null
  isBudgetExceeded: boolean
  showProjection: boolean
  showComparison: boolean
  projectionLine: Array<{ bucket: string; actual: number | null; projected: number }>
  groupBy: UtilityGroupBy
  granularity: string
  currency: string | null
  homeZone: string
}

const BREAKDOWN_HEADINGS: Record<UtilityGroupBy, string> = {
  UtilityType: 'Breakdown by utility type',
  Room: 'Breakdown by room',
  Device: 'Breakdown by device',
  Meter: 'Breakdown by meter',
}

function UtilityDashboard({
  currentCost,
  projectedCost,
  prevCost,
  deltaPercent,
  rows,
  budgetLimit,
  isBudgetExceeded,
  showProjection,
  showComparison,
  projectionLine,
  groupBy,
  granularity,
  homeZone,
  currency,
}: UtilityDashboardProps) {
  const ct = useChartTheme()
  const fmt = (amount: number) => fmtCost(amount, currency)
  const projectionRows = projectionLine.map((point) => ({ ...point, t: Date.parse(point.bucket) }))
  const projectionAxis = buildTimeAxis(null, null, projectionLine.map((point) => point.bucket), homeZone)
  const formatBucketLabel = (ms: number) =>
    granularity === 'Hour'
      ? projectionAxis.formatPoint(ms)
      : formatTimestamp(ms, { variant: 'date', timeZone: homeZone, fallback: '' })

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2 }}>
      {isBudgetExceeded && (
        <Alert severity="error" sx={{ m: 1 }}>
          Projected spending ({fmt(projectedCost)}) exceeds budget ({fmt(budgetLimit ?? 0)})
        </Alert>
      )}

      <Grid container spacing={2} sx={{ px: 1 }}>
        <Grid size={{ xs: 6, sm: 3 }}>
          <Card>
            <CardContent sx={{ py: 1.5 }}>
              <Typography color="textSecondary" variant="caption">
                Current period
              </Typography>
              <Typography variant="h6" sx={{ fontWeight: 700 }}>
                {fmt(currentCost)}
              </Typography>
            </CardContent>
          </Card>
        </Grid>

        {showProjection && (
          <Grid size={{ xs: 6, sm: 3 }}>
            <Card>
              <CardContent sx={{ py: 1.5 }}>
                <Typography color="textSecondary" variant="caption">
                  Projected
                </Typography>
                <Typography variant="h6" sx={{ fontWeight: 700, color: isBudgetExceeded ? 'errorText.main' : 'inherit' }}>
                  {fmt(projectedCost)}
                </Typography>
              </CardContent>
            </Card>
          </Grid>
        )}

        {showComparison && (
          <Grid size={{ xs: 6, sm: 3 }}>
            <Card>
              <CardContent sx={{ py: 1.5 }}>
                <Typography color="textSecondary" variant="caption">
                  Previous period
                </Typography>
                <Typography variant="h6" sx={{ fontWeight: 700 }}>
                  {fmt(prevCost)}
                </Typography>
              </CardContent>
            </Card>
          </Grid>
        )}

        {showComparison && (
          <Grid size={{ xs: 6, sm: 3 }}>
            <Card>
              <CardContent sx={{ py: 1.5 }}>
                <Typography color="textSecondary" variant="caption">
                  Change
                </Typography>
                <Typography variant="h6" sx={{ fontWeight: 700, color: changeColor(deltaPercent) }}>
                  {deltaPercent === null ? '—' : formatRatioPercent(deltaPercent, { signed: true })}
                </Typography>
              </CardContent>
            </Card>
          </Grid>
        )}
      </Grid>

      {showProjection && projectionLine.length > 0 && (
        <Box sx={{ px: 1, height: 200 }}>
          <ResponsiveContainer width="100%" height="100%">
            <LineChart data={projectionRows}>
              <CartesianGrid strokeDasharray="3 3" stroke={ct.grid} />
              <XAxis
                type="number"
                scale="time"
                dataKey="t"
                domain={[projectionAxis.fromMs, projectionAxis.toMs]}
                ticks={projectionAxis.ticks}
                tick={{ fill: ct.axisTick, fontSize: 11 }}
                tickFormatter={(t) => projectionAxis.formatTick(Number(t))}
              />
              <YAxis tick={{ fill: ct.axisTick }} tickFormatter={(value: number) => formatNumberValue(value)} />
              <Tooltip
                contentStyle={ct.tooltip}
                labelFormatter={(label) => formatBucketLabel(Number(label))}
                formatter={(value) => fmt(value as number)}
              />
              <Line type="monotone" dataKey="actual" name="Actual" stroke={ct.series[0]} connectNulls />
              <Line type="monotone" dataKey="projected" name="Projected" stroke={ct.series[1]} strokeDasharray="5 5" connectNulls={false} />
            </LineChart>
          </ResponsiveContainer>
        </Box>
      )}

      {rows.length > 0 && (
        <Box sx={{ px: 1 }}>
          <Typography variant="subtitle2" sx={{ mb: 1, fontWeight: 600 }}>
            {BREAKDOWN_HEADINGS[groupBy] ?? 'Breakdown'}
          </Typography>
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell sx={{ fontWeight: 700, fontSize: '0.75rem' }}>Item</TableCell>
                <TableCell align="right" sx={{ fontWeight: 700, fontSize: '0.75rem' }}>
                  Cost
                </TableCell>
                <TableCell align="right" sx={{ fontWeight: 700, fontSize: '0.75rem' }}>
                  %
                </TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {rows.map((row) => (
                <TableRow key={row.groupKey}>
                  <TableCell sx={{ fontSize: '0.75rem' }}>{row.displayName}</TableCell>
                  <TableCell align="right" sx={{ fontSize: '0.75rem' }}>
                    {fmt(row.estimatedTotalCost)}
                  </TableCell>
                  <TableCell align="right" sx={{ fontSize: '0.75rem' }}>
                    {formatRatioPercent(row.sharePercentage)}
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </Box>
      )}
    </Box>
  )
}

function UtilityTable({ rows, displayMode, currency, hasTariff }: { rows: UtilityAggregationRow[], displayMode: 'usage' | 'cost' | 'both', currency: string | null, hasTariff: boolean }) {
  return (
    <Table size="small">
      <TableHead>
        <TableRow>
          <TableCell sx={{ width: 40 }} />
          <TableCell sx={{ fontWeight: 700, fontSize: '0.75rem' }}>Item</TableCell>
          {(displayMode === 'usage' || displayMode === 'both') && (
            <TableCell align="right" sx={{ fontWeight: 700, fontSize: '0.75rem' }}>Usage</TableCell>
          )}
          {(displayMode === 'cost' || displayMode === 'both') && (
            <TableCell align="right" sx={{ fontWeight: 700, fontSize: '0.75rem' }}>
              {hasTariff ? 'Cost' : 'No tariff plan selected'}
            </TableCell>
          )}
          <TableCell align="right" sx={{ fontWeight: 700, fontSize: '0.75rem' }}>Share</TableCell>
        </TableRow>
      </TableHead>
      <TableBody>
        {rows.map((row) => (
          <Row key={row.groupKey} row={row} displayMode={displayMode} level={0} currency={currency} hasTariff={hasTariff} />
        ))}
      </TableBody>
    </Table>
  )
}

function Row({ row, displayMode, level, currency, hasTariff }: { row: UtilityAggregationRow, displayMode: 'usage' | 'cost' | 'both', level: number, currency: string | null, hasTariff: boolean }) {
  const [open, setOpen] = useState(false)
  const hasChildren = row.children && row.children.length > 0

  return (
    <>
      <TableRow sx={{ '& > *': { borderBottom: 'unset' } }}>
        <TableCell sx={{ py: 0.5, px: 1 }}>
          {hasChildren && (
            <IconButton
              size="small"
              onClick={() => setOpen(!open)}
              aria-label={`${open ? 'Collapse' : 'Expand'} ${row.displayName}`}
              aria-expanded={open}
            >
              {open ? <KeyboardArrowUpIcon fontSize="small" /> : <KeyboardArrowDownIcon fontSize="small" />}
            </IconButton>
          )}
        </TableCell>
        <TableCell sx={{ fontSize: '0.75rem', pl: level * 2 + 1 }}>
          <Typography variant="body2" sx={{ fontSize: '0.75rem', fontWeight: level === 0 ? 600 : 400 }}>
            {row.displayName}
            {row.qualityWarnings.length > 0 && (
              <Typography
                component="span"
                variant="caption"
                color="warningText"
                sx={{ ml: 0.5, cursor: 'help' }}
                title={row.qualityWarnings.join(' ')}
                aria-label={row.qualityWarnings.join(' ')}
              >
                ⚠
              </Typography>
            )}
          </Typography>
        </TableCell>
        {(displayMode === 'usage' || displayMode === 'both') && (
          <TableCell align="right" sx={{ fontSize: '0.75rem' }}>
            {formatNumberValue(row.usage, row.normalizedUnit)} <Typography variant="caption" sx={{ fontSize: '0.65rem' }}>{formatCanonicalUnit(row.normalizedUnit)}</Typography>
          </TableCell>
        )}
        {(displayMode === 'cost' || displayMode === 'both') && (
          <TableCell align="right" sx={{ fontSize: '0.75rem', fontWeight: 600 }}>
            {hasTariff ? fmtCost(row.estimatedTotalCost, currency) : <Typography variant="caption" color="textDisabled">—</Typography>}
          </TableCell>
        )}
        <TableCell align="right" sx={{ fontSize: '0.75rem' }}>
          {formatRatioPercent(row.sharePercentage)}
        </TableCell>
      </TableRow>
      {hasChildren && open && row.children!.map((child) => (
        <Row key={child.groupKey} row={child} displayMode={displayMode} level={level + 1} currency={currency} hasTariff={hasTariff} />
      ))}
    </>
  )
}

function UtilityChart({ rows, metric, currency }: { rows: UtilityAggregationRow[], metric: 'usage' | 'cost', currency: string | null }) {
  const ct = useChartTheme()
  const data = rows.map(r => ({
    name: r.displayName,
    unit: r.normalizedUnit,
    value: metric === 'usage' ? r.usage : r.estimatedTotalCost,
  })).sort((a, b) => b.value - a.value)

  return (
    <Box sx={{ width: '100%', height: 200 }}>
      <ResponsiveContainer>
        <BarChart data={data} layout="vertical" margin={{ left: 40, right: 20 }}>
          <CartesianGrid strokeDasharray="3 3" stroke={ct.grid} horizontal={false} />
          <XAxis type="number" hide tick={{ fill: ct.axisTick }} />
          <YAxis dataKey="name" type="category" width={100} fontSize={10} tick={{ fill: ct.axisTick }} />
          <Tooltip
            contentStyle={{ ...ct.tooltip, fontSize: 12 }}
            formatter={(value, _name, item) => value
              ? [metric === 'usage' ? formatNumberValue(value as number, item.payload?.unit as string) : fmtCost(value as number, currency), metric === 'usage' ? 'Usage' : 'Cost']
              : []}
          />
          <Bar dataKey="value" fill={ct.series[0]} radius={[0, 4, 4, 0]} />
        </BarChart>
      </ResponsiveContainer>
    </Box>
  )
}
