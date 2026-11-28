import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { server } from '../../../test/server'
import { render } from '../../../test/render'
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
