import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import type React from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import type { HistoricalChartRequest, NumericDevicePropertyResponse } from '../../../contracts/generated/dashboards'
import { apiClient } from '../../../lib/api'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { HISTORY_RANGE_OPTIONS } from '../components/historyRanges'
import { BasicDeviceHistoryCard } from './BasicDeviceHistoryCard'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const DEVICE_ID = '11111111-2222-3333-4444-555555555555'
const OTHER_DEVICE_ID = '99999999-8888-7777-6666-555555555555'

const DEVICE = {
  id: DEVICE_ID,
  deviceType: 'Sensor',
  sourceId: '0x00124b0022aa55bb',
  friendlyName: 'Hallway sensor',
  roomId: null,
  roomName: 'Hallway',
  availability: 'Online',
  capturedAtUtc: new Date().toISOString(),
  lastSeenAtUtc: new Date().toISOString(),
  freshness: 'Stale',
  isControllable: false,
  effectiveAccess: {
    deviceId: DEVICE_ID,
    canView: true,
    canControl: false,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  availabilityDescriptor: null,
  canonicalState: null,
  pluginTypeId: 'reeve.zigbee2mqtt',
  pluginDisplayName: 'Zigbee2MQTT',
  unmappedProperties: [],
} as unknown as TypedDeviceSummary

function numericProperty(overrides: Partial<NumericDevicePropertyResponse> = {}): NumericDevicePropertyResponse {
  return {
    deviceId: DEVICE_ID,
    deviceFriendlyName: 'Hallway sensor',
    metricName: 'sensor.temperature',
    displayName: 'Temperature',
    unit: 'celsius',
    ...overrides,
  } as NumericDevicePropertyResponse
}

function stubAnalytics(properties: NumericDevicePropertyResponse[], points: { bucket: string; value: number }[]) {
  const getNumericProperties = vi
    .spyOn(apiClient.analytics, 'getNumericProperties')
    .mockResolvedValue(properties as never)
  const getChartData = vi.spyOn(apiClient.analytics, 'getChartData').mockResolvedValue({
    fromUtc: new Date(Date.now() - 3600_000).toISOString(),
    toUtc: new Date().toISOString(),
    bucketInterval: '5 minutes',
    series: properties.map((property) => ({
      deviceId: property.deviceId,
      deviceFriendlyName: property.deviceFriendlyName,
      metricName: property.metricName,
      displayName: property.displayName,
      unit: property.unit,
      points,
    })),
  } as never)
  return { getNumericProperties, getChartData }
}

function renderCard(ui: React.ReactElement) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <QueryClientProvider client={client}>
      <AppThemeProvider>{ui}</AppThemeProvider>
    </QueryClientProvider>,
  )
}

beforeEach(() => {
  stubAnalytics([numericProperty()], [{ bucket: new Date().toISOString(), value: 21.5 }])
})

describe('shell of the card', () => {
  it('renders the heading, the icon and the range switch', async () => {
    renderCard(<BasicDeviceHistoryCard device={DEVICE} />)

    expect(screen.getByRole('heading', { name: 'History' })).toBeInTheDocument()
    expect(screen.getByTestId('basic-history-icon')).toBeInTheDocument()
    expect(await screen.findByLabelText('History range')).toBeInTheDocument()
  })

  it('offers exactly the shared range options, and no invented window', async () => {
    const user = setupUser()
    renderCard(<BasicDeviceHistoryCard device={DEVICE} />)

    await user.click(screen.getByLabelText('History range'))
    const options = await screen.findAllByRole('option')

    expect(options.map((option) => option.textContent)).toEqual(
      HISTORY_RANGE_OPTIONS.map((option) => option.label),
    )
  })

  it('starts on the same default window as the Advanced page', () => {
    renderCard(<BasicDeviceHistoryCard device={DEVICE} />)

    expect(screen.getByLabelText('History range')).toHaveTextContent('Last 24 hours')
  })
})

