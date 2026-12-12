import { formatCanonicalUnit, formatNumberValue, isMappedCanonicalUnit } from '../../../lib/formatNumber'
import { formatTimestamp } from '../../../lib/formatDate'
import type { ChartSeriesResult } from '../../../contracts/generated/dashboards'
import { seriesUnitSymbol } from './residentHistorySeries'
import { startOfDayInZone, zoneOffsetMs } from '../../utility/householdDays'

export interface AxisBounds {
  min?: number
  max?: number
}

export interface PlotPoint {
  bucket: string
  value: number
}

export interface PlotSeries {
  key: string
  name: string
  unit: string | null | undefined
  points: readonly PlotPoint[]
  carryIn?: PlotPoint
  use?: readonly PlotPoint[]
  rank?: number
  step?: boolean
  heldUntilMs?: number
}

type ChartResponseSeries = Pick<ChartSeriesResult, 'points' | 'interpolation' | 'carryIn' | 'heldUntilUtc' | 'use'>

export function plotSeriesFromChart(
  result: ChartResponseSeries,
  identity: Pick<PlotSeries, 'key' | 'name' | 'unit' | 'rank'>,
): PlotSeries {
  const points: PlotPoint[] = []
  for (const p of result.points) if (p.bucket && p.value != null) points.push({ bucket: p.bucket, value: p.value })
  const held = result.heldUntilUtc ? Date.parse(result.heldUntilUtc) : Number.NaN
  const heldUntilMs = Number.isNaN(held) ? undefined : held
  const carry = result.carryIn
  const carryAt = carry?.bucket ? Date.parse(carry.bucket) : Number.NaN
  const usable =
    carry?.bucket != null && carry.value != null && !Number.isNaN(carryAt) &&
    (points.length === 0 ? heldUntilMs != null && heldUntilMs > carryAt : carryAt < Date.parse(points[0].bucket))
  const use: PlotPoint[] | undefined = result.use
    ?.filter((p) => p.bucket && p.value != null)
    .map((p) => ({ bucket: p.bucket!, value: p.value }))
  return {
    ...identity,
    points,
    ...(usable && { carryIn: { bucket: carry.bucket!, value: carry.value! } }),
    ...(use && { use }),
    step: result.interpolation === 'step',
    heldUntilMs,
  }
}

export function seriesLine(series: Pick<PlotSeries, 'points' | 'carryIn'>): readonly PlotPoint[] {
  return series.carryIn ? [series.carryIn, ...series.points] : series.points
}

export interface UnitChart {
  id: string
  unit: string | null | undefined
  unitSymbol: string
  kind: 'level' | 'consumption'
  series: PlotSeries[]
}

const PERCENT_BOUNDS: AxisBounds = { min: 0, max: 100 }
const UNIT_BOUNDS: Record<string, AxisBounds> = {
  percent: PERCENT_BOUNDS,
  percent_relative_humidity: PERCENT_BOUNDS,
}

export function unitAxisBounds(unit: string | null | undefined): AxisBounds | undefined {
  return unit ? UNIT_BOUNDS[unit] : undefined
}

const MIN_SHARE_OF_RANGE = 0.2

function unitGroupKey(unit: string | null | undefined): string {
  return isMappedCanonicalUnit(unit) ? formatCanonicalUnit(unit) : `raw:${unit ?? ''}`
}

export function seriesDrawn(series: PlotSeries): PlotPoint[] {
  const drawn = [...seriesLine(series)]
  const end = drawn.at(-1)
  if (series.heldUntilMs != null && end && Date.parse(end.bucket) < series.heldUntilMs) {
    drawn.push({ bucket: new Date(series.heldUntilMs).toISOString(), value: end.value })
  }
  return drawn
}

function valueRange(series: PlotSeries): { min: number; max: number } | null {
  const line = seriesLine(series)
  if (line.length === 0) return null
  let min = Infinity
  let max = -Infinity
  for (const point of line) {
    if (point.value < min) min = point.value
    if (point.value > max) max = point.value
  }
  return { min, max }
}

function sharesOneScale(members: readonly PlotSeries[]): boolean {
  const ranges = members.map(valueRange).filter((r): r is { min: number; max: number } => r !== null)
  if (ranges.length < 2) return true
  const total = Math.max(...ranges.map((r) => r.max)) - Math.min(...ranges.map((r) => r.min))
  if (total === 0) return true
  return ranges.every((r) => r.max === r.min || (r.max - r.min) / total >= MIN_SHARE_OF_RANGE)
}

export interface PlanOptions {
  splitFlattened?: boolean
}

