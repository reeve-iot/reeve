import type {
  HistoricalChartResponse,
  StatisticsResponse,
  UtilityAggregationRequest,
  UtilityAggregationResponse,
} from '../../../contracts/generated/dashboards'
import type { DeviceHistoryResponse } from '../../../contracts/generated/devices'
import type { UserLocationResponse } from '../../../contracts/generated/home'

export interface SeriesRef {
  deviceId: string
  metricName: string
}

export type Question =
  | { kind: 'history'; deviceId: string; key?: string; range?: { fromUtc?: string; toUtc?: string; limit?: number } }
  | { kind: 'chart'; lastHours: number; series: readonly SeriesRef[] }
  | { kind: 'statistics'; lastHours: number; series: readonly SeriesRef[]; metrics: readonly string[] }
  | ({ kind: 'usage' } & Pick<
      UtilityAggregationRequest,
      | 'fromUtc'
      | 'toUtc'
      | 'utilityTypes'
      | 'meterIds'
      | 'tariffPlanId'
      | 'granularity'
      | 'groupBy'
      | 'includeFixedCosts'
    >)
  | { kind: 'tariffs' }
  | { kind: 'tariffPlan'; planId: string }
  | { kind: 'locations' }
  | { kind: 'locationHistory'; lastHours: number }
  | { kind: 'geofences' }

export type LocationFix = Pick<
  UserLocationResponse,
  | 'userId'
  | 'latitude'
  | 'longitude'
  | 'recordedAtUtc'
  | 'deviceLabel'
  | 'logicalDeviceId'
  | 'deviceKind'
  | 'reporterLabel'
> & { personName: string }

export interface TariffView {
  id: string
  name: string
  currency: string
}

export interface GeofenceView {
  id: string
  name: string
  latitude: number
  longitude: number
  radiusMeters: number
}

interface Answers {
  history: DeviceHistoryResponse
  chart: HistoricalChartResponse
  statistics: StatisticsResponse
  usage: UtilityAggregationResponse
  tariffs: TariffView[]
  tariffPlan: { billingPeriodStartDay: number }
  locations: { household: boolean; fixes: LocationFix[] }
  locationHistory: LocationFix[]
  geofences: GeofenceView[]
}

export type AnswerOf<Q extends Question> = Answers[Q['kind']]
