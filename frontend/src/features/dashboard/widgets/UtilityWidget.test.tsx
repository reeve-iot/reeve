import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { act, screen, waitFor, fireEvent } from '@testing-library/react'
import { useState } from 'react'
import { render } from '../../../test/render'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { UtilityWidget } from './UtilityWidget'
import { queryClient } from '../../../lib/queryClient'
import { HOME_LAYOUTS } from '../../../test/homeLayouts'
import type { UtilityType } from '../../../contracts/generated/dashboards'

const testServer = setupServer()

describe('UtilityWidget', () => {
  beforeEach(() => {
    queryClient.clear()
    vi.clearAllMocks()
    testServer.listen({ onUnhandledFrame: 'error' })
  })

  afterEach(() => {
    testServer.resetHandlers()
    testServer.close()
  })

  const emptyScope = {
    scopeKind: 'WholeHome',
    mainMeterUsage: null,
    sumOfChildrenUsage: null,
    unassignedUsage: null,
    coveragePercentage: 100,
  }

  const makeRow = (
    groupKey: string,
    displayName: string,
    utilityType: UtilityType,
    cost: number,
    share: number,
  ) => ({
    groupKey,
    displayName,
    utilityType,
    usage: 100,
    normalizedUnit: 'kWh',
    estimatedVariableCost: cost * 0.9,
    estimatedFixedCost: cost * 0.1,
    estimatedTotalCost: cost,
    sharePercentage: share,
    qualityWarnings: [],
    children: null,
  })

  const twoMeterData = {
    fromUtc: '2026-05-01T00:00:00Z',
    toUtc: '2026-05-31T23:59:59Z',
    rows: [
      makeRow('electricity', 'Electricity', 'Electricity', 117.43, 65.2),
      makeRow('gas', 'Gas', 'Gas', 60.0, 33.3),
    ],
    scope: { ...emptyScope, mainMeterUsage: 165.5 },
    timeSeries: [
      { bucket: '2026-05-01T00:00:00Z', usage: 4.0, estimatedCost: 8.0 },
      { bucket: '2026-05-02T00:00:00Z', usage: 4.2, estimatedCost: 8.4 },
      { bucket: '2026-05-03T00:00:00Z', usage: 4.5, estimatedCost: 9.0 },
      { bucket: '2026-05-04T00:00:00Z', usage: 4.1, estimatedCost: 8.2 },
      { bucket: '2026-05-05T00:00:00Z', usage: 4.3, estimatedCost: 8.6 },
    ],
  }

  const singleMeterData = {
    fromUtc: '2026-05-01T00:00:00Z',
    toUtc: '2026-05-31T23:59:59Z',
    rows: [
      makeRow('electricity', 'Electricity', 'Electricity', 117.43, 100),
    ],
    scope: { ...emptyScope, mainMeterUsage: 120.5 },
    timeSeries: [
      { bucket: '2026-05-01T00:00:00Z', usage: 4.0, estimatedCost: 8.0 },
      { bucket: '2026-05-02T00:00:00Z', usage: 4.2, estimatedCost: 8.4 },
      { bucket: '2026-05-03T00:00:00Z', usage: 4.5, estimatedCost: 9.0 },
    ],
  }

  const mockPrevMonthData = {
    fromUtc: '2026-04-01T00:00:00Z',
    toUtc: '2026-04-30T23:59:59Z',
    rows: [
      makeRow('electricity', 'Electricity', 'Electricity', 108.5, 65.0),
      makeRow('gas', 'Gas', 'Gas', 56.2, 33.7),
    ],
    scope: { ...emptyScope, mainMeterUsage: 152.0 },
    timeSeries: [
      { bucket: '2026-04-01T00:00:00Z', usage: 4.0, estimatedCost: 8.0 },
      { bucket: '2026-04-02T00:00:00Z', usage: 3.8, estimatedCost: 7.6 },
    ],
  }

  const baseWidget = {
    id: 'widget-1',
    type: 'utility' as const,
    label: null,
    utilityTypes: ['Electricity', 'Gas'],
    granularity: 'Day',
    groupBy: 'UtilityType',
    includeFixedCosts: true,
    meterIds: null,
    tariffPlanId: null,
    displayMode: 'both' as const,
    periodMode: 'month' as const,
    billingCycleDay: 1,
    currency: 'USD',
    showProjection: true,
    showComparison: true,
    multiMeter: false,
    budgetLimit: null,
  }

  it.each([
    ['Pacific/Kiritimati', '2026-04-30T10:00:00.000Z', '2026-05-16T09:59:59.999Z'],
    ['', '2026-05-01T00:00:00.000Z', '2026-05-15T23:59:59.999Z'],
  ])('starts the month and ends today at midnight of the home time zone %s, UTC without one', async (timeZoneId, fromUtc, toUtc) => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-05-15T12:00:00Z'))
    const bodies: Array<{ fromUtc: string; toUtc: string }> = []
    testServer.use(
      http.get('/api/home', () => HttpResponse.json({
        id: 'cccccccc-3333-4333-8333-cccccccccccc',
        name: 'Home',
        latitude: 0,
        longitude: 0,
        radiusMeters: 100,
        timeZoneId,
        createdAtUtc: '2026-01-01T00:00:00Z',
      })),
      http.post('/api/utility/aggregation', async ({ request }) => {
        bodies.push(await request.json() as { fromUtc: string; toUtc: string })
        return HttpResponse.json(singleMeterData)
      }),
    )

    try {
      render(<UtilityWidget widget={{ ...baseWidget, showComparison: false }} />)

      await waitFor(() => expect(bodies).toHaveLength(1))
      expect(bodies[0]).toMatchObject({ fromUtc, toUtc })
    } finally {
      vi.useRealTimers()
    }
  })

  it('asks again while the history is being added up, slower after two minutes, and stops once it is', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    let requests = 0
    let pending = true
    testServer.use(
      http.post('/api/utility/aggregation', () => {
        requests += 1
        return HttpResponse.json({ ...singleMeterData, historyPending: pending })
      }),
    )

    try {
      render(<UtilityWidget widget={{ ...baseWidget, showProjection: false, showComparison: false }} />)
      expect(await screen.findByText('Current period')).toBeInTheDocument()
      expect(requests).toBe(1)

      for (let expected = 2; expected <= 25; expected += 1) {
        await act(() => vi.advanceTimersByTimeAsync(5_000))
        await waitFor(() => expect(requests).toBe(expected))
      }

      await act(() => vi.advanceTimersByTimeAsync(30_000))
      expect(requests).toBe(25)

      pending = false
      await act(() => vi.advanceTimersByTimeAsync(30_000))
      await waitFor(() => expect(requests).toBe(26))

      await act(() => vi.advanceTimersByTimeAsync(120_000))
      expect(requests).toBe(26)
    } finally {
      vi.useRealTimers()
    }
  })

  it('renders no data message when aggregation returns empty rows', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () => {
        return HttpResponse.json({
          fromUtc: '2026-05-01T00:00:00Z',
          toUtc: '2026-05-31T23:59:59Z',
          rows: [],
          scope: {
            scopeKind: 'WholeHome',
            mainMeterUsage: null,
            sumOfChildrenUsage: null,
            unassignedUsage: null,
            coveragePercentage: 0,
          },
          timeSeries: [],
        })
      })
    )

    render(<UtilityWidget widget={{ ...baseWidget, showComparison: false }} />)

    await waitFor(() => {
      expect(screen.getByText('No data available.')).toBeInTheDocument()
    })
  })

  it('renders dashboard with a single meter', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () => {
        return HttpResponse.json(singleMeterData)
      })
    )

    render(<UtilityWidget widget={{ ...baseWidget, showProjection: false, showComparison: false }} />)

    await waitFor(() => {
      expect(screen.getByText('Current period')).toBeInTheDocument()
      expect(screen.getByText('Electricity')).toBeInTheDocument()
    })

    expect(screen.queryByText('Gas')).not.toBeInTheDocument()
  })

  it.each([
    ['UtilityType', false, 'Breakdown by utility type'],
    ['Meter', false, 'Breakdown by meter'],
    ['Room', false, 'Breakdown by room'],
    ['Meter', true, 'Breakdown by utility type'],
  ])('heads the breakdown after the grouping it shows (group by %s, multi-meter %s)', async (groupBy, multiMeter, heading) => {
    testServer.use(http.post('/api/utility/aggregation', () => HttpResponse.json(singleMeterData)))

    render(<UtilityWidget widget={{ ...baseWidget, groupBy, multiMeter, showProjection: false, showComparison: false }} />)

    expect(await screen.findByText(heading)).toBeInTheDocument()
  })

  it('renders dashboard with two meters showing both utility types', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () => {
        return HttpResponse.json(twoMeterData)
      })
    )

    render(<UtilityWidget widget={{ ...baseWidget, showProjection: false, showComparison: false }} />)

    await waitFor(() => {
      expect(screen.getByText('Electricity')).toBeInTheDocument()
      expect(screen.getByText('Gas')).toBeInTheDocument()
    })
  })

  it('displays budget exceeded alert when projection exceeds budget limit', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () => {
        return HttpResponse.json(twoMeterData)
      })
    )

    const widgetWithBudget = { ...baseWidget, budgetLimit: 150, showProjection: true, showComparison: false }
    render(<UtilityWidget widget={widgetWithBudget} />)

    await waitFor(() => {
      expect(screen.getByText(/exceeds budget/i)).toBeInTheDocument()
    })
  })

  it('shows budget exceeded alert based on currentCost when showProjection is false', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () => {
        return HttpResponse.json(twoMeterData)
      })
    )

    const widgetWithBudget = { ...baseWidget, budgetLimit: 100, showProjection: false, showComparison: false }
    render(<UtilityWidget widget={widgetWithBudget} />)

    await waitFor(() => {
      expect(screen.getByText(/exceeds budget/i)).toBeInTheDocument()
    })
  })

  it('hides projection when showProjection is false', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () => {
        return HttpResponse.json(twoMeterData)
      })
    )

    const noProjectionWidget = { ...baseWidget, showProjection: false, showComparison: false }
    render(<UtilityWidget widget={noProjectionWidget} />)

    await waitFor(() => {
      expect(screen.getByText('Current period')).toBeInTheDocument()
    })

    expect(screen.queryByText('Projected')).not.toBeInTheDocument()
  })

  it('refetches data when meterIds change', async () => {
    let callCount = 0
    testServer.use(
      http.post('/api/utility/aggregation', () => {
        callCount++
        return HttpResponse.json(singleMeterData)
      })
    )

    function WidgetWithMeterToggle() {
      const [meterIds, setMeterIds] = useState<string[] | null>(null)
      return (
        <>
          <button onClick={() => setMeterIds(['meter-123'])}>Change meter</button>
          <UtilityWidget widget={{ ...baseWidget, meterIds, showComparison: false, showProjection: false }} />
        </>
      )
    }

    render(<WidgetWithMeterToggle />)

    await waitFor(() => expect(callCount).toBeGreaterThanOrEqual(1))
    const countAfterFirstLoad = callCount

    fireEvent.click(screen.getByText('Change meter'))

    await waitFor(() => expect(callCount).toBeGreaterThan(countAfterFirstLoad))
  })

  it('shows comparison data when showComparison is enabled', async () => {
    const now = new Date()
    const currentMonthStartMs = new Date(now.getFullYear(), now.getMonth(), 1).getTime()

    testServer.use(
      http.post('/api/utility/aggregation', async ({ request }) => {
        const body = await request.json() as { fromUtc: string }
        const isCurrentPeriod = new Date(body.fromUtc).getTime() >= currentMonthStartMs
        return HttpResponse.json(isCurrentPeriod ? twoMeterData : mockPrevMonthData)
      })
    )

    render(<UtilityWidget widget={{ ...baseWidget, showProjection: false, showComparison: true }} />)

    await waitFor(() => {
      expect(screen.getByText('Previous period')).toBeInTheDocument()
      expect(screen.getByText('Change')).toBeInTheDocument()
    })
  })

  it('says no tariff is selected instead of pricing everything at zero', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () =>
        HttpResponse.json({ ...singleMeterData, rows: [makeRow('electricity', 'Electricity', 'Electricity', 0, 100)] }),
      ),
    )

    render(<UtilityWidget widget={{ ...baseWidget, tariffPlanId: null, showComparison: false }} />)

    fireEvent.click(await screen.findByRole('tab', { name: /table/i }))
    expect(await screen.findByText(/no tariff plan selected/i)).toBeInTheDocument()
    expect(screen.queryByText('$0.00')).not.toBeInTheDocument()
  })

  it('shows the cost column once a tariff plan is set', async () => {
    testServer.use(http.post('/api/utility/aggregation', () => HttpResponse.json(singleMeterData)))

    render(
      <UtilityWidget
        widget={{ ...baseWidget, tariffPlanId: '2825538d-fe8d-4872-9bb5-c55ee961f5b9', showComparison: false }}
      />,
    )

    fireEvent.click(await screen.findByRole('tab', { name: /table/i }))
    expect(await screen.findByText('$117.43')).toBeInTheDocument()
    expect(screen.queryByText(/no tariff plan selected/i)).not.toBeInTheDocument()
  })

  it('shows usage and shares through the shared number formatter', async () => {
    const row = { ...makeRow('electricity', 'Electricity', 'Electricity', 12, 65.2), usage: 1234.567 }
    const small = { ...makeRow('gas', 'Gas', 'Gas', 0.1, 0.3), usage: 0.4, normalizedUnit: 'm3' }
    testServer.use(
      http.post('/api/utility/aggregation', () => HttpResponse.json({ ...singleMeterData, rows: [row, small] })),
    )

    render(<UtilityWidget widget={{ ...baseWidget, showComparison: false }} />)
    fireEvent.click(await screen.findByRole('tab', { name: /table/i }))

    expect(await screen.findByText(/^1,234\.57$/)).toBeInTheDocument()
    expect(screen.getByText('65.2 %')).toBeInTheDocument()
    expect(screen.getByText('0.3 %')).toBeInTheDocument()
    expect(screen.getByText('m³')).toBeInTheDocument()
  })

  it.each(HOME_LAYOUTS)('prints the use of $name and says what it is', async (layout) => {
    testServer.use(
      http.post('/api/utility/aggregation', () =>
        HttpResponse.json({
          ...singleMeterData,
          rows: [{ ...makeRow('electricity', 'Electricity', 'Electricity', 12, 100), usage: layout.total }],
          scope: { ...emptyScope, basis: layout.basis, silentMeters: layout.silent },
        }),
      ),
    )

    render(<UtilityWidget widget={{ ...baseWidget, showProjection: false, showComparison: false }} />)

    await screen.findByText('Current period')
    if (layout.shortfall === null) expect(screen.queryByTestId('utility-widget-home-basis')).not.toBeInTheDocument()
    else expect(screen.getByTestId('utility-widget-home-basis')).toHaveTextContent(layout.shortfall)
    fireEvent.click(screen.getByRole('tab', { name: /table/i }))
    expect(await screen.findByText(String(layout.total))).toBeInTheDocument()
  })

  it('says nothing about the home when the widget shows chosen meters', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () =>
        HttpResponse.json({ ...singleMeterData, scope: { ...emptyScope, basis: null, silentMeters: null } }),
      ),
    )

    render(<UtilityWidget widget={{ ...baseWidget, showComparison: false }} />)

    await screen.findByText('Current period')
    expect(screen.queryByTestId('utility-widget-home-basis')).not.toBeInTheDocument()
  })

  it('keeps a partial coverage below 100 from reading 100', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () =>
        HttpResponse.json({ ...singleMeterData, scope: { ...emptyScope, coveragePercentage: 99.46 } }),
      ),
    )

    render(<UtilityWidget widget={{ ...baseWidget, showComparison: false }} />)

    expect(await screen.findByText('Partial coverage: 99.5 %')).toBeInTheDocument()
    expect(screen.getByText(/the rest is not metered separately/)).toBeInTheDocument()
  })

  it('takes the headline cost from the counted total, not the sum of rows that overlap', async () => {
    testServer.use(
      http.post('/api/utility/aggregation', () =>
        HttpResponse.json({
          ...singleMeterData,
          rows: [makeRow('main', 'Main', 'Electricity', 100, 100), makeRow('plug', 'Plug', 'Electricity', 40, 40)],
          estimatedTotalCost: 100,
        }),
      ),
    )

    render(<UtilityWidget widget={{ ...baseWidget, showProjection: false, showComparison: false }} />)

    expect((await screen.findAllByText('$100.00')).length).toBeGreaterThan(0)
    expect(screen.queryByText('$140.00')).not.toBeInTheDocument()
  })

  describe('change against the previous period', () => {
    beforeEach(() => {
      vi.useFakeTimers({ toFake: ['Date'] })
      vi.setSystemTime(new Date('2026-05-15T12:00:00Z'))
    })

    afterEach(() => {
      vi.useRealTimers()
    })

    const withPrevious = (currentCost: number, previousCost: number) => {
      const now = new Date()
      const currentMonthStartMs = new Date(now.getFullYear(), now.getMonth(), 1).getTime()
      const rows = (cost: number) => [makeRow('electricity', 'Electricity', 'Electricity', cost, 100)]
      testServer.use(
        http.post('/api/utility/aggregation', async ({ request }) => {
          const body = await request.json() as { fromUtc: string }
          const isCurrent = new Date(body.fromUtc).getTime() >= currentMonthStartMs
          return HttpResponse.json({ ...singleMeterData, rows: rows(isCurrent ? currentCost : previousCost) })
        }),
      )
      render(<UtilityWidget widget={{ ...baseWidget, showProjection: false, showComparison: true }} />)
    }

    it('shows one decimal and the colour of the direction', async () => {
      withPrevious(110.5, 100)

      const change = await screen.findByText('+10.5 %')
      expect(getComputedStyle(change).color).not.toBe(getComputedStyle(screen.getByText('Change')).color)
    })

    it('reads a change that rounds to zero as a plain 0, in the text colour', async () => {
      withPrevious(100.02, 100)

      const change = await screen.findByText('0 %')
      expect(screen.queryByText('+0 %')).not.toBeInTheDocument()
      expect(getComputedStyle(change).color).toBe(getComputedStyle(screen.getByText('$100.00')).color)
    })

    it('shows no change when there is no previous period to compare with', async () => {
      withPrevious(110.5, 0)

      expect(await screen.findByText('Change')).toBeInTheDocument()
      expect(screen.getByText('—')).toBeInTheDocument()
      expect(screen.queryByText(/^[+-]?[0-9.]+ %$/, { selector: 'h6' })).not.toBeInTheDocument()
    })
  })

  it('makes a row warning readable instead of a bare glyph', async () => {
    const warned = {
      ...makeRow('electricity', 'Electricity', 'Electricity', 12, 100),
      qualityWarnings: ['The source counter reset during this period; the first reading after the reset is counted as use since it.'],
    }
    testServer.use(
      http.post('/api/utility/aggregation', () => HttpResponse.json({ ...singleMeterData, rows: [warned] })),
    )

    render(
      <UtilityWidget
        widget={{ ...baseWidget, tariffPlanId: '2825538d-fe8d-4872-9bb5-c55ee961f5b9', showComparison: false }}
      />,
    )

    fireEvent.click(await screen.findByRole('tab', { name: /table/i }))

    const marker = await screen.findByLabelText(/counter reset during this period/i)
    expect(marker).toBeInTheDocument()
    expect(marker).toHaveAttribute('title', expect.stringContaining('counter reset'))
  })

  it('applies the no-tariff and warning treatment to expanded child rows too', async () => {
    const child = {
      ...makeRow('salon', 'Salon', 'Electricity', 0, 60),
      qualityWarnings: ['Part of this period is older than the readings Reeve keeps, so its usage is an estimate.'],
    }
    const parent = { ...makeRow('electricity', 'Electricity', 'Electricity', 0, 100), children: [child] }
    testServer.use(
      http.post('/api/utility/aggregation', () => HttpResponse.json({ ...singleMeterData, rows: [parent] })),
    )

    render(<UtilityWidget widget={{ ...baseWidget, tariffPlanId: null, showComparison: false }} />)

    fireEvent.click(await screen.findByRole('tab', { name: /table/i }))
    fireEvent.click(await screen.findByRole('button', { name: /expand|collapse/i }))

    expect(await screen.findByText('Salon')).toBeInTheDocument()
    expect(await screen.findByLabelText(/older than the readings/i)).toBeInTheDocument()
    expect(screen.queryByText('$0.00')).not.toBeInTheDocument()
  })
})
