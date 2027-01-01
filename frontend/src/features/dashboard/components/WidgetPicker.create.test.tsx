import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import { WidgetPicker } from './WidgetPicker'
import { useDashboardStore } from '../store/dashboardStore'

const ROOT = 'c1'
const ID = 'new-widget'

const sources = {
  scenes: [{ id: 'scene-1', name: 'Evening' }, { id: 'scene-2', name: 'Night' }],
  rooms: [{ id: 'room-1', name: 'Hall' }, { id: 'room-2', name: 'Kitchen' }],
  helpers: [
    { id: 'helper-n', type: 'Number', name: 'n', displayName: 'Target' },
    { id: 'helper-b', type: 'Boolean', name: 'b', displayName: 'Away' },
    { id: 'helper-c', type: 'Counter', name: 'c', displayName: 'Presses' },
    { id: 'helper-b2', type: 'Boolean', name: 'b2', displayName: 'Guests' },
  ],
}

function serve(served: typeof sources) {
  vi.spyOn(apiClient.scenes, 'list').mockResolvedValue(served.scenes as never)
  vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(served.rooms as never)
  vi.spyOn(apiClient.helpers, 'list').mockResolvedValue(served.helpers as never)
  vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
  vi.spyOn(apiClient.widgets, 'getInstalledChoices').mockResolvedValue([])
}

beforeEach(() => {
  queryClient.clear()
  vi.restoreAllMocks()
  vi.spyOn(crypto, 'randomUUID').mockReturnValue(ID as ReturnType<typeof crypto.randomUUID>)
  useDashboardStore.getState().enterEditMode('dash-1', {
    version: 1,
    rootContainer: { id: ROOT, layout: 'leaf', sizes: [], children: [], widgets: [] },
  })
})

async function addFromTile(tile: string) {
  const user = setupUser()
  render(<WidgetPicker open onClose={() => {}} containerId={ROOT} />)
  await waitFor(() => {
    for (const key of [queryKeys.scenes, queryKeys.rooms, queryKeys.helpers(null)]) {
      expect(queryClient.getQueryData(key)).toBeDefined()
    }
  })
  await user.click(screen.getByRole('button', { name: tile }))
  const added = useDashboardStore.getState().draftDefinition?.rootContainer.widgets ?? []
  expect(added).toHaveLength(1)
  return JSON.stringify(added[0])
}

const created: [string, object][] = [
  ['Text', { id: ID, type: 'text', label: null, content: 'Sample text', fontSize: 'medium', fontStyle: 'normal' }],
  ['Clock', { id: ID, type: 'clock', label: null, format: 'digital', timezone: null }],
  ['Stat card', { id: ID, type: 'statCard', label: null, title: 'Label', value: 'Value', subtitle: 'Subtitle' }],
  ['Image', { id: ID, type: 'image', label: null, url: '' }],
  ['Link', { id: ID, type: 'link', label: null, href: '/', external: false }],
  ['Historical chart', { id: ID, type: 'historicalChart', label: 'Historical chart', timeRangeHours: 24, series: [] }],
  ['Statistics table', { id: ID, type: 'statisticsTable', label: 'Statistics', timeRangeHours: 24, series: [], metrics: ['min', 'max', 'avg'] }],
  ['Map', { id: ID, type: 'map', label: null, centerLat: 52.2297, centerLng: 21.0122, zoom: 13, showLocations: false, showGeofences: false, historyHours: 0, tileUrl: null, tileAttribution: null }],
  ['Camera', { id: ID, type: 'camera', label: null, cameras: [], gridColumns: 1 }],
  ['Utilities', { id: ID, type: 'utility', label: 'Utilities', utilityTypes: ['Electricity'], meterIds: null, tariffPlanId: null, granularity: 'Hour', groupBy: 'UtilityType', displayMode: 'both', includeFixedCosts: true, periodMode: 'month', billingCycleDay: 1, showProjection: true, showComparison: true, multiMeter: false, budgetLimit: null }],
  ['Scene', { id: ID, type: 'scene', label: 'Scene', sceneId: 'scene-1' }],
  ['Weather', { id: ID, type: 'weather', label: 'Weather', latitude: 52.2297, longitude: 21.0122, units: 'metric' }],
  ['Room summary', { id: ID, type: 'room', label: 'Room summary', roomId: 'room-1' }],
  ['Helper · Boolean', { id: ID, type: 'helperBoolean', label: 'Away', helperId: 'helper-b' }],
  ['Helper · Number', { id: ID, type: 'helperNumber', label: 'Target', helperId: 'helper-n' }],
  ['Helper · Counter', { id: ID, type: 'helperCounter', label: 'Presses', helperId: 'helper-c' }],
  ['Custom widget', { id: ID, type: 'custom', label: 'Custom Widget', config: {}, dataBindings: {} }],
]

describe('WidgetPicker — a new widget', () => {
  it.each(created)('saves a new %s widget with its starting settings', async (tile, expected) => {
    serve(sources)

    expect(await addFromTile(tile)).toBe(JSON.stringify(expected))
  })

  it.each<[string, object]>([
    ['Scene', { id: ID, type: 'scene', label: 'Scene', sceneId: '' }],
    ['Room summary', { id: ID, type: 'room', label: 'Room summary', roomId: '' }],
    ['Helper · Boolean', { id: ID, type: 'helperBoolean', label: 'Helper Boolean', helperId: '' }],
    ['Helper · Number', { id: ID, type: 'helperNumber', label: 'Helper Number', helperId: '' }],
    ['Helper · Counter', { id: ID, type: 'helperCounter', label: 'Helper Counter', helperId: '' }],
  ])('leaves a new %s widget unset when the home has nothing to point at', async (tile, expected) => {
    serve({ scenes: [], rooms: [], helpers: [] })

    expect(await addFromTile(tile)).toBe(JSON.stringify(expected))
  })
})

function standardTiles() {
  const heading = screen.queryByText('Standard widgets')
  if (!heading) return []
  return within(heading.nextElementSibling as HTMLElement)
    .getAllByRole('button')
    .map((button) => button.textContent)
}

describe('WidgetPicker — the tiles it offers', () => {
  it.each<[string, string[]]>([
    ['All', created.map(([tile]) => tile)],
    ['Status', ['Text', 'Clock', 'Stat card', 'Image', 'Link', 'Historical chart', 'Statistics table', 'Map', 'Scene', 'Room summary']],
    ['Security', ['Camera']],
    ['Energy', ['Utilities']],
    ['Climate', ['Weather']],
    ['Lighting', []],
    ['Media', []],
    ['Custom', ['Custom widget']],
  ])('lists the %s tab in order', async (tab, tiles) => {
    serve(sources)
    const user = setupUser()
    render(<WidgetPicker open onClose={() => {}} containerId={ROOT} />)

    await user.click(screen.getByRole('tab', { name: tab }))

    expect(standardTiles()).toEqual(tiles)
  })
})
