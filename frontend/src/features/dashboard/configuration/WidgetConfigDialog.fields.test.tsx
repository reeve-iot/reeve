import { useState } from 'react'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/apiErrors'
import { WidgetConfigDialog } from './WidgetConfigDialog'
import type { Widget } from '../types'

const DEVICE = '3f2a1b4c-5d6e-4f70-8a91-b2c3d4e5f607'

const lamp = { id: DEVICE, deviceType: 'Light', friendlyName: 'Lamp' }

const text: Widget = { id: 'w', type: 'text', label: null, content: 'Hello', fontSize: 'medium', fontStyle: 'normal' }
const device: Widget = { id: 'w', type: 'device', label: 'Lamp', deviceId: DEVICE, hiddenCapabilities: ['b'] }
const clock: Widget = { id: 'w', type: 'clock', label: null, format: 'digital', timezone: null }
const statCard: Widget = { id: 'w', type: 'statCard', label: null, title: 'T', value: 'V', subtitle: 'S' }
const image: Widget = { id: 'w', type: 'image', label: null, url: '' }
const link: Widget = { id: 'w', type: 'link', label: null, href: '/', external: false }
const chart: Widget = { id: 'w', type: 'historicalChart', label: null, timeRangeHours: 24, series: [] }
const table: Widget = { id: 'w', type: 'statisticsTable', label: null, timeRangeHours: 24, series: [], metrics: ['min'] }
const map: Widget = {
  id: 'w', type: 'map', label: null, centerLat: 52, centerLng: 21, zoom: 13, showLocations: false,
  showGeofences: false, historyHours: 0, tileUrl: null, tileAttribution: null,
}
const camera: Widget = { id: 'w', type: 'camera', label: null, cameras: [] }
const twoCameras: Widget = {
  id: 'w',
  type: 'camera',
  label: null,
  cameras: [
    { id: 'one', label: 'Porch', url: 'a', streamType: 'snapshot', refreshIntervalSeconds: 30 },
    { id: 'two', label: 'Yard', url: 'b', streamType: 'mjpeg', refreshIntervalSeconds: 30 },
  ],
}
const utility: Widget = {
  id: 'w', type: 'utility', label: null, utilityTypes: ['Electricity'], meterIds: null, tariffPlanId: null,
  granularity: 'Hour', groupBy: 'UtilityType', displayMode: 'both', includeFixedCosts: true, periodMode: 'month',
  billingCycleDay: 1, showProjection: true, showComparison: true, multiMeter: false, budgetLimit: null,
}
const scene: Widget = { id: 'w', type: 'scene', label: null, sceneId: '' }
const weather: Widget = { id: 'w', type: 'weather', label: null, latitude: 52, longitude: 21, units: 'metric' }
const room: Widget = { id: 'w', type: 'room', label: null, roomId: '' }
const helper: Widget = { id: 'w', type: 'helperNumber', label: 'Helper Number', helperId: '' }
const custom: Widget = { id: 'w', type: 'custom', label: 'Custom Widget', config: {}, dataBindings: {} }

const helpers = [
  { id: 'n1', type: 'Number', name: 'target', displayName: 'Target' },
  { id: 'n2', type: 'Number', name: 'limit', displayName: 'Limit' },
  { id: 'b1', type: 'Boolean', name: 'away', displayName: 'Away' },
]

const installed = [
  { installationId: 'inst', repositoryId: 'repo', widgetId: 'light', displayName: 'Light Group', installedVersion: '1.0.0' },
]

beforeEach(() => {
  queryClient.clear()
  vi.restoreAllMocks()
  vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([lamp] as never)
  vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockResolvedValue([
    { ...lamp, capabilities: [{ capabilityKey: 'a', displayName: 'Power' }, { capabilityKey: 'b', displayName: 'Brightness' }] },
  ] as never)
  vi.spyOn(apiClient.analytics, 'getNumericProperties').mockResolvedValue([])
  vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([{ id: 'sc', name: 'Evening' }] as never)
  vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([{ id: 'r1', name: 'Hall' }] as never)
  vi.spyOn(apiClient.helpers, 'list').mockResolvedValue(helpers as never)
  vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue([])
  vi.spyOn(apiClient.home, 'get').mockRejectedValue(new ApiError('Forbidden', 403))
  vi.spyOn(apiClient.widgets, 'getInstalledChoices').mockResolvedValue(installed)
  vi.spyOn(apiClient.widgets, 'getInstalledManifest').mockReturnValue(new Promise(() => {}))
})

