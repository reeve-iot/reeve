import { cloneElement, isValidElement, type ReactNode } from 'react'
import { screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { UtilityWidget } from './UtilityWidget'
import { apiClient } from '../../../lib/api'
import { formatTimestamp } from '../../../lib/formatDate'
import { startOfDayInZone } from '../../utility/householdDays'
import { formatMoney } from '../../../lib/formatNumber'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import type { UtilityWidget as UtilityWidgetConfig } from '../types'
import type { UtilityAggregationResponse } from '../../../contracts/generated/dashboards'
import type { HomeResponse } from '../../../contracts/generated/home'

vi.mock('recharts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('recharts')>()
  return {
    ...actual,
    ResponsiveContainer: ({ children }: { children: ReactNode }) =>
      isValidElement<{ width?: number; height?: number }>(children) ? cloneElement(children, { width: 800, height: 200 }) : null,
  }
})

const HOME_ZONE = 'Pacific/Kiritimati'
const FIRST_BUCKET = '2026-04-30T12:00:00Z'

const AGGREGATION: UtilityAggregationResponse = {
  fromUtc: '2026-04-30T10:00:00Z',
  toUtc: '2026-05-06T09:59:59Z',
  rows: [
    {
      groupKey: 'electricity',
      displayName: 'Electricity',
      utilityType: 'Electricity',
      usage: 30,
      normalizedUnit: 'kWh',
      estimatedVariableCost: 30,
      estimatedFixedCost: 0,
      estimatedTotalCost: 30,
      sharePercentage: 100,
      qualityWarnings: [],
      children: null,
    },
  ],
  scope: { scopeKind: 'WholeHome', mainMeterUsage: 30, sumOfChildrenUsage: null, unassignedUsage: null, coveragePercentage: 100 },
  timeSeries: [
    { bucket: FIRST_BUCKET, usage: 10, estimatedCost: 10 },
    { bucket: '2026-05-01T12:00:00Z', usage: 10, estimatedCost: 10 },
    { bucket: '2026-05-02T12:00:00Z', usage: 10, estimatedCost: 10 },
  ],
}

const HOME: HomeResponse = {
  id: '33333333-3333-3333-3333-333333333333',
  name: 'Home',
  latitude: 0,
  longitude: 0,
  radiusMeters: 100,
  timeZoneId: HOME_ZONE,
  createdAtUtc: '2026-01-01T00:00:00Z',
  currency: 'EUR',
}

const WIDGET: UtilityWidgetConfig = {
  id: 'widget-1',
  type: 'utility',
  label: null,
  utilityTypes: ['Electricity'],
  meterIds: null,
  tariffPlanId: null,
  granularity: 'Day',
  groupBy: 'UtilityType',
  displayMode: 'both',
  includeFixedCosts: true,
  periodMode: 'month',
  billingCycleDay: 1,
  currency: 'EUR',
  showProjection: true,
  showComparison: false,
  multiMeter: false,
  budgetLimit: null,
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-05-05T12:00:00Z'))
  queryClient.clear()
  vi.spyOn(apiClient.utility.aggregation, 'get').mockResolvedValue(AGGREGATION)
  vi.spyOn(apiClient.home, 'get').mockResolvedValue(HOME)
})

afterEach(() => {
  vi.useRealTimers()
  vi.restoreAllMocks()
})