describe('reuse of the existing chart + its data path', () => {
  it('asks the analytics chart endpoint for THIS device only', async () => {
    const { getChartData } = stubAnalytics(
      [numericProperty(), numericProperty({ deviceId: OTHER_DEVICE_ID, metricName: 'sensor.humidity' })],
      [{ bucket: new Date().toISOString(), value: 21.5 }],
    )
    renderCard(<BasicDeviceHistoryCard device={DEVICE} />)

    await waitFor(() => expect(getChartData).toHaveBeenCalled())
    const request = getChartData.mock.calls[0][0] as HistoricalChartRequest
    expect(request.series).toEqual([{ deviceId: DEVICE_ID, metricName: 'sensor.temperature' }])
  })

  it('moves the reused chart onto the selected window', async () => {
    const user = setupUser()
    const { getChartData } = stubAnalytics(
      [numericProperty()],
      [{ bucket: new Date().toISOString(), value: 21.5 }],
    )
    renderCard(<BasicDeviceHistoryCard device={DEVICE} />)

    await waitFor(() => expect(getChartData).toHaveBeenCalledTimes(1))
    const firstWindowHours = windowHours(getChartData.mock.calls[0][0] as HistoricalChartRequest)
    expect(firstWindowHours).toBeCloseTo(24, 0)

    await user.click(screen.getByLabelText('History range'))
    await user.click(await screen.findByRole('option', { name: 'Last 6 hours' }))

    await waitFor(() => expect(getChartData).toHaveBeenCalledTimes(2))
    expect(windowHours(getChartData.mock.calls[1][0] as HistoricalChartRequest)).toBeCloseTo(6, 0)
  })
})

describe('empty state', () => {
  it('shows heading + icon + the reused no-data copy for a device with no telemetry at all', async () => {
    stubAnalytics([], [])
    renderCard(<BasicDeviceHistoryCard device={DEVICE} />)

    const card = await screen.findByTestId('basic-history-card')
    expect(within(card).getByRole('heading', { name: 'History' })).toBeInTheDocument()
    expect(within(card).getByTestId('basic-history-icon')).toBeInTheDocument()
    expect(
      await within(card).findByText('No historical data available for this device.'),
      'the reused chart no longer contributes the no-data copy, so the card has an empty body',
    ).toBeInTheDocument()
  })

  it('shows the reused window-empty copy when the device has metrics but the window has no points', async () => {
    stubAnalytics([numericProperty()], [])
    renderCard(<BasicDeviceHistoryCard device={DEVICE} />)

    expect(await screen.findByText(/No data in the last 24 hours\./)).toBeInTheDocument()
  })

  it('never renders a chart surface for a device with no telemetry', async () => {
    stubAnalytics([], [])
    const { container } = renderCard(<BasicDeviceHistoryCard device={DEVICE} />)

    await screen.findByText('No historical data available for this device.')
    expect(container.querySelector('.recharts-wrapper')).toBeNull()
    expect(container.querySelector('.recharts-responsive-container')).toBeNull()
  })
})

describe('the reused chart is mounted on its RESIDENT surface', () => {
  it('never asks for the device\'s radio diagnostics', async () => {
    const { getChartData } = stubAnalytics(
      [
        numericProperty(),
        numericProperty({ metricName: 'linkquality', displayName: 'Link quality', unit: 'lqi' }),
        numericProperty({ metricName: 'rssi', displayName: 'Signal strength', unit: 'dBm' }),
        numericProperty({ metricName: 'sensor.linkQuality', displayName: 'Link quality', unit: 'lqi' }),
      ],
      [{ bucket: new Date().toISOString(), value: 21.5 }],
    )
    renderCard(<BasicDeviceHistoryCard device={DEVICE} />)

    await waitFor(() => expect(getChartData).toHaveBeenCalled())
    const request = getChartData.mock.calls[0][0] as HistoricalChartRequest
    expect(
      request.series.map((series) => series.metricName),
      'the History card mounted the chart on its operator surface, so radio diagnostics are plotted for a resident',
    ).toEqual(['sensor.temperature'])
  })
})

describe('no technical field of the card\'s own', () => {
  it('renders neither the device id, the source id nor the plugin name', async () => {
    renderCard(<BasicDeviceHistoryCard device={DEVICE} />)
    await screen.findByLabelText('History range')

    const rendered = `${document.body.textContent ?? ''} ${document.body.innerHTML}`
    for (const banned of [DEVICE_ID, '0x00124b0022aa55bb', 'reeve.zigbee2mqtt', 'Zigbee2MQTT', 'Stale']) {
      expect(rendered, `technical field leaked into the History card: ${banned}`).not.toContain(banned)
    }
  })
})

function windowHours(request: HistoricalChartRequest): number {
  return (Date.parse(request.toUtc) - Date.parse(request.fromUtc)) / 3600_000
}