function open(widget: Widget, removedDeviceIds?: ReadonlySet<string>) {
  const onSave = vi.fn()
  const onClose = vi.fn()
  const user = setupUser()
  let show: (next: Widget | null) => void = () => {}
  function Host() {
    const [shown, setShown] = useState<Widget | null>(widget)
    show = setShown
    return (
      <WidgetConfigDialog
        open={shown !== null}
        widget={shown}
        onClose={onClose}
        onSave={onSave}
        removedDeviceIds={removedDeviceIds}
      />
    )
  }
  render(<Host />)
  const reopen = (next: Widget | null) => act(() => show(next))
  const save = async () => {
    await user.click(screen.getByRole('button', { name: 'Save changes' }))
    return JSON.stringify(onSave.mock.calls.at(-1)?.[0])
  }
  const choose = async (current: string, option: string | RegExp) => {
    await user.click(screen.getByText(current, { selector: '[role="combobox"]' }))
    await user.click(await screen.findByRole('option', { name: option }))
  }
  const type = (label: string | RegExp, value: string) =>
    fireEvent.change(screen.getByLabelText(label), { target: { value } })
  return { user, onSave, onClose, save, choose, type, reopen }
}

const saved = (widget: Widget, updates: object) => JSON.stringify({ ...widget, ...updates })

describe('WidgetConfigDialog — what every widget shares', () => {
  it.each<[string, Widget, string]>([
    ['text', text, 'Text'],
    ['statistics table', table, 'StatisticsTable'],
  ])('offers the type of a %s widget as the label placeholder', (_name, widget, placeholder) => {
    open(widget)

    expect(screen.getByRole('textbox', { name: 'Label override' })).toHaveAttribute('placeholder', placeholder)
  })

  it('saves a typed label and clears it back to null', async () => {
    const { save, type } = open(text)

    type('Label override', 'Notes')
    expect(await save()).toBe(saved(text, { label: 'Notes' }))
    type('Label override', '')
    expect(await save()).toBe(saved(text, { label: null }))
  })

  it('saves nothing on cancel', async () => {
    const { user, onSave, onClose } = open(text)

    await user.click(screen.getByRole('button', { name: 'Cancel' }))

    expect(onClose).toHaveBeenCalledOnce()
    expect(onSave).not.toHaveBeenCalled()
  })

  it('starts again from the widget it is handed', () => {
    const { reopen, type } = open(text)
    type('Content', 'Draft')

    reopen(image)

    expect(screen.getByLabelText('Image URL')).toBeInTheDocument()
    expect(screen.queryByLabelText('Content')).not.toBeInTheDocument()
  })
})