describe('UtilityWidget projection chart', () => {
  it('labels each axis day once, in the home time zone', async () => {
    const hourly = Array.from({ length: 72 }, (_, h) => ({
      bucket: new Date(Date.parse('2026-04-30T10:00:00Z') + h * 3_600_000).toISOString(), usage: 1, estimatedCost: 1,
    }))
    vi.spyOn(apiClient.utility.aggregation, 'get').mockResolvedValue({ ...AGGREGATION, timeSeries: hourly })

    const { container } = render(<UtilityWidget widget={{ ...WIDGET, granularity: 'Hour' }} />)

    await screen.findByText('Projected')
    const dayLabels = () =>
      [...container.querySelectorAll('.recharts-cartesian-axis-tick-value')]
        .map((tick) => tick.textContent ?? '')
        .filter((text) => /^[A-Z][a-z]{2} \d{1,2}$/.test(text))
    await vi.waitFor(() => expect(dayLabels().length).toBeGreaterThan(1))
    const labels = dayLabels()
    expect(new Set(labels).size).toBe(labels.length)
    const homeMidnight = startOfDayInZone('2026-05-07', HOME_ZONE)!
    expect(labels).toContain(formatTimestamp(homeMidnight, { variant: 'day', timeZone: HOME_ZONE }))
  })

  it('projects the cost of the rest of the month at the trend of its days so far', async () => {
    render(<UtilityWidget widget={WIDGET} />)

    expect(await screen.findByText(formatMoney(30 + 28 * 10, 'EUR'))).toBeInTheDocument()
  })

  it('adds the fixed cost of the rest of the billing period to the projection', async () => {
    const planId = '44444444-4444-4444-4444-444444444444'
    const soFar = { ...AGGREGATION.rows[0], estimatedFixedCost: 5, estimatedTotalCost: 35 }
    const rest = { ...AGGREGATION.rows[0], usage: 0, estimatedVariableCost: 0, estimatedFixedCost: 26, estimatedTotalCost: 26 }
    vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue([])
    const aggregation = vi.spyOn(apiClient.utility.aggregation, 'get').mockImplementation(async (request) =>
      request.fromUtc === '2026-05-06T10:00:00.000Z'
        ? { ...AGGREGATION, rows: [rest], timeSeries: [] }
        : { ...AGGREGATION, rows: [soFar] })

    render(<UtilityWidget widget={{ ...WIDGET, tariffPlanId: planId }} />)

    expect(await screen.findByText(formatMoney(35 + 26 + 28 * 10, 'EUR'))).toBeInTheDocument()
    expect(aggregation).toHaveBeenCalledWith(
      expect.objectContaining({ fromUtc: '2026-05-06T10:00:00.000Z', toUtc: '2026-05-31T10:00:00.000Z', includeFixedCosts: true }),
      expect.anything())
  })

  it('starts a billing-cycle period on the tariff plan\'s billing day, not on the widget\'s own day', async () => {
    const planId = '44444444-4444-4444-4444-444444444444'
    vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.utility.tariffs, 'get').mockResolvedValue({
      id: planId,
      name: 'Plan',
      utilityType: 'Electricity',
      currency: 'EUR',
      validFrom: null,
      validTo: null,
      billingPeriodStartDay: 15,
      mode: 'SimpleComponents',
      variables: [],
      formula: null,
      components: [],
      createdAtUtc: '2026-01-01T00:00:00Z',
      updatedAtUtc: '2026-01-01T00:00:00Z',
    })
    const aggregation = vi.spyOn(apiClient.utility.aggregation, 'get')

    render(<UtilityWidget widget={{ ...WIDGET, tariffPlanId: planId, periodMode: 'billingCycle', billingCycleDay: 1 }} />)

    await vi.waitFor(() => expect(aggregation).toHaveBeenCalled())
    expect(aggregation.mock.calls.map(([request]) => request.fromUtc)).toContain('2026-04-14T10:00:00.000Z')
    expect(aggregation.mock.calls.map(([request]) => request.fromUtc)).not.toContain('2026-04-30T10:00:00.000Z')
  })

  it('fits the trend without today\'s open bucket and counts that bucket at the trend', async () => {
    vi.spyOn(apiClient.utility.aggregation, 'get').mockResolvedValue({
      ...AGGREGATION,
      rows: [{ ...AGGREGATION.rows[0], estimatedVariableCost: 31, estimatedTotalCost: 31 }],
      timeSeries: [...AGGREGATION.timeSeries, { bucket: '2026-05-05T10:00:00Z', usage: 1, estimatedCost: 1 }],
    })

    render(<UtilityWidget widget={WIDGET} />)

    expect(await screen.findByText(formatMoney(31 + (10 - 1) + 25 * 10, 'EUR'))).toBeInTheDocument()
  })

  it('projects the hours left today at the trend', async () => {
    const hour = (h: number) => new Date(Date.UTC(2026, 4, 5, 10 + h)).toISOString()
    const today = Array.from({ length: 24 }, (_, h) => ({
      bucket: hour(h), usage: 0, estimatedCost: h < 2 ? 1 : h === 2 ? 0.5 : 0,
    }))
    vi.spyOn(apiClient.utility.aggregation, 'get').mockResolvedValue({
      ...AGGREGATION,
      rows: [{ ...AGGREGATION.rows[0], estimatedVariableCost: 2.5, estimatedTotalCost: 2.5 }],
      timeSeries: today,
    })

    render(<UtilityWidget widget={{ ...WIDGET, granularity: 'Hour' }} />)

    expect(await screen.findByText(formatMoney(2.5 + 0.5 + 21 + 25 * 24, 'EUR'))).toBeInTheDocument()
  })

  it('steps daily buckets by the calendar day across the autumn clock change', async () => {
    vi.setSystemTime(new Date('2026-10-10T12:00:00Z'))
    const days = Array.from({ length: 9 }, (_, i) => ({
      bucket: new Date(Date.UTC(2026, 8, 30 + i, 22)).toISOString(), usage: 10, estimatedCost: 10,
    }))
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({ ...HOME, timeZoneId: 'Europe/Warsaw' })
    vi.spyOn(apiClient.utility.aggregation, 'get').mockResolvedValue({
      ...AGGREGATION,
      rows: [{ ...AGGREGATION.rows[0], estimatedVariableCost: 90, estimatedTotalCost: 90 }],
      timeSeries: days,
    })

    render(<UtilityWidget widget={WIDGET} />)

    expect(await screen.findByText(formatMoney(90 + 22 * 10, 'EUR'))).toBeInTheDocument()
  })
})