export function planUnitCharts(input: readonly PlotSeries[], options: PlanOptions = {}): UnitChart[] {
  const { splitFlattened = true } = options
  const prepared = input.map((series): { series: PlotSeries; kind: UnitChart['kind'] } => {
    if (!series.use) return { series, kind: 'level' }
    return { series: { ...series, carryIn: undefined, points: series.use, unit: 'watt_hour' }, kind: 'consumption' }
  })

  const groups: { id: string; key: string; kind: UnitChart['kind']; members: PlotSeries[] }[] = []
  for (const { series, kind } of prepared) {
    const key = `${kind}:${unitGroupKey(series.unit)}`
    const home = groups.find((g) => g.key === key && (!splitFlattened || sharesOneScale([...g.members, series])))
    if (home) home.members.push(series)
    else groups.push({ id: `${key}#${groups.length}`, key, kind, members: [series] })
  }

  const charts = groups.map((group): UnitChart => {
    const unit = group.members[0].unit
    if (group.kind === 'consumption' && unit === 'watt_hour') {
      const largest = Math.max(0, ...group.members.flatMap((s) => s.points.map((p) => Math.abs(p.value))))
      if (largest >= 1000) {
        const members = group.members.map((s) => ({
          ...s,
          unit: 'kilowatt_hour',
          points: s.points.map((p) => ({ ...p, value: p.value / 1000 })),
        }))
        return { id: group.id, unit: 'kilowatt_hour', unitSymbol: 'kWh', kind: group.kind, series: members }
      }
    }
    return { id: group.id, unit, unitSymbol: seriesUnitSymbol(unit), kind: group.kind, series: group.members }
  })

  const rank = (chart: UnitChart) => Math.min(...chart.series.map((s) => s.rank ?? 0))
  return charts.sort((a, b) => rank(a) - rank(b))
}

export function isSingleReading(chart: UnitChart, hidden: ReadonlySet<string>): boolean {
  const showing = chart.series.filter((s) => !hidden.has(s.key))
  const drawsLine = (s: PlotSeries) => seriesDrawn(s).length > 1
  return showing.some((s) => s.points.length > 0) && showing.every((s) => s.points.length <= 1 && !drawsLine(s))
}

export function hasPlottableData(series: PlotSeries): boolean {
  return seriesLine(series).length > 0
}

export function seriesLabel(name: string, chart: Pick<UnitChart, 'unitSymbol'>): string {
  return chart.unitSymbol ? `${name} (${chart.unitSymbol})` : name
}

export interface NiceAxis {
  domain: [number, number]
  ticks: number[]
}

const MAX_AXIS_INTERVALS = 4
const STEP_MANTISSAS: readonly number[] = [1, 2, 2.5, 5]
const round12 = (value: number) => Number(value.toPrecision(12))

const BOUND_TOLERANCE = 0.01

const AXIS_EPS = 1e-9

function boundCaps(min: number, max: number, bounds: AxisBounds | undefined) {
  const usable = bounds?.min === undefined || bounds.max === undefined || bounds.min < bounds.max
  const slack = (bound: number) => BOUND_TOLERANCE * Math.max(Math.abs(bound), 1)
  const capHigh = usable && bounds?.max !== undefined && max <= bounds.max + slack(bounds.max) ? bounds.max : undefined
  const capLow = usable && bounds?.min !== undefined && min >= bounds.min - slack(bounds.min) ? bounds.min : undefined
  return { capHigh, capLow }
}

function acceptsDecimals(candidate: number, decimals: number | undefined): boolean {
  if (decimals === undefined) return true
  const units = candidate * 10 ** decimals
  return !(units < 1 - AXIS_EPS || Math.abs(units - Math.round(units)) > AXIS_EPS)
}

function chooseAxisStep(low: number, high: number, decimals: number | undefined): number {
  let step = 0
  let exp = Math.floor(Math.log10((high - low) / MAX_AXIS_INTERVALS)) - 1
  while (step === 0) {
    for (const mantissa of STEP_MANTISSAS) {
      const candidate = mantissa * 10 ** exp
      if (!acceptsDecimals(candidate, decimals)) continue
      if (Math.ceil(high / candidate - AXIS_EPS) - Math.floor(low / candidate + AXIS_EPS) <= MAX_AXIS_INTERVALS) {
        step = candidate
        break
      }
    }
    exp++
  }
  return step
}

function capTicks(ticks: number[], topCap: number | undefined, bottomCap: number | undefined): void {
  if (topCap !== undefined && ticks.at(-1)! > topCap) {
    while (ticks.length > 1 && ticks.at(-1)! >= topCap) ticks.pop()
    ticks.push(topCap)
  }
  if (bottomCap !== undefined && ticks[0] < bottomCap) {
    while (ticks.length > 1 && ticks[0] <= bottomCap) ticks.shift()
    ticks.unshift(bottomCap)
  }
}