describe('WidgetConfigDialog — the settings of each type', () => {
  it('hides and shows capabilities of a device', async () => {
    const { user, save } = open(device)

    expect(await screen.findByRole('checkbox', { name: 'Brightness' })).toBeChecked()
    await user.click(screen.getByRole('checkbox', { name: 'Power' }))
    expect(await save()).toBe(saved(device, { hiddenCapabilities: ['b', 'a'] }))
    await user.click(screen.getByRole('checkbox', { name: 'Brightness' }))
    expect(await save()).toBe(saved(device, { hiddenCapabilities: ['a'] }))
  })

  it('says a device without capabilities has none', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockResolvedValue([{ ...lamp, capabilities: [] }] as never)
    open(device)

    expect(await screen.findByText('No capabilities found for this device.')).toBeInTheDocument()
  })

  it('keeps the hidden capabilities while the device is still being read', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockReturnValue(new Promise(() => {}))
    const { save } = open(device)

    expect(screen.getByRole('progressbar', { name: 'Loading capabilities' })).toBeInTheDocument()
    expect(screen.queryByText('No capabilities found for this device.')).not.toBeInTheDocument()
    expect(await save()).toBe(saved(device, {}))
  })

  it('says the capabilities are unavailable when the device cannot be read, and keeps the hidden ones', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockRejectedValue(new ApiError('Server error', 500))
    const { save } = open(device)

    expect(await screen.findByText('Device capabilities unavailable.', {}, { timeout: 5_000 })).toBeInTheDocument()
    expect(screen.queryByText('No capabilities found for this device.')).not.toBeInTheDocument()
    expect(await save()).toBe(saved(device, {}))
  })

  it('edits a text widget', async () => {
    const { save, choose, type } = open(text)

    type('Content', 'Bye')
    await choose('Medium', 'Large')
    await choose('Normal', 'Italic')

    expect(await save()).toBe(saved(text, { content: 'Bye', fontSize: 'large', fontStyle: 'italic' }))
  })

  it('edits a clock and warns about a time zone the browser does not know', async () => {
    const { user, save, type } = open(clock)
    const warning = 'Not a time zone this browser knows: the clock shows the home time zone instead.'

    await user.click(screen.getByRole('radio', { name: 'Analog' }))
    type('Timezone (IANA)', 'Nowhere/Never')
    expect(screen.getByText(warning)).toBeInTheDocument()
    expect(await save()).toBe(saved(clock, { format: 'analog', timezone: 'Nowhere/Never' }))
    type('Timezone (IANA)', 'Europe/Prague')
    expect(screen.queryByText(warning)).not.toBeInTheDocument()
    type('Timezone (IANA)', '')
    expect(await save()).toBe(saved(clock, { format: 'analog', timezone: null }))
  })

  it('edits a stat card', async () => {
    const { save, type } = open(statCard)

    type('Title', 'a')
    type('Value', 'b')
    type('Subtitle', 'c')

    expect(await save()).toBe(saved(statCard, { title: 'a', value: 'b', subtitle: 'c' }))
  })

  it('edits the address of an image', async () => {
    const { save, type } = open(image)

    type('Image URL', 'https://example.com/a.png')

    expect(await save()).toBe(saved(image, { url: 'https://example.com/a.png' }))
  })

  it('edits a link', async () => {
    const { user, save, type } = open(link)

    type('URL / path', '/app')
    await user.click(screen.getByRole('checkbox', { name: 'Open in new tab (external)' }))

    expect(await save()).toBe(saved(link, { href: '/app', external: true }))
  })

  it('edits the time range and series of a chart, offering a colour', async () => {
    const { user, save, choose } = open(chart)

    await choose('Last 24 hours', 'Last 7 days')
    await user.click(screen.getByRole('button', { name: /add series/i }))

    const result = JSON.parse(await save())
    expect(result.timeRangeHours).toBe(168)
    expect(result.series).toHaveLength(1)
    expect(result.series[0].color).not.toBeNull()
  })

  it('edits the time range, metrics and series of a statistics table, without colours', async () => {
    const { user, save, choose } = open(table)

    await choose('Last 24 hours', 'Last 30 days')
    await user.click(screen.getByRole('checkbox', { name: 'P95' }))
    await user.click(screen.getByRole('checkbox', { name: 'Min' }))
    await user.click(screen.getByRole('button', { name: /add series/i }))

    const result = JSON.parse(await save())
    expect(result.timeRangeHours).toBe(720)
    expect(result.metrics).toEqual(['p95'])
    expect(result.series[0].color).toBeNull()
  })

  it.each<[string, Widget]>([['chart', chart], ['statistics table', table]])(
    'marks a series of a %s on a removed device',
    async (_name, widget) => {
      const series = [{ id: 's', deviceId: DEVICE, metricName: 'temperature', color: null }]
      open({ ...widget, series } as Widget, new Set([DEVICE]))

      expect(await screen.findByText(/removed/i)).toBeInTheDocument()
    },
  )

  it('edits a map', async () => {
    const { user, save, type } = open(map)

    type(/Center latitude/, '10.5')
    type(/Center longitude/, '20')
    type('Zoom level', '5')
    await user.click(screen.getByRole('checkbox', { name: 'Show user locations' }))
    await user.click(screen.getByRole('checkbox', { name: 'Show geofences' }))
    type('Location history (hours)', '500')

    expect(screen.getByText('0 = disabled, 1–168 hours')).toBeInTheDocument()
    expect(await save()).toBe(
      saved(map, { centerLat: 10.5, centerLng: 20, zoom: 5, showLocations: true, showGeofences: true, historyHours: 168 }),
    )
  })

  it('refuses to save a map with an empty centre', () => {
    const { type } = open(map)

    type(/Center latitude/, '')

    expect(screen.getByRole('button', { name: 'Save changes' })).toBeDisabled()
  })

  it('adds, edits, reorders and removes cameras', async () => {
    const { user, save } = open(camera)

    expect(screen.getByText('No cameras added. Click "Add camera" to get started.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Add camera' }))
    await user.click(screen.getByRole('button', { name: 'Add camera' }))

    const added = JSON.parse(await save()).cameras
    expect(added.map((entry: object) => JSON.stringify({ ...entry, id: undefined }))).toEqual(
      ['Camera 1', 'Camera 2'].map((label) =>
        JSON.stringify({ label, url: '', streamType: 'snapshot', refreshIntervalSeconds: 30 }),
      ),
    )
    expect(screen.getByLabelText('Grid columns')).toHaveValue(2)
  })

  it('moves and removes camera entries and keeps the grid columns', async () => {
    const { user, save, type } = open(twoCameras)

    expect(screen.getByRole('button', { name: 'Add camera' })).toBeInTheDocument()
    expect(screen.getByText('Auto-calculated if not set')).toBeInTheDocument()
    expect(screen.getAllByRole('button', { name: 'move camera up' })[0]).toBeDisabled()
    expect(screen.getAllByRole('button', { name: 'move camera down' })[1]).toBeDisabled()
    await user.click(screen.getAllByRole('button', { name: 'move camera down' })[0]!)
    expect(JSON.parse(await save()).cameras.map((entry: { id: string }) => entry.id)).toEqual(['two', 'one'])
    await user.click(screen.getAllByRole('button', { name: 'remove camera' })[0]!)
    type('Grid columns', '0')
    const result = JSON.parse(await save())
    expect(result.cameras.map((entry: { id: string }) => entry.id)).toEqual(['one'])
    expect(result.gridColumns).toBe(1)
  })

  it('edits a URL camera by its stream type', async () => {
    const { save, choose, type } = open({ ...twoCameras, cameras: [(twoCameras as { cameras: object[] }).cameras[0]] } as Widget)

    expect(screen.getByLabelText('URL')).toHaveAttribute('placeholder', 'https://your-camera.local/snapshot.jpg')
    type('Label', 'Gate')
    type('Refresh interval (seconds)', '0')
    type('Linked device ID (for motion badge)', 'motion')
    expect(JSON.parse(await save()).cameras[0]).toMatchObject({ label: 'Gate', refreshIntervalSeconds: 1, deviceId: 'motion' })
    type('Linked device ID (for motion badge)', '')
    await choose('Snapshot (auto-refresh)', 'HLS')
    expect(screen.getByLabelText('URL')).toHaveAttribute('placeholder', 'https://your-camera.local/stream.m3u8')
    expect(screen.queryByLabelText('Refresh interval (seconds)')).not.toBeInTheDocument()
    expect(JSON.parse(await save()).cameras[0]).not.toHaveProperty('deviceId')
  })

  it('says there are no camera devices to pick', async () => {
    const { choose } = open({ ...twoCameras, cameras: [(twoCameras as { cameras: object[] }).cameras[0]] } as Widget)

    await choose('URL', 'Camera device')

    expect(await screen.findByText('No camera devices are paired yet.')).toBeInTheDocument()
  })

  it('edits the period, grouping and display of a utility widget', async () => {
    const { user, save, choose, type } = open(utility)

    await choose('Calendar month', 'Billing cycle')
    type('Billing cycle start day', '40')
    await choose('Hour', 'Billing period')
    await choose('Utility type', 'Meter')
    await choose('Both', 'Cost only')
    await user.click(screen.getByRole('checkbox', { name: 'Include fixed costs' }))
    await user.click(screen.getByRole('checkbox', { name: 'Show projection to end of period' }))
    await user.click(screen.getByRole('checkbox', { name: 'Show comparison with previous period' }))
    await user.click(screen.getByRole('checkbox', { name: 'Multi-meter mode (breakdown by type)' }))
    type('Currency code (optional)', 'euro')

    expect(screen.getByText(/No tariff plans yet/)).toBeInTheDocument()
    expect(await save()).toBe(
      saved(utility, {
        granularity: 'BillingPeriod', groupBy: 'Meter', displayMode: 'cost', includeFixedCosts: false,
        periodMode: 'billingCycle', billingCycleDay: 28, showProjection: false, showComparison: false,
        multiMeter: true, currency: 'EUR',
      }),
    )
  })

  it('takes the billing day from a tariff plan', () => {
    open({ ...utility, periodMode: 'billingCycle', tariffPlanId: 'plan' } as Widget)

    expect(screen.getByText(/starts on the tariff plan/)).toBeInTheDocument()
    expect(screen.queryByLabelText('Billing cycle start day')).not.toBeInTheDocument()
  })

  it('picks a scene', async () => {
    const { user, save } = open(scene)

    await user.click(screen.getByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: 'Evening' }))

    expect(await save()).toBe(saved(scene, { sceneId: 'sc' }))
  })

  it('edits the place and units of a weather widget', async () => {
    const { save, choose, type } = open(weather)

    type(/Latitude/, '1.5')
    type(/Longitude/, '-2')
    await choose('Metric (°C, m/s)', 'Imperial (°F, mph)')

    expect(await save()).toBe(saved(weather, { latitude: 1.5, longitude: -2, units: 'imperial' }))
  })

  it('refuses to save a weather latitude out of range', () => {
    const { type } = open(weather)

    type(/Latitude/, '91')

    expect(screen.getByRole('button', { name: 'Save changes' })).toBeDisabled()
  })

  it('picks a room', async () => {
    const { user, save } = open(room)

    await user.click(screen.getByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: 'Hall' }))

    expect(await save()).toBe(saved(room, { roomId: 'r1' }))
  })

  it('says when there are no rooms', async () => {
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([])
    open(room)

    expect(await screen.findByText('No rooms available')).toBeInTheDocument()
  })

  it('says when the rooms may not be read', async () => {
    vi.spyOn(apiClient.rooms, 'list').mockRejectedValue(new ApiError('Forbidden', 403))
    open(room)

    expect(await screen.findByText('Room list unavailable — requires rooms.view permission', {}, { timeout: 5000 })).toBeInTheDocument()
  })

  it('offers helpers of the widget type only and keeps a label that is not the default of a pick', async () => {
    const { user, save } = open(helper)

    await user.click(screen.getByRole('combobox'))
    const listbox = within(await screen.findByRole('listbox'))
    await waitFor(() => expect(listbox.getAllByRole('option')).toHaveLength(2))
    expect(listbox.queryByRole('option', { name: /Away/ })).not.toBeInTheDocument()
    await user.click(listbox.getByRole('option', { name: /Target/ }))
    expect(await save()).toBe(saved(helper, { helperId: 'n1' }))
  })

  it.each<[string, string | null, string]>([
    ['an empty label', null, 'Limit'],
    ['the name of the previous helper', 'Target', 'Limit'],
    ['a label the editor wrote', 'Mine', 'Mine'],
  ])('on changing the helper treats %s accordingly', async (_name, label, expected) => {
    const widget = { ...helper, label, helperId: 'n1' } as Widget
    const { user, save } = open(widget)

    await waitFor(() => expect(screen.getByRole('combobox')).toHaveTextContent('Target'))
    await user.click(screen.getByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: /Limit/ }))

    expect(await save()).toBe(saved(widget, { label: expected, helperId: 'n2' }))
  })

  it.each<[string, string]>([
    ['helperBoolean', 'Boolean'],
    ['helperCounter', 'Counter'],
  ])('says there are no helpers for a %s widget', async (type, wanted) => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([])
    open({ id: 'w', type, label: null, helperId: '' } as Widget)

    expect(await screen.findByText(`No ${wanted} helpers yet. Create one from the Helpers page first.`)).toBeInTheDocument()
  })

  it('picks an installed widget and keeps a label the editor wrote', async () => {
    const widget = { ...custom, label: 'Mine' } as Widget
    const { user, save } = open(widget)

    expect(screen.getByText('Select an installed widget to configure it.')).toBeInTheDocument()
    await user.click(within(screen.getByTestId('custom-widget-source')).getByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: /Light Group/ }))

    expect(await save()).toBe(
      saved(widget, { installationId: 'inst', repositoryId: 'repo', catalogWidgetId: 'light' }),
    )
  })

  it('says a manifest could not be loaded', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalledManifest').mockResolvedValue({})
    open({ ...custom, installationId: 'inst', repositoryId: 'repo', catalogWidgetId: 'light' } as Widget)

    expect(
      await screen.findByText('Failed to load widget manifest: Invalid widget manifest', {}, { timeout: 5000 }),
    ).toBeInTheDocument()
  })

  it('remembers the preview switch when the dialog is opened again', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalledManifest').mockResolvedValue({
      id: 'light', version: '1.0.0', displayName: 'Light Group', category: 'Lighting', entry: 'widget.js',
      capabilities: [], minPlatformVersion: '1.0.0',
    })
    const widget = { ...custom, installationId: 'inst', repositoryId: 'repo', catalogWidgetId: 'light' } as Widget
    const { user, reopen } = open(widget)
    await waitFor(() => expect(screen.getByRole('switch', { name: 'Preview' })).toBeEnabled())
    await user.click(screen.getByRole('switch', { name: 'Preview' }))

    reopen(null)
    reopen({ ...widget })

    expect(await screen.findByRole('switch', { name: 'Preview' })).toBeChecked()
  })
})
