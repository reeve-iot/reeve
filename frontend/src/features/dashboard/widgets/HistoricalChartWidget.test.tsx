import { act, render as rtlRender, screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { focusManager, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { server } from '../../../test/server'
import { render } from '../../../test/render'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { AppThemeProvider } from '../../../lib/theme-provider'
import type { HistoricalChartResponse } from '../../../contracts/generated/dashboards'
import { HistoricalChartWidget } from './HistoricalChartWidget'
import type { HistoricalChartWidget as HistoricalChartWidgetType } from '../types'

const INDOOR = '55555555-5555-4555-8555-555555555555'
const OUTDOOR = '66666666-6666-4666-8666-666666666666'

const widget: HistoricalChartWidgetType = {
  id: 'widget-chart-1',
  type: 'historicalChart',
  label: null,
  timeRangeHours: 24,
  series: [
    { id: 's1', deviceId: INDOOR, metricName: 'temperature', color: '#112233' },
    { id: 's2', deviceId: OUTDOOR, metricName: 'temperature', color: null },
    { id: 's3', deviceId: INDOOR, metricName: 'humidity', color: null },
  ],
}

const points = (values: number[]) =>
  values.map((value, i) => ({ bucket: `2026-10-27T${String(10 + i).padStart(2, '0')}:00:00Z`, value }))

function respondWith(series: object[]) {
  server.use(
    http.post('*/api/analytics/chart', () =>
      HttpResponse.json({
        fromUtc: '2026-10-26T12:00:00Z',
        toUtc: '2026-10-27T12:00:00Z',
        bucketInterval: '1 hour',
        series,
      }),
    ),
  )
}

const result = (deviceId: string, name: string, metricName: string, unit: string, values: number[]) => ({
  deviceId,
  deviceFriendlyName: name,
  metricName,
  displayName: metricName,
  unit,
  points: points(values),
})

describe('HistoricalChartWidget', () => {
  it('keeps series of one unit the user grouped on one chart, however far apart their ranges are', async () => {
    respondWith([
      result(INDOOR, 'Living room', 'temperature', 'celsius', [20.5, 21, 21.5]),
      result(OUTDOOR, 'Garden', 'temperature', 'celsius', [5, 6, 7]),
      result(INDOOR, 'Living room', 'humidity', 'percent', [40, 45, 50]),
    ])
    render(<HistoricalChartWidget widget={widget} />)

    expect(await screen.findByRole('button', { name: 'Living room / Temperature (°C)' })).toBeInTheDocument()
    const legends = screen.getAllByTestId('device-history-legend')
    expect(legends.map((legend) => legend.querySelectorAll('button').length).sort()).toEqual([1, 2])
    expect(screen.getByRole('button', { name: 'Garden / Temperature (°C)' })).toBeInTheDocument()
  })
})

const answer = (series: HistoricalChartResponse['series']): HistoricalChartResponse => ({
  fromUtc: '2026-10-26T12:00:00Z',
  toUtc: '2026-10-27T12:00:00Z',
  bucketInterval: '1 hour',
  series,
})

const oneSeries = answer([result(INDOOR, 'Living room', 'temperature', 'celsius', [20, 21, 22])])
const LEGEND = 'Living room / Temperature (°C)'

const renderCharts = (ui: React.ReactElement) =>
  rtlRender(ui, {
    wrapper: ({ children }) => (
      <AppThemeProvider>
        <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
      </AppThemeProvider>
    ),
  })

const passTime = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms))
const answered = () => passTime(10)

describe('HistoricalChartWidget states and refresh', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-10-27T12:00:00Z'))
  })

  afterEach(() => {
    focusManager.setFocused(undefined)
    vi.useRealTimers()
    vi.restoreAllMocks()
  })

  const asked = () => vi.spyOn(apiClient.analytics, 'getChartData').mockResolvedValue(oneSeries)

  it('says no series is configured and asks nothing', async () => {
    const get = asked()
    render(<HistoricalChartWidget widget={{ ...widget, series: [] }} />)
    await passTime(0)

    expect(screen.getByText('No series configured. Edit widget to add series.')).toBeInTheDocument()
    expect(get).not.toHaveBeenCalled()
  })

  it('spins while the first answer is on its way', async () => {
    vi.spyOn(apiClient.analytics, 'getChartData').mockReturnValue(new Promise(() => {}))
    render(<HistoricalChartWidget widget={widget} />)
    await passTime(0)

    expect(screen.getByRole('progressbar')).toBeInTheDocument()
  })

  it('says when the range holds no data', async () => {
    vi.spyOn(apiClient.analytics, 'getChartData').mockResolvedValue(answer([]))
    render(<HistoricalChartWidget widget={widget} />)
    await passTime(0)

    expect(screen.getByText('No data in selected time range.')).toBeInTheDocument()
  })

  it('asks for the hours before the moment of each request, again every two minutes', async () => {
    const get = asked()
    render(<HistoricalChartWidget widget={widget} />)
    await passTime(0)
    expect(get).toHaveBeenCalledTimes(1)
    expect(get.mock.calls[0][0]).toEqual({
      fromUtc: '2026-10-26T12:00:00.000Z',
      toUtc: '2026-10-27T12:00:00.000Z',
      series: widget.series.map(({ deviceId, metricName }) => ({ deviceId, metricName })),
    })

    await passTime(119_000)
    expect(get).toHaveBeenCalledTimes(1)
    await passTime(1_000)

    expect(get).toHaveBeenCalledTimes(2)
    expect(get.mock.calls[1][0].toUtc).toBe('2026-10-27T12:02:00.000Z')
  })

  it('holds the refresh back while the tab is hidden', async () => {
    const get = asked()
    render(<HistoricalChartWidget widget={widget} />)
    await passTime(0)

    focusManager.setFocused(false)
    await passTime(600_000)

    expect(get).toHaveBeenCalledTimes(1)
  })

  it('replaces the chart with the error line when a refresh fails', async () => {
    const get = asked()
    render(<HistoricalChartWidget widget={widget} />)
    await passTime(0)
    expect(screen.getByRole('button', { name: LEGEND })).toBeInTheDocument()

    get.mockRejectedValue(new Error('down'))
    await passTime(120_000)
    await answered()

    expect(screen.getByText('Failed to load chart data.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: LEGEND })).not.toBeInTheDocument()
  })

  it('asks once for two charts of the same series and refreshes both together', async () => {
    const get = asked()
    const view = (second: boolean) => (
      <>
        <HistoricalChartWidget widget={widget} />
        {second && (
          <HistoricalChartWidget
            widget={{ ...widget, id: 'widget-chart-2', series: widget.series.map((s) => ({ ...s, id: `other-${s.id}` })) }}
          />
        )}
      </>
    )
    const { rerender } = renderCharts(view(false))
    await passTime(0)
    await passTime(50_000)
    rerender(view(true))
    await passTime(0)
    expect(screen.getAllByRole('button', { name: LEGEND })).toHaveLength(2)
    expect(get).toHaveBeenCalledTimes(1)

    await passTime(70_000)
    expect(get).toHaveBeenCalledTimes(2)
    await passTime(100_000)
    expect(get).toHaveBeenCalledTimes(2)
  })

  it('keeps an answer for a minute, so a chart opened again asks nothing', async () => {
    const get = asked()
    const first = render(<HistoricalChartWidget widget={widget} />)
    await passTime(0)
    first.unmount()

    await passTime(50_000)
    render(<HistoricalChartWidget widget={widget} />)
    await passTime(0)

    expect(get).toHaveBeenCalledTimes(1)
  })
})
