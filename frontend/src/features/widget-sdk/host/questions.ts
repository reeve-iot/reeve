import type { QueryClient } from '@tanstack/react-query'
import type { TariffPlanSummaryResponse, UtilityAggregationResponse } from '../../../contracts/generated/dashboards'
import type { GeofenceResponse, UserLocationResponse } from '../../../contracts/generated/home'
import type { AdminUser } from '../../../contracts/generated/identity'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { useAuthStore } from '../../auth/authStore'
import type { AnswerOf, LocationFix, Question, SeriesRef } from '../contract/questions'
import type { WidgetHost } from '../contract/sdk'

const ANALYTICS_STALE_MS = 60_000
const LOCATION_DISCOVERY_MS = 30_000
const HISTORY_PENDING_MS = 5_000
const HISTORY_PENDING_SLOW_MS = 60_000
const HISTORY_PENDING_FAST_ANSWERS = 24

export interface Viewer {
  userId: string | null
  displayName: string | null
  seesHousehold: boolean
  managesHome: boolean
}

export function viewerOf(user: { id: string; displayName: string | null; permissions: readonly string[] } | null): Viewer {
  const managesHome = user?.permissions.includes('home.manage') ?? false
  return {
    userId: user?.id ?? null,
    displayName: user?.displayName ?? null,
    seesHousehold: managesHome || (user?.permissions.includes('locations.view') ?? false),
    managesHome,
  }
}

interface Answered {
  state: { data?: unknown; dataUpdateCount: number }
}

export interface Source {
  queryKey: readonly unknown[]
  queryFn: (context: { signal: AbortSignal }) => Promise<unknown>
  enabled?: boolean
  staleTime?: number
  gcTime?: number
  retry?: false
  refetchInterval?: number | ((query: Answered) => number | false)
}

export interface Asking<A> {
  needs: Source | null
  names: Source | null
  main: (needed: unknown) => Source
  answer: (data: unknown, names: unknown) => A
}

function one<D, A = D>(main: Source, answer?: (data: D) => A): Asking<A> {
  return {
    needs: null,
    names: null,
    main: () => main,
    answer: (data) => (answer ? answer(data as D) : (data as A)),
  }
}

function slidingWindow(lastHours: number): { fromUtc: string; toUtc: string } {
  const now = new Date()
  return { fromUtc: new Date(now.getTime() - lastHours * 3600 * 1000).toISOString(), toUtc: now.toISOString() }
}

function seriesOf(series: readonly SeriesRef[]): SeriesRef[] {
  return series.map(({ deviceId, metricName }) => ({ deviceId, metricName }))
}

function locationFix(fix: UserLocationResponse, personName: string): LocationFix {
  const { userId, latitude, longitude, recordedAtUtc, deviceLabel, logicalDeviceId, deviceKind, reporterLabel } = fix
  return {
    userId,
    latitude,
    longitude,
    recordedAtUtc,
    deviceLabel,
    logicalDeviceId,
    deviceKind,
    reporterLabel,
    personName,
  }
}

function personName(viewer: Viewer, userId: string, roster: readonly AdminUser[] | undefined): string {
  if (viewer.seesHousehold) return roster?.find((user) => user.id === userId)?.displayName ?? userId
  return viewer.displayName ?? userId
}

function whileHistoryPending({ state }: Answered): number | false {
  if (!(state.data as UtilityAggregationResponse | undefined)?.historyPending) return false
  return state.dataUpdateCount <= HISTORY_PENDING_FAST_ANSWERS ? HISTORY_PENDING_MS : HISTORY_PENDING_SLOW_MS
}

function latestLocations(viewer: Viewer): Source {
  return viewer.seesHousehold
    ? { queryKey: queryKeys.locations.usersLatest, queryFn: () => apiClient.locations.getUsersLatest() }
    : { queryKey: queryKeys.locations.myDevicesLatest, queryFn: () => apiClient.locations.getMyDevicesLatest() }
}

function askLocations(viewer: Viewer): Asking<{ household: boolean; fixes: LocationFix[] }> {
  return {
    needs: null,
    names: viewer.managesHome ? { queryKey: queryKeys.users, queryFn: () => apiClient.admin.getUsers() } : null,
    main: () => latestLocations(viewer),
    answer: (data, roster) => ({
      household: viewer.seesHousehold,
      fixes: (data as UserLocationResponse[]).map((fix) =>
        locationFix(fix, personName(viewer, fix.userId, roster as AdminUser[] | undefined)),
      ),
    }),
  }
}

async function trailOf(read: () => Promise<UserLocationResponse[]>): Promise<UserLocationResponse[]> {
  try {
    return await read()
  } catch {
    return []
  }
}

