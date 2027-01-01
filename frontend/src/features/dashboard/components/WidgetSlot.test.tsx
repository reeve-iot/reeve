import { screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/apiErrors'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { http, HttpResponse } from 'msw'
import type { RemovedTarget } from '../removedTargets'
import type { CameraWidget, DeviceWidget, HelperCounterWidget, HistoricalChartWidget, WeatherWidget, Widget } from '../types'
import { WidgetSlot } from './WidgetSlot'

const REMOVED = '99999999-9999-4999-8999-999999999901'
const KEPT = '99999999-9999-4999-8999-999999999902'
const HELPER = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'

const chart: HistoricalChartWidget = {
  id: 'chart',
  type: 'historicalChart',
  label: 'Climate',
  timeRangeHours: 24,
  series: [
    { id: 's1', deviceId: REMOVED, metricName: 'temperature', color: null },
    { id: 's2', deviceId: KEPT, metricName: 'temperature', color: null },
  ],
}

const camera: CameraWidget = {
  id: 'cam',
  type: 'camera',
  label: 'Porch',
  cameras: [{ id: 'c1', label: 'Porch', source: 'device', deviceId: REMOVED, url: '', streamType: 'snapshot', refreshIntervalSeconds: 5 }],
}

const device: DeviceWidget = { id: 'dev', type: 'device', label: 'Lamp', deviceId: REMOVED, hiddenCapabilities: [] }

const counter: HelperCounterWidget = { id: 'cnt', type: 'helperCounter', label: 'Presses', helperId: HELPER }

function renderSlot(widget: Widget, options: { isEditMode?: boolean; removedTargets?: readonly RemovedTarget[]; onDelete?: () => void } = {}) {
  return render(
    <WidgetSlot
      widget={widget}
      containerId="leaf"
      isEditMode={options.isEditMode ?? false}
      onConfigure={() => {}}
      onDelete={options.onDelete ?? (() => {})}
      removedTargets={options.removedTargets}
    />,
  )
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('WidgetSlot — removed devices and helpers', () => {
  it('says which chart series lost their device, from the dashboard read', () => {
    vi.spyOn(apiClient.analytics, 'getChartData').mockReturnValue(new Promise(() => {}))

    renderSlot(chart, { removedTargets: [{ kind: 'device', targetId: REMOVED, part: 's1' }] })

    expect(screen.getByTestId('widget-target-removed')).toHaveTextContent('1 series on a removed device')
    expect(screen.queryByRole('button', { name: 'Remove widget' })).not.toBeInTheDocument()
  })

  it('says a camera tile lost its device', () => {
    renderSlot(camera, { removedTargets: [{ kind: 'device', targetId: REMOVED, part: 'c1' }] })

    expect(screen.getByTestId('widget-target-removed')).toHaveTextContent('Camera device removed')
  })

  it('offers removing the widget only while the dashboard is edited', async () => {
    vi.spyOn(apiClient.analytics, 'getChartData').mockReturnValue(new Promise(() => {}))
    const onDelete = vi.fn()

    renderSlot(chart, { isEditMode: true, onDelete, removedTargets: [{ kind: 'device', targetId: REMOVED, part: 's1' }] })
    await setupUser().click(screen.getByRole('button', { name: 'Remove widget' }))

    expect(onDelete).toHaveBeenCalledOnce()
  })

  it('drops a removed device the edited widget no longer names', () => {
    vi.spyOn(apiClient.analytics, 'getChartData').mockReturnValue(new Promise(() => {}))
    const repointed: HistoricalChartWidget = { ...chart, series: [chart.series[1]] }

    renderSlot(repointed, { isEditMode: true, removedTargets: [{ kind: 'device', targetId: REMOVED, part: 's1' }] })

    expect(screen.queryByTestId('widget-target-removed')).not.toBeInTheDocument()
  })

  it('says a device widget lost its device when its own read finds it gone, without the id', async () => {
    renderSlot(device)

    expect(await screen.findByTestId('widget-target-removed')).toHaveTextContent('Device removed')
    expect(screen.queryByText(new RegExp(REMOVED))).not.toBeInTheDocument()
  })

  it('keeps a forbidden device a load error, not a removal', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockRejectedValue(new ApiError('Forbidden', 403))

    renderSlot(device)

    expect(await screen.findByText(/Error loading device/i)).toBeInTheDocument()
    expect(screen.queryByTestId('widget-target-removed')).not.toBeInTheDocument()
  })

  it.each<[string, Widget]>([
    ['boolean', { id: 'b', type: 'helperBoolean', label: null, helperId: HELPER }],
    ['number', { id: 'n', type: 'helperNumber', label: null, helperId: HELPER }],
    ['counter', counter],
  ])('says a %s helper widget lost its helper', async (_name, widget) => {
    vi.spyOn(apiClient.helpers, 'get').mockRejectedValue(new ApiError('Helper not found', 404, 'helper.not-found'))

    renderSlot(widget, { isEditMode: true })

    expect(await screen.findByTestId('widget-target-removed')).toHaveTextContent('Helper removed')
    expect(screen.getByRole('button', { name: 'Remove widget' })).toBeInTheDocument()
  })

  it('keeps a forbidden helper a load error, not a removal', async () => {
    vi.spyOn(apiClient.helpers, 'get').mockRejectedValue(new ApiError('Forbidden', 403))

    renderSlot(counter)

    expect(await screen.findByText('Helper could not be loaded')).toBeInTheDocument()
    expect(screen.queryByTestId('widget-target-removed')).not.toBeInTheDocument()
  })
})

describe('WidgetSlot — a widget that fails to render', () => {
  it('shows the failure in its own tile instead of taking the dashboard down', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => {})
    server.use(http.get('https://api.open-meteo.com/v1/forecast', () => HttpResponse.json({ current: {} })))
    const weather: WeatherWidget = { id: 'wx', type: 'weather', label: 'Garden weather', latitude: 52.2, longitude: 21, units: 'metric' }

    renderSlot(weather)

    expect(await screen.findByText('This widget could not be shown.')).toBeInTheDocument()
    expect(screen.getByText('Garden weather')).toBeInTheDocument()
  })
})