export function niceAxis(min: number, max: number, decimals?: number, bounds?: AxisBounds): NiceAxis {
  if (!Number.isFinite(min) || !Number.isFinite(max)) return niceAxis(0, 1, decimals, bounds)
  const { capHigh, capLow } = boundCaps(min, max, bounds)
  let low = min
  let high = max
  if (high - low === 0) {
    const half = Math.max(Math.abs(low) * 0.05, 0.5)
    low -= half
    high += half
  }
  const topCap = capHigh !== undefined && capHigh > low ? capHigh : undefined
  const bottomCap = capLow !== undefined && capLow < high ? capLow : undefined
  if (topCap !== undefined) high = Math.min(high, topCap)
  if (bottomCap !== undefined) low = Math.max(low, bottomCap)
  const step = chooseAxisStep(low, high, decimals)
  let first = Math.floor(low / step + AXIS_EPS)
  let last = Math.ceil(high / step - AXIS_EPS)
  if (min >= 0 && first < 0) first = 0
  if (max <= 0 && last > 0) last = 0
  if (last === first) last = first + 1
  const ticks = Array.from({ length: last - first + 1 }, (_, i) => round12((first + i) * step))
  capTicks(ticks, topCap, bottomCap)
  return { domain: [Math.min(ticks[0], min), Math.max(ticks.at(-1)!, max)], ticks }
}

const MINUTE_MS = 60_000
const HOUR_MS = 60 * MINUTE_MS
const DAY_MS = 24 * HOUR_MS
const TIME_STEPS_MS: readonly number[] = [
  5 * MINUTE_MS,
  10 * MINUTE_MS,
  15 * MINUTE_MS,
  30 * MINUTE_MS,
  HOUR_MS,
  2 * HOUR_MS,
  3 * HOUR_MS,
  6 * HOUR_MS,
  12 * HOUR_MS,
  DAY_MS,
  2 * DAY_MS,
  3 * DAY_MS,
  7 * DAY_MS,
  14 * DAY_MS,
]

export function timeWindow(
  fromUtc: string | null | undefined,
  toUtc: string | null | undefined,
  buckets: readonly string[],
): { fromMs: number; toMs: number } {
  const times = buckets.map((bucket) => Date.parse(bucket)).filter(Number.isFinite)
  const from = Date.parse(fromUtc ?? '')
  const to = Date.parse(toUtc ?? '')
  const fromMs = Math.min(...(Number.isFinite(from) ? [from] : []), ...times)
  const toMs = Math.max(...(Number.isFinite(to) ? [to] : []), ...times)
  if (!Number.isFinite(fromMs) || !Number.isFinite(toMs)) return { fromMs: 0, toMs: HOUR_MS }
  return toMs > fromMs ? { fromMs, toMs } : { fromMs, toMs: fromMs + HOUR_MS }
}

export function timeAxisTicks(
  fromMs: number,
  toMs: number,
  maxTicks = 5,
  timeZone?: string,
): { ticks: number[]; stepMs: number } {
  const offsetAtFrom = zoneOffsetMs(fromMs, timeZone)
  const instantOf = (wall: number, stepMs: number) => {
    if (stepMs >= DAY_MS) return startOfDayInZone(new Date(wall).toISOString().slice(0, 10), timeZone)?.getTime() ?? wall - offsetAtFrom
    if (stepMs >= HOUR_MS) return wall - zoneOffsetMs(wall - zoneOffsetMs(wall, timeZone), timeZone)
    return wall - offsetAtFrom
  }
  const alignedTicks = (stepMs: number) => {
    const ticks: number[] = []
    for (let wall = Math.ceil((fromMs + offsetAtFrom) / stepMs) * stepMs; ; wall += stepMs) {
      const t = instantOf(wall, stepMs)
      if (t > toMs) break
      if (t >= fromMs && t > (ticks.at(-1) ?? -Infinity)) ticks.push(t)
    }
    return ticks
  }
  for (const stepMs of TIME_STEPS_MS) {
    const ticks = alignedTicks(stepMs)
    if (ticks.length <= maxTicks) return { ticks: ticks.length >= 2 ? ticks : [fromMs, toMs], stepMs }
  }
  const stepMs = TIME_STEPS_MS.at(-1)!
  return { ticks: alignedTicks(stepMs).slice(-maxTicks), stepMs }
}

export interface TimeAxis {
  fromMs: number
  toMs: number
  ticks: number[]
  formatTick: (ms: number) => string
  formatPoint: (ms: number) => string
}

export function buildTimeAxis(
  fromUtc: string | null | undefined,
  toUtc: string | null | undefined,
  buckets: readonly string[],
  timeZone?: string,
): TimeAxis {
  const { fromMs, toMs } = timeWindow(fromUtc, toUtc, buckets)
  const { ticks, stepMs } = timeAxisTicks(fromMs, toMs, undefined, timeZone)
  const formatTick = (ms: number) => formatTimestamp(ms, { variant: stepMs >= DAY_MS ? 'day' : 'time', timeZone })
  const formatPoint = (ms: number) => formatTimestamp(ms, { variant: 'absolute', fallback: '', timeZone })
  return { fromMs, toMs, ticks, formatTick, formatPoint }
}

export function formatAxisValue(value: number, chart: Pick<UnitChart, 'unit'>): string {
  return formatNumberValue(value, chart.unit)
}

export function formatChartValue(value: number, chart: Pick<UnitChart, 'unit' | 'unitSymbol'>): string {
  const number = formatAxisValue(value, chart)
  if (chart.unitSymbol === '') return number
  return chart.unitSymbol === '°' ? `${number}°` : `${number}\u00a0${chart.unitSymbol}`
}
