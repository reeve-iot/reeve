import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import type React from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'

import type {
  ChartSeriesResult,
  HistoricalChartRequest,
  NumericDevicePropertyResponse,
} from '../../../contracts/generated/dashboards'
import { apiClient } from '../../../lib/api'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { typedDevicesFixture } from '../../../test/fixtures'
import { server } from '../../../test/server'
import { DeviceHistoryChart } from './DeviceHistoryChart'
import { HISTORY_RANGE_OPTIONS } from './historyRanges'
import {
  isResidentSafeSeriesName,
  selectResidentSeries,
  seriesUnitSymbol,
} from './residentHistorySeries'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const DEVICE_ID = '11111111-2222-3333-4444-555555555555'

function property(overrides: Partial<NumericDevicePropertyResponse> = {}): NumericDevicePropertyResponse {
  return {
    deviceId: DEVICE_ID,
    deviceFriendlyName: 'Hallway sensor',
    metricName: 'sensor.temperature',
    displayName: 'Temperature',
    unit: 'celsius',
    ...overrides,
  } as NumericDevicePropertyResponse
}

function stubAnalytics(
  properties: NumericDevicePropertyResponse[],
  points: { bucket: string; value: number }[] | ((metricName: string) => { bucket: string; value: number }[]),
  semantics: Partial<Pick<ChartSeriesResult, 'interpolation' | 'carryIn' | 'heldUntilUtc'>> = {},
) {
  const getNumericProperties = vi
    .spyOn(apiClient.analytics, 'getNumericProperties')
    .mockResolvedValue(properties as never)
  const getChartData = vi.spyOn(apiClient.analytics, 'getChartData').mockImplementation(
    (async (request: HistoricalChartRequest) => ({
      fromUtc: new Date(Date.now() - 3600_000).toISOString(),
      toUtc: new Date().toISOString(),
      bucketInterval: '5 minutes',
      series: request.series.map((requested) => {
        const match = properties.find((p) => p.metricName === requested.metricName)
        return {
          deviceId: requested.deviceId,
          deviceFriendlyName: match?.deviceFriendlyName ?? 'Hallway sensor',
          metricName: requested.metricName,
          displayName: match?.displayName ?? null,
          unit: match?.unit ?? null,
          points: typeof points === 'function' ? points(requested.metricName) : points,
          ...semantics,
        }
      }),
    })) as never,
  )
  return { getNumericProperties, getChartData }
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

const somePoints = [{ bucket: new Date().toISOString(), value: 21.5 }]

async function requestedMetrics(getChartData: { mock: { calls: unknown[][] } }): Promise<string[]> {
  await waitFor(() => expect(getChartData.mock.calls.length).toBeGreaterThan(0))
  const request = getChartData.mock.calls[0][0] as HistoricalChartRequest
  return request.series.map((s) => s.metricName)
}

describe('which metrics a resident surface may plot', () => {
  it('drops what the catalogue or the server declares diagnostic or setting, whatever the producer named it', () => {
    const selected = selectResidentSeries([
      property(),
      property({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' }),
      property({ metricName: 'sensor.batteryLevel', displayName: 'Battery level', unit: 'percent' }),
      property({ metricName: 'sensor.voltage', displayName: 'Voltage', unit: 'volt' }),
      property({ metricName: 'camera.frameRate', displayName: 'Frame rate', unit: 'fps' }),
      property({ metricName: 'climate.localTemperatureCalibration', displayName: 'Calibration', unit: 'celsius' }),
      property({ metricName: 'sensor.humidity', displayName: 'Humidity', unit: 'percent', role: 'Diagnostic' }),
      property({ metricName: 'light.transition', displayName: 'Transition', unit: 'second', role: 'Setting' }),
    ])

    expect(selected.map((p) => p.metricName)).toEqual(['sensor.temperature'])
  })

  it('leaves a raw driver property to Advanced: it has no declared meaning, so no role, whatever it claims', () => {
    const selected = selectResidentSeries([
      property(),
      property({ metricName: 'linkquality', displayName: 'Link quality', unit: 'lqi' }),
      property({ metricName: 'rssi', displayName: 'Signal strength', unit: 'dBm' }),
      property({ metricName: 'vendor.offset', displayName: 'Offset', unit: 'celsius', role: 'Reading' }),
    ])

    expect(selected.map((p) => p.metricName)).toEqual(['sensor.temperature'])
  })

  it('keeps the readings and controls a resident actually came for', () => {
    const kept = [
      property({ metricName: 'sensor.humidity', displayName: 'Humidity', unit: 'percent' }),
      property({ metricName: 'outlet.power.power', displayName: 'Power', unit: 'watt' }),
      property({ metricName: 'light.brightness', displayName: 'Brightness', unit: 'percent', role: 'Control' }),
    ]

    expect(selectResidentSeries(kept, true)).toEqual(kept)
  })

  it('leaves out a control when the device is one whose controls hold no state', () => {
    const volume = property({ metricName: 'camera.microphoneVolume', displayName: 'Microphone volume', unit: 'percent', role: 'Control' })

    expect(selectResidentSeries([property(), volume], false).map((p) => p.metricName)).toEqual(['sensor.temperature'])
  })

  it('refuses a name that is really the identifier, and accepts a name the device gave', () => {
    expect(isResidentSafeSeriesName('Temperature', 'sensor.temperature')).toBe(true)
    expect(isResidentSafeSeriesName('Battery level', 'battery')).toBe(true)
    expect(isResidentSafeSeriesName('voltage', 'voltage')).toBe(false)
    expect(isResidentSafeSeriesName('sensor.temperature', 'sensor.temperature')).toBe(false)
    expect(isResidentSafeSeriesName('link_quality', 'lqi')).toBe(false)
    expect(isResidentSafeSeriesName('device.temperature', 'temperature')).toBe(false)
    expect(isResidentSafeSeriesName('', 'temperature')).toBe(false)
    expect(isResidentSafeSeriesName(null, 'temperature')).toBe(false)
  })

  it('selects the resident-safe subset in one pass', () => {
    const selected = selectResidentSeries([
      property(),
      property({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' }),
      property({ metricName: 'voltage', displayName: 'voltage', unit: 'volt' }),
      property({ metricName: 'sensor.humidity', displayName: 'Humidity', unit: 'percent' }),
    ])

    expect(selected.map((p) => p.metricName)).toEqual(['sensor.temperature', 'sensor.humidity'])
  })
})

describe('the unit symbol printed after a series name', () => {
  it('never falls back to the raw unit token', () => {
    expect(seriesUnitSymbol('lqi')).toBe('')
    expect(seriesUnitSymbol('index')).toBe('')
    expect(seriesUnitSymbol('dBm')).toBe('')
    expect(seriesUnitSymbol('decibels_milliwatt')).toBe('')
    expect(seriesUnitSymbol('celsius')).toBe('°C')
    expect(seriesUnitSymbol('percent')).toBe('%')
    expect(seriesUnitSymbol('ppm')).toBe('ppm')
    expect(seriesUnitSymbol(null)).toBe('')
  })
})

describe('the resident surface never fetches what it must not show', () => {
  it('omits radio diagnostics from the chart request', async () => {
    const { getChartData } = stubAnalytics(
      [
        property(),
        property({ metricName: 'sensor.humidity', displayName: 'Humidity', unit: 'percent' }),
        property({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' }),
        property({ metricName: 'rssi', displayName: 'Signal strength', unit: 'dBm', role: 'Diagnostic' }),
      ],
      somePoints,
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(await requestedMetrics(getChartData)).toEqual(['sensor.temperature', 'sensor.humidity'])
  })

  it("asks for a light's level and colour temperature", async () => {
    const light = typedDevicesFixture.find((device) => device.deviceType === 'Light')
    server.use(http.get('/api/devices/bulk', () =>
      HttpResponse.json([{ ...light, id: DEVICE_ID, state: null, capabilities: [], recentCommands: [], unmappedProperties: [] }])))
    const { getChartData } = stubAnalytics(
      [
        property({ metricName: 'light.brightness', displayName: 'Brightness', unit: 'percent', role: 'Control' }),
        property({ metricName: 'light.colorTemperature', displayName: 'Colour temperature', unit: 'kelvin', role: 'Control' }),
      ],
      somePoints,
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(await requestedMetrics(getChartData)).toEqual(['light.brightness', 'light.colorTemperature'])
  })

  it("asks for none of a camera's controls", async () => {
    const camera = typedDevicesFixture.find((device) => device.deviceType === 'Camera') ?? typedDevicesFixture[0]
    server.use(http.get('/api/devices/bulk', () =>
      HttpResponse.json([{ ...camera, id: DEVICE_ID, deviceType: 'Camera', state: null, capabilities: [], recentCommands: [], unmappedProperties: [] }])))
    const { getChartData } = stubAnalytics(
      [
        property(),
        property({ metricName: 'camera.zoom', displayName: 'Zoom', unit: 'percent', role: 'Control' }),
        property({ metricName: 'camera.speakerVolume', displayName: 'Speaker volume', unit: 'percent', role: 'Control' }),
      ],
      somePoints,
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(await requestedMetrics(getChartData)).toEqual(['sensor.temperature'])
  })

  it('omits a metric the producer left named after its own identifier', async () => {
    const { getChartData } = stubAnalytics(
      [property(), property({ metricName: 'voltage', displayName: 'voltage', unit: 'volt' })],
      somePoints,
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(await requestedMetrics(getChartData)).toEqual(['sensor.temperature'])
  })

  it('leaves the operator surface unfiltered — Advanced is where those readings belong', async () => {
    const { getChartData } = stubAnalytics(
      [
        property(),
        property({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' }),
        property({ metricName: 'voltage', displayName: 'voltage', unit: 'volt' }),
      ],
      somePoints,
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} />)

    expect(await requestedMetrics(getChartData)).toEqual([
      'sensor.temperature',
      'sensor.linkQuality',
      'voltage',
    ])
  })

  it('spends its ten-series budget on plottable readings, not on withheld diagnostics', async () => {
    const diagnostics = ['sensor.linkQuality', 'lqi', 'rssi', 'snr', 'signal'].map((metricName) =>
      property({ metricName, displayName: 'Link quality', unit: 'lqi', role: 'Diagnostic' }),
    )
    const readings = ['temperature', 'humidity', 'illuminance', 'pressure', 'co2', 'voc', 'pm1', 'pm25', 'pm10', 'noise'].map(
      (name, index) => property({ metricName: `sensor.${name}`, displayName: `Reading ${index}`, unit: 'celsius' }),
    )
    const { getChartData } = stubAnalytics([...diagnostics, ...readings], somePoints)
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(await requestedMetrics(getChartData)).toEqual(readings.map((p) => p.metricName))
  })
})

describe('what the resident surface says about the readings it withholds', () => {
  it('says nothing about them: a count of readings only invites a search for the others', async () => {
    stubAnalytics(
      [
        property(),
        property({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' }),
        property({ metricName: 'rssi', displayName: 'Signal strength', unit: 'dBm', role: 'Diagnostic' }),
      ],
      somePoints,
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(await screen.findByTestId('device-history-single-reading')).toBeInTheDocument()
    expect(screen.queryByText(/^Showing /)).toBeNull()
  })

  it('keeps the operator caption for the Advanced surface', async () => {
    stubAnalytics(
      Array.from({ length: 14 }, (_, index) =>
        property({ metricName: `sensor.reading${index}`, displayName: `Reading ${index}` }),
      ),
      somePoints,
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} />)

    expect(await screen.findByText('Showing 10 of 14 metrics.')).toBeInTheDocument()
  })

  it('does not claim the device records nothing when everything it records is withheld here', async () => {
    stubAnalytics([property({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' })], somePoints)
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(
      await screen.findByText('This device reports no readings that can be shown here.'),
    ).toBeInTheDocument()
  })

  it('still says the device has no history when it really reports nothing', async () => {
    stubAnalytics([], [])
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(
      await screen.findByText('No historical data available for this device.'),
    ).toBeInTheDocument()
  })
})

describe('the operator caption for readings the ten-series cap leaves out', () => {
  it('is not shown while everything fits', async () => {
    stubAnalytics(
      [
        property(),
        ...Array.from({ length: 2 }, (_, index) =>
          property({ metricName: `sensor.extra${index}`, displayName: `Extra ${index}` }),
        ),
      ],
      somePoints,
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} />)

    await waitFor(() => expect(screen.queryByRole('progressbar')).toBeNull())
    expect(screen.queryByText(/^Showing /)).toBeNull()
  })

  it('is not shown when the single property is withheld, which the surface answers with a placeholder', async () => {
    stubAnalytics([property({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' })], somePoints)
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    await screen.findByText('This device reports no readings that can be shown here.')
    expect(screen.queryByText(/^Showing /)).toBeNull()
  })
})

describe('the History card\'s empty and failed states ("heading copy icon")', () => {
  const PLACEHOLDER_STATES = [
    {
      name: 'the device records nothing',
      heading: 'No history',
      copy: 'No historical data available for this device.',
      role: 'status',
      arrange: () => stubAnalytics([], []),
      surface: 'resident' as const,
    },
    {
      name: 'everything the device records is withheld here',
      heading: 'No history',
      copy: 'This device reports no readings that can be shown here.',
      role: 'status',
      arrange: () =>
        stubAnalytics([property({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' })], somePoints),
      surface: 'resident' as const,
    },
    {
      name: 'the window is empty',
      heading: 'Nothing recorded',
      copy: 'No data in the last 24 hours.',
      role: 'status',
      arrange: () => stubAnalytics([property()], []),
      surface: 'resident' as const,
    },
    {
      name: 'the chart request failed',
      heading: 'History unavailable',
      copy: 'Failed to load history chart.',
      role: 'alert',
      arrange: () => {
        vi.spyOn(apiClient.analytics, 'getNumericProperties').mockResolvedValue([property()] as never)
        vi.spyOn(apiClient.analytics, 'getChartData').mockRejectedValue(new Error('boom'))
      },
      surface: 'resident' as const,
    },
  ]

  it.each(PLACEHOLDER_STATES)('$name → heading + copy + icon, not a blank box', async (state) => {
    state.arrange()
    const { container } = renderChart(
      <DeviceHistoryChart deviceId={DEVICE_ID} surface={state.surface} timeRangeHours={24} />,
    )

    const placeholder = await screen.findByTestId('device-history-placeholder')
    expect(within(placeholder).getByText(state.heading)).toBeInTheDocument()
    expect(within(placeholder).getByText(state.copy)).toBeInTheDocument()
    const icon = placeholder.querySelector('svg')
    expect(icon, 'the placeholder has no icon — an empty state needs heading + copy + ICON').not.toBeNull()
    expect(icon).toHaveAttribute('aria-hidden', 'true')
    expect(placeholder).toHaveAttribute('role', state.role)
    expect(container.innerHTML).not.toMatch(/#[0-9a-f]{3,8}\b/i)
  })

  it('proves the icon and heading assertions can fail, on a bare shape', () => {
    const bare = document.createElement('div')
    bare.innerHTML = '<p>No historical data available for this device.</p>'
    expect(bare.querySelector('svg'), 'the bare shape has an icon — the icon check has no teeth').toBeNull()
    expect(bare.getAttribute('role'), 'the bare shape has a role — the role check has no teeth').toBeNull()
    expect(
      within(bare).queryByText('No history'),
      'the bare shape already has a heading — the heading check has no teeth',
    ).toBeNull()
  })
})

describe('no protocol identifier reaches the rendered card', () => {
  it('leaks neither a diagnostic name nor a raw unit token into the DOM', async () => {
    stubAnalytics(
      [
        property(),
        property({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' }),
        property({ metricName: 'rssi', displayName: 'rssi', unit: 'dBm', role: 'Diagnostic' }),
      ],
      somePoints,
    )
    const { container } = renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)
    await screen.findByTestId('device-history-single-reading')

    const rendered = `${container.textContent ?? ''} ${container.innerHTML}`
    for (const banned of ['linkQuality', 'rssi', 'lqi', 'dBm', DEVICE_ID]) {
      expect(rendered, `a protocol identifier leaked into the resident chart: ${banned}`).not.toContain(banned)
    }
  })
})

describe('the window the empty state names', () => {
  it('speaks the same words as every range the picker offers', async () => {
    for (const option of HISTORY_RANGE_OPTIONS) {
      stubAnalytics([property()], [])
      const { unmount } = renderChart(
        <DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" timeRangeHours={option.hours} />,
      )

      const copy = await screen.findByText(/No data in the/i)
      expect(
        copy.textContent?.toLowerCase(),
        `the picker offers "${option.label}" (${option.hours}h) but the empty state says ` +
          `"${copy.textContent}" — the resident picked one window and is told about another`,
      ).toContain(option.label.toLowerCase())

      unmount()
    }
  })
})

describe('which chart a resident sees first', () => {
  const lineOf = (valueOffset: number) =>
    Array.from({ length: 3 }, (_, i) => ({
      bucket: new Date(Date.now() - (2 - i) * 600_000).toISOString(),
      value: 100 + valueOffset + i,
    }))
  const outlet = [
    property({ metricName: 'outlet.power.current', displayName: 'Current', unit: 'ampere' }),
    property({ metricName: 'outlet.power.voltage', displayName: 'Voltage', unit: 'volt' }),
    property({ metricName: 'outlet.power.power', displayName: 'Power', unit: 'watt' }),
  ]
  const legendNames = () =>
    screen.getAllByTestId('device-history-legend').flatMap((legend) => [...legend.querySelectorAll('button')].map((b) => b.textContent))

  it('opens on the main reading and keeps the others behind "More readings"', async () => {
    stubAnalytics(outlet, lineOf(0))
    const user = setupUser()
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    const more = await screen.findByRole('button', { name: 'More readings' })
    expect(legendNames()).toEqual(['Power (W)'])
    expect(more).toHaveAttribute('aria-expanded', 'false')

    await user.click(more)

    expect(legendNames()).toEqual(['Power (W)', 'Current (A)', 'Voltage (V)'])
    expect(screen.getByRole('button', { name: 'Fewer readings' })).toHaveAttribute('aria-expanded', 'true')
  })

  it('opens on a reading that has data, not on a more important one that has none in the window', async () => {
    stubAnalytics(
      [
        property({ metricName: 'sensor.soilMoisture', displayName: 'Soil moisture', unit: 'percent' }),
        property({ metricName: 'sensor.temperature', displayName: 'Temperature', unit: 'celsius' }),
      ],
      (metricName) => (metricName === 'sensor.temperature' ? lineOf(0) : []),
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    await screen.findByTestId('device-history-legend')
    expect(legendNames()).toEqual(['Temperature (°C)'])
    expect(screen.queryByText('Not enough data in this window.')).toBeNull()
    expect(screen.queryByRole('button', { name: /readings$/ })).toBeNull()
  })

  it('names a series without data once on the operator surface, instead of a legend over nothing', async () => {
    stubAnalytics(
      [
        property({ metricName: 'sensor.soilMoisture', displayName: 'Soil moisture', unit: 'percent' }),
        property({ metricName: 'sensor.temperature', displayName: 'Temperature', unit: 'celsius' }),
      ],
      (metricName) => (metricName === 'sensor.temperature' ? lineOf(0) : []),
    )
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} />)

    expect(await screen.findByText('No readings in this window: Soil moisture.')).toBeInTheDocument()
    expect(legendNames()).toEqual(['Temperature (°C)'])
    expect(screen.queryByText('Not enough data in this window.')).toBeNull()
  })

  it('offers no disclosure when there is only one chart', async () => {
    stubAnalytics([outlet[2]], lineOf(0))
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    await screen.findByTestId('device-history-legend')
    expect(screen.queryByRole('button', { name: /readings$/ })).toBeNull()
  })

  it('names the readings as the tiles do', async () => {
    stubAnalytics(
      [
        property({ metricName: 'sensor.co2', displayName: 'Co2', unit: 'ppm' }),
        property({ metricName: 'sensor.temperature', displayName: 'Temperature', unit: 'celsius' }),
      ],
      lineOf(0),
    )
    const user = setupUser()
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    await user.click(await screen.findByRole('button', { name: 'More readings' }))

    expect(legendNames()).toEqual(['Temperature (°C)', 'CO₂ (ppm)'])
  })

  it('states a lone reading instead of drawing a chart of one dot', async () => {
    stubAnalytics([property()], somePoints)
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(await screen.findByText(/^Temperature: 21\.5 °C at /)).toBeInTheDocument()
    expect(document.querySelector('.recharts-responsive-container')).toBeNull()
  })

  it('draws a commanded value that did not change in the window, and states no reading time for it', async () => {
    const windowStart = new Date(Date.now() - 3600_000).toISOString()
    stubAnalytics([property({ metricName: 'light.brightness', displayName: 'Brightness', unit: 'percent' })], [], {
      interpolation: 'step',
      carryIn: { bucket: windowStart, value: 80 },
      heldUntilUtc: new Date().toISOString(),
    })
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(await screen.findByTestId('device-history-unit-chart')).toBeInTheDocument()
    expect(screen.queryByTestId('device-history-single-reading')).toBeNull()
    expect(screen.queryByText(/ at \d/)).toBeNull()
  })

  it('says nothing of a value carried in from before the window when it is not held', async () => {
    stubAnalytics([property({ metricName: 'light.brightness', displayName: 'Brightness', unit: 'percent' })], [], {
      interpolation: 'step',
      carryIn: { bucket: new Date(Date.now() - 3600_000).toISOString(), value: 80 },
    })
    renderChart(<DeviceHistoryChart deviceId={DEVICE_ID} surface="resident" />)

    expect(await screen.findByText(/^No data in the /)).toBeInTheDocument()
    expect(screen.queryByTestId('device-history-single-reading')).toBeNull()
  })
})
