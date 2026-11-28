import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import type React from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'

import type { HistoricalChartRequest, NumericDevicePropertyResponse } from '../../../contracts/generated/dashboards'
import { apiClient } from '../../../lib/api'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { DeviceHistoryChart } from './DeviceHistoryChart'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const DEVICE_ID = '3105dca4-23d3-410d-931a-af141d6808b5'

const MIXED_MAGNITUDE_PROPERTIES: NumericDevicePropertyResponse[] = [
  { deviceId: DEVICE_ID, deviceFriendlyName: 'Hallway sensor', metricName: 'sensor.illuminance', displayName: 'Illuminance', unit: 'lux' },
  { deviceId: DEVICE_ID, deviceFriendlyName: 'Hallway sensor', metricName: 'sensor.temperature', displayName: 'Temperature', unit: 'celsius' },
  { deviceId: DEVICE_ID, deviceFriendlyName: 'Hallway sensor', metricName: 'sensor.humidity', displayName: 'Humidity', unit: 'percent' },
] as NumericDevicePropertyResponse[]

const VALUE_BY_METRIC: Record<string, number> = {
  'sensor.illuminance': 9840,
  'sensor.temperature': 21.5,
  'sensor.humidity': 47,
}

function stubAnalytics(properties: NumericDevicePropertyResponse[] = MIXED_MAGNITUDE_PROPERTIES, readings = 1) {
  vi.spyOn(apiClient.analytics, 'getNumericProperties').mockResolvedValue(properties as never)
  const getChartData = vi.spyOn(apiClient.analytics, 'getChartData').mockImplementation(
    (async (request: HistoricalChartRequest) => ({
      fromUtc: new Date(Date.now() - 3600_000).toISOString(),
      toUtc: new Date().toISOString(),
      bucketInterval: '5 minutes',
      series: request.series.map((requested) => {
        const match = properties.find((p) => p.metricName === requested.metricName)
        return {
          deviceId: requested.deviceId,
          deviceFriendlyName: 'Hallway sensor',
          metricName: requested.metricName,
          displayName: match?.displayName ?? null,
          unit: match?.unit ?? null,
          points: Array.from({ length: readings }, (_, i) => ({
            bucket: new Date(Date.now() - (readings - 1 - i) * 600_000).toISOString(),
            value: (VALUE_BY_METRIC[requested.metricName] ?? 1) + i,
          })),
        }
      }),
    })) as never,
  )
  return { getChartData }
}

function renderChart(ui: React.ReactElement) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <QueryClientProvider client={client}>
      <AppThemeProvider>{ui}</AppThemeProvider>
    </QueryClientProvider>,
  )
}

const legendToggle = (name: string) => screen.getByRole('button', { name })

