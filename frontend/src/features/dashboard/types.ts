import type { UtilityGranularity, UtilityGroupBy } from '../../contracts/generated/dashboards'

export type ContainerLayout = 'leaf' | 'rows' | 'columns'

export interface Container {
  id: string
  layout: ContainerLayout
  sizes: number[]
  children: Container[]
  widgets: Widget[]
  flow?: 'grid'
}

export type WidgetType = 'device' | 'text' | 'clock' | 'statCard' | 'image' | 'link' | 'historicalChart' | 'statisticsTable' | 'map' | 'camera' | 'utility' | 'scene' | 'weather' | 'room' | 'helperBoolean' | 'helperNumber' | 'helperCounter' | 'custom'

export type TimeRangeHours = 1 | 6 | 24 | 168 | 720

export type StatMetric = 'min' | 'max' | 'avg' | 'median' | 'stddev' | 'count' | 'sum' | 'first' | 'last' | 'range' | 'p95'

export const UTILITY_GRANULARITY_LABELS: Record<UtilityGranularity, string> = {
  Hour: 'Hour',
  Day: 'Day',
  Week: 'Week',
  Month: 'Month',
  BillingPeriod: 'Billing period',
}

export const UTILITY_GROUP_BY_LABELS: Record<UtilityGroupBy, string> = {
  UtilityType: 'Utility type',
  Room: 'Room',
  Device: 'Device',
  Meter: 'Meter',
}

export const STAT_METRIC_LABELS: Record<StatMetric, string> = {
  min: 'Min',
  max: 'Max',
  avg: 'Avg',
  median: 'Median',
  stddev: 'Std dev',
  count: 'Count',
  sum: 'Sum',
  first: 'First',
  last: 'Last',
  range: 'Range',
  p95: 'P95',
}

export const TIME_RANGE_LABELS: Record<TimeRangeHours, string> = {
  1: 'Last 1 hour',
  6: 'Last 6 hours',
  24: 'Last 24 hours',
  168: 'Last 7 days',
  720: 'Last 30 days',
}

export interface ChartSeriesConfig {
  id: string
  deviceId: string
  metricName: string
  color: string | null
}

interface WidgetBase {
  id: string
  type: WidgetType
  label: string | null
}

export interface DeviceWidget extends WidgetBase {
  type: 'device'
  deviceId: string
  hiddenCapabilities: string[]
}

export interface TextWidget extends WidgetBase {
  type: 'text'
  content: string
  fontSize: 'small' | 'medium' | 'large'
  fontStyle: 'normal' | 'bold' | 'italic'
}

export interface ClockWidget extends WidgetBase {
  type: 'clock'
  format: 'digital' | 'analog'
  timezone: string | null
}

export interface StatCardWidget extends WidgetBase {
  type: 'statCard'
  title: string
  value: string
  subtitle: string
}

export interface ImageWidget extends WidgetBase {
  type: 'image'
  url: string
}

export interface LinkWidget extends WidgetBase {
  type: 'link'
  href: string
  external: boolean
}

export interface HistoricalChartWidget extends WidgetBase {
  type: 'historicalChart'
  timeRangeHours: TimeRangeHours
  series: ChartSeriesConfig[]
}

export interface StatisticsTableWidget extends WidgetBase {
  type: 'statisticsTable'
  timeRangeHours: TimeRangeHours
  series: ChartSeriesConfig[]
  metrics: StatMetric[]
}

export interface MapWidget extends WidgetBase {
  type: 'map'
  centerLat: number
  centerLng: number
  zoom: number
  showLocations: boolean
  showGeofences: boolean
  historyHours: number
  tileUrl: string | null
  tileAttribution: string | null
}

export type StreamType = 'snapshot' | 'mjpeg' | 'hls'

export type CameraSource = 'url' | 'device'

export interface CameraEntry {
  id: string
  label: string
  source?: CameraSource
  url: string
  streamType: StreamType
  refreshIntervalSeconds: number
  deviceId?: string
}

export interface CameraWidget extends WidgetBase {
  type: 'camera'
  cameras?: CameraEntry[]
  gridColumns?: number
}

export interface UtilityWidget extends WidgetBase {
  type: 'utility'
  utilityTypes: string[]
  meterIds: string[] | null
  tariffPlanId: string | null
  granularity: string
  groupBy: string
  displayMode: 'usage' | 'cost' | 'both'
  includeFixedCosts: boolean
  periodMode: 'month' | 'billingCycle'
  billingCycleDay: number
  currency?: string
  showProjection: boolean
  showComparison: boolean
  multiMeter: boolean
  budgetLimit: number | null
}

export interface SceneWidget extends WidgetBase {
  type: 'scene'
  sceneId: string
}

export interface WeatherWidget extends WidgetBase {
  type: 'weather'
  latitude: number
  longitude: number
  units: 'metric' | 'imperial'
}

export interface RoomSummaryWidget extends WidgetBase {
  type: 'room'
  roomId: string
}

export interface CustomWidget extends WidgetBase {
  type: 'custom'
  config: Record<string, unknown>
  dataBindings: Record<string, unknown>
  installationId?: string | null
  repositoryId?: string | null
  catalogWidgetId?: string | null
}

export interface HelperBooleanWidget extends WidgetBase {
  type: 'helperBoolean'
  helperId: string
}

export interface HelperNumberWidget extends WidgetBase {
  type: 'helperNumber'
  helperId: string
}

export interface HelperCounterWidget extends WidgetBase {
  type: 'helperCounter'
  helperId: string
}

export type Widget =
  | DeviceWidget | TextWidget | ClockWidget
  | StatCardWidget | ImageWidget | LinkWidget
  | HistoricalChartWidget | StatisticsTableWidget
  | MapWidget | CameraWidget | UtilityWidget
  | SceneWidget | WeatherWidget | RoomSummaryWidget
  | HelperBooleanWidget | HelperNumberWidget | HelperCounterWidget
  | CustomWidget

export interface DashboardDefinition {
  version: 1
  rootContainer: Container
}
