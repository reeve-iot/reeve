import { screen, waitFor } from '@testing-library/react'
import { cloneElement, isValidElement, type ReactNode } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { render } from '../../../test/render'
import { buildTimeAxis } from '../../devices/components/historyChartPlan'
import type { HistoricalChartWidget as HistoricalChartWidgetType } from '../types'
import { HistoricalChartWidget } from './HistoricalChartWidget'

vi.mock('recharts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('recharts')>()
  return {
    ...actual,
    ResponsiveContainer: ({ children }: { children: ReactNode }) =>
      isValidElement<{ width?: number; height?: number }>(children) ? cloneElement(children, { width: 800, height: 200 }) : null,
  }
})

const HOME_ZONE = 'Pacific/Kiritimati'
const FROM = '2026-10-26T12:00:00Z'
const TO = '2026-10-27T12:00:00Z'
const DEVICE = '55555555-5555-4555-8555-555555555555'

const widget: HistoricalChartWidgetType = {
  id: 'widget-chart-zone',
  type: 'historicalChart',
  label: null,
  timeRangeHours: 24,
  series: [{ id: 's1', deviceId: DEVICE, metricName: 'temperature', color: null }],
}

describe('HistoricalChartWidget time axis', () => {
  afterEach(() => vi.restoreAllMocks())

  it('labels the hours in the home time zone', async () => {
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({
      id: 'cccccccc-3333-4333-8333-cccccccccccc',
      name: 'Home',
      latitude: 0,
      longitude: 0,
      radiusMeters: 100,
      timeZoneId: HOME_ZONE,
      createdAtUtc: '2026-01-01T00:00:00Z',
      currency: null,
    })
    vi.spyOn(apiClient.analytics, 'getChartData').mockResolvedValue({
      fromUtc: FROM,
      toUtc: TO,
      bucketInterval: '1 hour',
      series: [
        {
          deviceId: DEVICE,
          deviceFriendlyName: 'Living room',
          metricName: 'temperature',
          displayName: 'temperature',
          unit: 'celsius',
          points: [
            { bucket: '2026-10-26T14:00:00Z', value: 20 },
            { bucket: '2026-10-27T08:00:00Z', value: 22 },
          ],
        },
      ],
    })
    const axis = buildTimeAxis(FROM, TO, [], HOME_ZONE)
    const expected = axis.ticks.map((tick) => axis.formatTick(tick))

    const { container } = render(<HistoricalChartWidget widget={widget} />)

    await screen.findByTestId('device-history-legend')
    const labels = () =>
      [...container.querySelectorAll('.recharts-cartesian-axis-tick-value')].map((tick) => tick.textContent ?? '').filter((text) => expected.includes(text))
    await waitFor(() => expect(labels()).toEqual(expected))
  })
})
