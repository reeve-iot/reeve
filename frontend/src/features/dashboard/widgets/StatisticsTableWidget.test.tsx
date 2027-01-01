import { act, screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { server } from '../../../test/server'
import { render } from '../../../test/render'
import { apiClient } from '../../../lib/api'
import { StatisticsTableWidget } from './StatisticsTableWidget'
import type { StatisticsTableWidget as StatisticsTableWidgetType } from '../types'

const deviceId = '55555555-5555-4555-8555-555555555555'

function buildWidget(overrides: Partial<StatisticsTableWidgetType> = {}): StatisticsTableWidgetType {
  return {
    id: 'widget-stats-1',
    type: 'statisticsTable',
    label: null,
    timeRangeHours: 24,
    series: [{ id: 'series-1', deviceId, metricName: 'temperature', color: null }],
    metrics: ['min', 'max', 'avg'],
    ...overrides,
  }
}

const mockRow = {
  deviceId,
  deviceFriendlyName: 'Kitchen Light',
  metricName: 'temperature',
  displayName: 'Temperature',
  unit: '°C',
  count: 100,
  min: 18.5,
  max: 24.3,
  avg: 21.2,
  stddev: 1.1,
  median: 21.0,
  p95: 23.8,
  sum: 2120.0,
  first: 20.0,
  last: 22.1,
  range: 5.8,
}

const mockStatisticsResponse = {
  fromUtc: '2026-04-22T00:00:00Z',
  toUtc: '2026-04-23T00:00:00Z',
  metrics: ['min', 'max', 'avg'],
  rows: [mockRow],
}

describe('StatisticsTableWidget', () => {
  it('shows placeholder when no series configured', () => {
    render(<StatisticsTableWidget widget={buildWidget({ series: [] })} />)

    expect(screen.getByText(/no series or metrics configured/i)).toBeInTheDocument()
  })

  it('shows placeholder when no metrics configured', () => {
    render(<StatisticsTableWidget widget={buildWidget({ metrics: [] })} />)

    expect(screen.getByText(/no series or metrics configured/i)).toBeInTheDocument()
  })

  it('shows loading state initially', () => {
    server.use(
      http.post('/api/analytics/statistics', async () => {
        await new Promise(() => {})
      }),
    )

    render(<StatisticsTableWidget widget={buildWidget()} />)

    expect(screen.getByRole('progressbar')).toBeInTheDocument()
  })

  it('renders statistics table with rows and column headers', async () => {
    server.use(
      http.post('/api/analytics/statistics', () => HttpResponse.json(mockStatisticsResponse)),
    )

    render(<StatisticsTableWidget widget={buildWidget()} />)

    expect(await screen.findByRole('columnheader', { name: /series/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /min/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /max/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /avg/i })).toBeInTheDocument()
  })

  it('renders row labels and formatted values', async () => {
    server.use(
      http.post('/api/analytics/statistics', () => HttpResponse.json(mockStatisticsResponse)),
    )

    render(<StatisticsTableWidget widget={buildWidget()} />)

    await waitFor(() => {
      expect(screen.getByText(/kitchen light.*temperature/i)).toBeInTheDocument()
    })

    expect(screen.getByText('18.5')).toBeInTheDocument()
    expect(screen.getByText('24.3')).toBeInTheDocument()
    expect(screen.getByText('21.2')).toBeInTheDocument()
  })

  it('shows error message on API failure', async () => {
    server.use(
      http.post('/api/analytics/statistics', () => new HttpResponse(null, { status: 500 })),
    )

    render(<StatisticsTableWidget widget={buildWidget()} />)

    expect(await screen.findByText(/failed to load statistics/i, {}, { timeout: 5000 })).toBeInTheDocument()
  })

  it('shows empty state when no rows returned', async () => {
    server.use(
      http.post('/api/analytics/statistics', () =>
        HttpResponse.json({ ...mockStatisticsResponse, rows: [] }),
      ),
    )

    render(<StatisticsTableWidget widget={buildWidget()} />)

    expect(await screen.findByText(/no data in selected time range/i)).toBeInTheDocument()
  })

  it('formats count metric without decimal places', async () => {
    server.use(
      http.post('/api/analytics/statistics', () =>
        HttpResponse.json({
          ...mockStatisticsResponse,
          metrics: ['count'],
          rows: [{ ...mockRow, count: 1234 }],
        }),
      ),
    )

    render(<StatisticsTableWidget widget={buildWidget({ metrics: ['count'] })} />)

    expect(await screen.findByRole('columnheader', { name: /count/i })).toBeInTheDocument()
    expect(screen.getByText('1,234')).toBeInTheDocument()
  })

  it('renders null metric values as em dash', async () => {
    server.use(
      http.post('/api/analytics/statistics', () =>
        HttpResponse.json({
          ...mockStatisticsResponse,
          metrics: ['min'],
          rows: [{ ...mockRow, min: null }],
        }),
      ),
    )

    render(<StatisticsTableWidget widget={buildWidget({ metrics: ['min'] })} />)

    await waitFor(() => {
      expect(screen.getByText('—')).toBeInTheDocument()
    })
  })
})

const passTime = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms))
const answered = () => passTime(10)

describe('StatisticsTableWidget refresh', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-04-23T00:00:00Z'))
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.restoreAllMocks()
  })

  it('asks for the hours before each request, every two minutes, and drops the table when one fails', async () => {
    const get = vi.spyOn(apiClient.analytics, 'getStatistics').mockResolvedValue(mockStatisticsResponse)
    render(<StatisticsTableWidget widget={buildWidget()} />)
    await passTime(0)
    expect(get.mock.calls[0][0]).toEqual({
      fromUtc: '2026-04-22T00:00:00.000Z',
      toUtc: '2026-04-23T00:00:00.000Z',
      series: [{ deviceId, metricName: 'temperature' }],
      metrics: ['min', 'max', 'avg'],
    })
    await passTime(119_000)
    expect(get).toHaveBeenCalledTimes(1)

    get.mockRejectedValue(new Error('down'))
    await passTime(1_000)
    await answered()

    expect(get).toHaveBeenCalledTimes(2)
    expect(screen.getByText('Failed to load statistics.')).toBeInTheDocument()
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
  })
})
