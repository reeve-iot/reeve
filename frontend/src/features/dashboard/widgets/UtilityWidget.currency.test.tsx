import { screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { UtilityWidget } from './UtilityWidget'
import { currencyFieldNote, utilityCurrencyOverride } from './utilityCurrency'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import type { UtilityWidget as UtilityWidgetConfig } from '../types'
import type { UtilityAggregationResponse } from '../../../contracts/generated/dashboards'
import type { HomeResponse } from '../../../contracts/generated/home'

const PLAN_ID = '2825538d-fe8d-4872-9bb5-c55ee961f5b9'

const AGGREGATION: UtilityAggregationResponse = {
  fromUtc: '2026-05-01T00:00:00Z',
  toUtc: '2026-05-31T23:59:59Z',
  rows: [
    {
      groupKey: 'electricity',
      displayName: 'Electricity',
      utilityType: 'Electricity',
      usage: 100,
      normalizedUnit: 'kWh',
      estimatedVariableCost: 100,
      estimatedFixedCost: 17.43,
      estimatedTotalCost: 117.43,
      sharePercentage: 100,
      qualityWarnings: [],
      children: null,
    },
  ],
  scope: {
    scopeKind: 'WholeHome',
    mainMeterUsage: 100,
    sumOfChildrenUsage: null,
    unassignedUsage: null,
    coveragePercentage: 100,
  },
  timeSeries: [],
}

const HOME: HomeResponse = {
  id: '33333333-3333-3333-3333-333333333333',
  name: 'Home',
  latitude: 52.2,
  longitude: 21,
  radiusMeters: 100,
  timeZoneId: 'Europe/Warsaw',
  createdAtUtc: '2026-01-01T00:00:00Z',
  currency: 'EUR',
}

function widget(overrides: Partial<UtilityWidgetConfig>): UtilityWidgetConfig {
  return {
    id: 'widget-1',
    type: 'utility',
    label: null,
    utilityTypes: ['Electricity'],
    meterIds: null,
    tariffPlanId: PLAN_ID,
    granularity: 'Day',
    groupBy: 'UtilityType',
    displayMode: 'both',
    includeFixedCosts: true,
    periodMode: 'month',
    billingCycleDay: 1,
    showProjection: false,
    showComparison: false,
    multiMeter: false,
    budgetLimit: null,
    ...overrides,
  }
}

function money(amount: number, currency: string): string {
  const text = new Intl.NumberFormat(undefined, { style: 'currency', currency, minimumFractionDigits: 2 }).format(amount)
  return text.replace(/\s/g, ' ')
}

beforeEach(() => {
  queryClient.clear()
  vi.spyOn(apiClient.utility.aggregation, 'get').mockResolvedValue(AGGREGATION)
  vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue([
    { id: PLAN_ID, name: 'G11', utilityType: 'Electricity', currency: 'PLN', mode: 'SimpleComponents', updatedAtUtc: null },
  ])
  vi.spyOn(apiClient.home, 'get').mockResolvedValue(HOME)
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('UtilityWidget currency', () => {
  it("shows a widget bound to a PLN tariff in PLN without being told", async () => {
    render(<UtilityWidget widget={widget({})} />)

    expect((await screen.findAllByText(money(117.43, 'PLN'))).length).toBeGreaterThan(0)
  })

  it('reads a stored USD as the tariff currency', async () => {
    render(<UtilityWidget widget={widget({ currency: 'USD' })} />)

    expect((await screen.findAllByText(money(117.43, 'PLN'))).length).toBeGreaterThan(0)
    expect(screen.queryAllByText(money(117.43, 'USD'))).toHaveLength(0)
  })

  it('keeps an explicit currency other than USD', async () => {
    render(<UtilityWidget widget={widget({ currency: 'CZK' })} />)

    expect((await screen.findAllByText(money(117.43, 'CZK'))).length).toBeGreaterThan(0)
  })

  it("falls back to the home's currency when no tariff prices the widget", async () => {
    render(<UtilityWidget widget={widget({ tariffPlanId: null })} />)

    expect((await screen.findAllByText(money(117.43, 'EUR'))).length).toBeGreaterThan(0)
  })
})

describe('utilityCurrencyOverride', () => {
  it('honours USD when the tariff itself is in USD, or nothing is inherited', () => {
    expect(utilityCurrencyOverride('USD', 'USD')).toBe('USD')
    expect(utilityCurrencyOverride('USD', null)).toBe('USD')
  })

  it('treats an empty code as no override', () => {
    expect(utilityCurrencyOverride('  ', 'PLN')).toBeNull()
    expect(utilityCurrencyOverride(undefined, 'PLN')).toBeNull()
  })
})

describe('currencyFieldNote', () => {
  it('names the inherited currency for an empty field', () => {
    expect(currencyFieldNote(undefined, { code: 'PLN', source: 'tariff', loading: false })).toEqual({
      text: "Empty shows the tariff's currency, PLN.",
      error: false,
    })
  })

  it('flags a stored USD that the tariff currency overrules', () => {
    expect(currencyFieldNote('USD', { code: 'PLN', source: 'tariff', loading: false }).error).toBe(true)
  })
})