describe('the legend a reader can switch series off in', () => {
  it('offers one toggle per plotted series, all on to begin with', async () => {
    stubAnalytics()
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} />)

    const expected = ['Illuminance (lx)', 'Temperature (°C)', 'Humidity (%)']
    for (const name of expected) {
      expect(await screen.findByRole('button', { name })).toHaveAttribute('aria-pressed', 'true')
    }
    const legends = screen.getAllByTestId('device-history-legend')
    expect(legends).toHaveLength(expected.length)
    for (const legend of legends) expect(legend.querySelectorAll('button')).toHaveLength(1)
  })

  it('switches a series off and back on, without asking the server again', async () => {
    const { getChartData } = stubAnalytics()
    const user = setupUser()
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} />)

    await screen.findByRole('button', { name: 'Illuminance (lx)' })
    await waitFor(() => expect(getChartData).toHaveBeenCalledTimes(1))

    await user.click(legendToggle('Illuminance (lx)'))
    expect(legendToggle('Illuminance (lx)')).toHaveAttribute('aria-pressed', 'false')
    expect(legendToggle('Temperature (°C)')).toHaveAttribute('aria-pressed', 'true')
    expect(legendToggle('Humidity (%)')).toHaveAttribute('aria-pressed', 'true')
    expect(document.querySelector('.recharts-responsive-container')).not.toBeNull()

    await user.click(legendToggle('Illuminance (lx)'))
    expect(legendToggle('Illuminance (lx)')).toHaveAttribute('aria-pressed', 'true')

    expect(getChartData).toHaveBeenCalledTimes(1)
  })

  it('is operable from the keyboard, not by pointer alone', async () => {
    stubAnalytics()
    const user = setupUser()
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} />)

    const toggle = await screen.findByRole('button', { name: 'Illuminance (lx)' })
    toggle.focus()
    expect(toggle).toHaveFocus()
    await user.keyboard('{Enter}')

    expect(legendToggle('Illuminance (lx)')).toHaveAttribute('aria-pressed', 'false')
  })

  it('does not signal the hidden state by colour alone', async () => {
    stubAnalytics()
    const user = setupUser()
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} />)

    await screen.findByRole('button', { name: 'Illuminance (lx)' })
    await user.click(legendToggle('Illuminance (lx)'))

    const label = screen.getByText('Illuminance (lx)')
    expect(getComputedStyle(label).textDecoration).toContain('line-through')
    expect(getComputedStyle(screen.getByText('Temperature (°C)')).textDecoration).not.toContain('line-through')
  })

  it('keeps a series hidden across a range switch', async () => {
    stubAnalytics()
    const user = setupUser()
    const { rerender } = renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} timeRangeHours={24} />)

    await screen.findByRole('button', { name: 'Illuminance (lx)' })
    await user.click(legendToggle('Illuminance (lx)'))

    rerender(
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <AppThemeProvider>
          <DeviceHistoryChart deviceId={DEVICE_ID} timeRangeHours={168} />
        </AppThemeProvider>
      </QueryClientProvider>,
    )

    expect(await screen.findByRole('button', { name: 'Illuminance (lx)' })).toHaveAttribute('aria-pressed', 'false')
  })
})

describe('when the reader switches everything off', () => {
  it('says so and names the way back, instead of leaving an empty chart frame', async () => {
    stubAnalytics()
    const user = setupUser()
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} />)

    await screen.findByRole('button', { name: 'Illuminance (lx)' })
    for (const name of ['Illuminance (lx)', 'Temperature (°C)', 'Humidity (%)']) {
      await user.click(legendToggle(name))
    }

    const placeholder = await screen.findByTestId('device-history-placeholder')
    expect(placeholder).toHaveTextContent('Nothing selected')
    expect(placeholder).toHaveTextContent('Select a metric in the legend below to show it again.')
    expect(placeholder).toHaveAttribute('role', 'status')
    expect(document.querySelector('.recharts-responsive-container')).toBeNull()
    expect(screen.getAllByTestId('device-history-legend').flatMap((l) => [...l.querySelectorAll('button')])).toHaveLength(3)

    await user.click(legendToggle('Temperature (°C)'))
    expect(screen.queryByTestId('device-history-placeholder')).toBeNull()
  })

  it('speaks resident vocabulary on the Basic surface', async () => {
    stubAnalytics([MIXED_MAGNITUDE_PROPERTIES[1]], 3)
    const user = setupUser()
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    await user.click(await screen.findByRole('button', { name: 'Temperature (°C)' }))

    expect(await screen.findByText('Select a reading in the legend below to show it again.')).toBeInTheDocument()
    expect(screen.queryByText(/metric/i)).toBeNull()
  })
})

describe('what the legend puts into the DOM', () => {
  it('names series without ever emitting the series key that embeds the device id', async () => {
    stubAnalytics(MIXED_MAGNITUDE_PROPERTIES, 3)
    const user = setupUser()
    const { container } = renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    await user.click(await screen.findByRole('button', { name: 'More readings' }))
    await screen.findByRole('button', { name: 'Illuminance (lx)' })
    const legends = screen.getAllByTestId('device-history-legend')

    const surface = legends.flatMap((legend) => [legend.textContent ?? '', legend.outerHTML]).join('\n')
    for (const banned of [DEVICE_ID, 'sensor.illuminance', '::']) {
      expect(surface, `the legend leaked ${banned}`).not.toContain(banned)
    }
    expect(container.textContent).not.toContain(DEVICE_ID)
  })
})
