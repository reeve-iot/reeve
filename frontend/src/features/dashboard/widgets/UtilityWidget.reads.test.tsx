import { act, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { UtilityWidget } from './UtilityWidget'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { render } from '../../../test/render'
import { formatMoney } from '../../../lib/formatNumber'
import type { UtilityWidget as UtilityWidgetConfig } from '../types'
import type { UtilityAggregationResponse } from '../../../contracts/generated/dashboards'
import type { HomeResponse } from '../../../contracts/generated/home'

const PLAN_ID = '2825538d-fe8d-4872-9bb5-c55ee961f5b9'

const AGGREGATION: UtilityAggregationResponse = {
  fromUtc: '2026-05-01T00:00:00Z',
  toUtc: '2026-05-15T23:59:59Z',
  rows: [
    {
      groupKey: 'electricity',
      displayName: 'Electricity',
      utilityType: 'Electricity',
      usage: 10,
      normalizedUnit: 'kWh',
      estimatedVariableCost: 12,
      estimatedFixedCost: 0,
      estimatedTotalCost: 12,
      sharePercentage: 100,
      qualityWarnings: [],
      children: null,
    },
  ],
  scope: { scopeKind: 'WholeHome', mainMeterUsage: 10, sumOfChildrenUsage: null, unassignedUsage: null, coveragePercentage: 100 },
  timeSeries: [],
}

const HOME: HomeResponse = {
  id: '33333333-3333-3333-3333-333333333333',
  name: 'Home',
  latitude: 0,
  longitude: 0,
  radiusMeters: 100,
  timeZoneId: 'Europe/Warsaw',
  createdAtUtc: '2026-01-01T00:00:00Z',
  currency: 'EUR',
}

const WIDGET: UtilityWidgetConfig = {
  id: 'widget-1',
  type: 'utility',
  label: null,
  utilityTypes: ['Electricity'],
  meterIds: ['meter-1'],
  tariffPlanId: null,
  granularity: 'Day',
  groupBy: 'Meter',
  displayMode: 'both',
  includeFixedCosts: false,
  periodMode: 'month',
  billingCycleDay: 7,
  currency: 'EUR',
  showProjection: false,
  showComparison: false,
  multiMeter: false,
  budgetLimit: null,
}

const request = (fromUtc: string, toUtc: string) => ({
  utilityTypes: ['Electricity'],
  meterIds: ['meter-1'],
  deviceIds: null,
  locationIds: null,
  tariffPlanId: null,
  fromUtc,
  toUtc,
  granularity: 'Day',
  groupBy: 'Meter',
  includeFixedCosts: false,
})

const passTime = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms))
const answered = () => passTime(10)

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-05-15T12:00:00Z'))
})

afterEach(() => {
  vi.useRealTimers()
  vi.restoreAllMocks()
})

const usage = () => vi.spyOn(apiClient.utility.aggregation, 'get').mockResolvedValue(AGGREGATION)
const home = () => vi.spyOn(apiClient.home, 'get').mockResolvedValue(HOME)

describe('UtilityWidget reads', () => {
  it('says it is loading and asks for no usage until it knows the home', async () => {
    const get = usage()
    let fail!: (error: Error) => void
    vi.spyOn(apiClient.home, 'get').mockReturnValue(new Promise((_, reject) => { fail = reject }))
    render(<UtilityWidget widget={WIDGET} />)
    await answered()

    expect(screen.getByText('Loading utility data...')).toBeInTheDocument()
    expect(get).not.toHaveBeenCalled()

    fail(new Error('down'))
    await answered()
    await answered()

    expect(get.mock.calls.map(([asked]) => asked)).toEqual([
      request('2026-05-01T00:00:00.000Z', '2026-05-15T23:59:59.999Z'),
    ])
    expect(screen.getByText('Current period')).toBeInTheDocument()
  })

  it('asks for the previous month only when it compares', async () => {
    home()
    const get = usage()
    render(<UtilityWidget widget={{ ...WIDGET, showComparison: true }} />)
    await answered()
    await answered()

    expect(get.mock.calls.map(([asked]) => asked)).toEqual([
      request('2026-04-30T22:00:00.000Z', '2026-05-15T21:59:59.999Z'),
      request('2026-03-31T22:00:00.000Z', '2026-04-30T22:00:00.000Z'),
    ])
  })

  it('falls back to the billing day of the widget, asking once, when the plan cannot be read', async () => {
    home()
    const get = usage()
    vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue([])
    const plan = vi.spyOn(apiClient.utility.tariffs, 'get').mockRejectedValue(new Error('down'))
    render(<UtilityWidget widget={{ ...WIDGET, tariffPlanId: PLAN_ID, periodMode: 'billingCycle' }} />)
    await answered()
    await answered()
    await passTime(60_000)

    expect(plan).toHaveBeenCalledTimes(1)
    expect(get.mock.calls.map(([asked]) => asked.fromUtc)).toEqual(['2026-05-06T22:00:00.000Z'])
  })

  it('says there is no data when the usage cannot be read', async () => {
    home()
    vi.spyOn(apiClient.utility.aggregation, 'get').mockRejectedValue(new Error('down'))
    render(<UtilityWidget widget={WIDGET} />)
    await answered()
    await answered()

    expect(screen.getByText('No data available.')).toBeInTheDocument()
  })

  it('reads again when the utility figures are invalidated and keeps them when that fails', async () => {
    home()
    const get = usage()
    render(<UtilityWidget widget={WIDGET} />)
    await answered()
    await answered()
    expect(screen.getAllByText(formatMoney(12, 'EUR')).length).toBeGreaterThan(0)

    get.mockRejectedValue(new Error('down'))
    await act(async () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.utility.aggregation })
    })
    await answered()

    expect(get).toHaveBeenCalledTimes(2)
    expect(screen.getAllByText(formatMoney(12, 'EUR')).length).toBeGreaterThan(0)
  })

  it('asks once for two widgets that ask the same', async () => {
    home()
    const get = usage()
    const plans = vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue([])
    const priced = { ...WIDGET, tariffPlanId: PLAN_ID }
    render(
      <>
        <UtilityWidget widget={priced} />
        <UtilityWidget widget={{ ...priced, id: 'widget-2', budgetLimit: 100 }} />
      </>,
    )
    await answered()
    await answered()

    expect(screen.getAllByTestId('utility-widget')).toHaveLength(2)
    expect(get).toHaveBeenCalledTimes(1)
    expect(plans).toHaveBeenCalledTimes(1)
  })

  it('does not apply a stored USD while the tariffs are still being read', async () => {
    home()
    usage()
    vi.spyOn(apiClient.utility.tariffs, 'list').mockReturnValue(new Promise(() => {}))
    render(<UtilityWidget widget={{ ...WIDGET, tariffPlanId: PLAN_ID, currency: 'USD' }} />)
    await answered()
    await answered()

    expect(screen.queryAllByText(formatMoney(12, 'USD'))).toHaveLength(0)
    expect(screen.getAllByText(formatMoney(12, null)).length).toBeGreaterThan(0)
  })
})