function askLocationHistory(viewer: Viewer, lastHours: number): Asking<LocationFix[]> {
  return {
    needs: viewer.seesHousehold ? { ...latestLocations(viewer), refetchInterval: LOCATION_DISCOVERY_MS } : null,
    names: null,
    main: (latest) => {
      const userIds = [...new Set((latest as UserLocationResponse[] | undefined)?.map((fix) => fix.userId) ?? [])].sort((left, right) => left.localeCompare(right))
      return {
        queryKey: ['locations', 'history', userIds, lastHours],
        queryFn: async () => {
          if (!viewer.seesHousehold) return trailOf(() => apiClient.locations.getMyHistory(lastHours))
          const trails = await Promise.all(
            userIds.map((userId) => trailOf(() => apiClient.locations.getUserHistory(userId, lastHours))),
          )
          return trails.flat()
        },
        enabled: viewer.seesHousehold ? latest !== undefined : viewer.userId !== null,
      }
    },
    answer: (data) =>
      (data as UserLocationResponse[]).map((fix) => locationFix(fix, personName(viewer, fix.userId, undefined))),
  }
}

export function asking<Q extends Question>(question: Q, viewer: Viewer): Asking<AnswerOf<Q>>
export function asking(question: Question, viewer: Viewer): Asking<unknown> {
  switch (question.kind) {
    case 'history': {
      const { deviceId, key, range } = question
      return one({
        queryKey: ['widget-history', deviceId, key, range ?? null],
        queryFn: () => apiClient.devices.getHistory(deviceId, key, range),
        staleTime: 0,
        gcTime: 0,
        retry: false,
      })
    }
    case 'chart': {
      const series = seriesOf(question.series)
      return one({
        queryKey: queryKeys.analyticsChart(question.lastHours, series),
        queryFn: () => apiClient.analytics.getChartData({ ...slidingWindow(question.lastHours), series }),
        staleTime: ANALYTICS_STALE_MS,
      })
    }
    case 'statistics': {
      const series = seriesOf(question.series)
      const metrics = [...question.metrics]
      return one({
        queryKey: queryKeys.analyticsStatistics(question.lastHours, series, metrics),
        queryFn: () =>
          apiClient.analytics.getStatistics({ ...slidingWindow(question.lastHours), series, metrics }),
        staleTime: ANALYTICS_STALE_MS,
      })
    }
    case 'usage': {
      const { fromUtc, toUtc, utilityTypes, meterIds, tariffPlanId, granularity, groupBy, includeFixedCosts } = question
      const request = {
        utilityTypes,
        meterIds,
        deviceIds: null,
        locationIds: null,
        tariffPlanId,
        fromUtc,
        toUtc,
        granularity,
        groupBy,
        includeFixedCosts,
      }
      return one({
        queryKey: [...queryKeys.utility.aggregation, request],
        queryFn: ({ signal }) => apiClient.utility.aggregation.get(request, signal),
        refetchInterval: whileHistoryPending,
      })
    }
    case 'tariffs':
      return one(
        { queryKey: queryKeys.utility.tariffs, queryFn: ({ signal }) => apiClient.utility.tariffs.list(signal) },
        (plans: TariffPlanSummaryResponse[]) => plans.map(({ id, name, currency }) => ({ id, name, currency })),
      )
    case 'tariffPlan':
      return one(
        {
          queryKey: queryKeys.utility.tariff(question.planId),
          queryFn: ({ signal }) => apiClient.utility.tariffs.get(question.planId, signal),
          retry: false,
        },
        (plan: { billingPeriodStartDay: number }) => ({ billingPeriodStartDay: plan.billingPeriodStartDay }),
      )
    case 'locations':
      return askLocations(viewer)
    case 'locationHistory':
      return askLocationHistory(viewer, question.lastHours)
    case 'geofences':
      return one(
        { queryKey: queryKeys.geofences, queryFn: () => apiClient.geofences.list() },
        (geofences: GeofenceResponse[]) =>
          geofences.map(({ id, name, latitude, longitude, radiusMeters }) => ({
            id,
            name,
            latitude,
            longitude,
            radiusMeters,
          })),
      )
  }
}

export function createQuery(client: QueryClient): WidgetHost['query'] {
  return async <Q extends Question>(question: Q) => {
    const { needs, names, main, answer } = asking(question, viewerOf(useAuthStore.getState().user))
    const needed = needs ? await client.query(needs) : undefined
    const roster = names ? await client.query(names).catch(() => undefined) : undefined
    return answer(await client.query(main(needed)), roster)
  }
}
