import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor, cleanup, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../../test/userEvent'
import { act } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { server } from '../../../test/server'
import { relayDeviceModelFindingsChanged } from '../../../lib/deviceFindingsEvents'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import {
  buildUser,
  deviceHistoryFixture,
  roomsFixture,
  testIds,
  typedDeviceDetailsFixture,
} from '../../../test/fixtures'
import { renderApp, warmUpRoute } from '../../../test/render'
import { DIAGNOSTICS_STORAGE_KEY } from '../components/diagnosticsBlocks'
import { resetViewModeStore, useViewModeStore } from '../../viewMode/viewModeStore'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'
import { logicalDevicesFixture } from '../../../test/fixtures'

afterEach(() => {
  vi.restoreAllMocks()
  resetViewModeStore()
  window.localStorage.removeItem(DIAGNOSTICS_STORAGE_KEY)
})

function seedViewMode(mode: 'basic' | 'advanced') {
  useViewModeStore.setState({ mode })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: mode } }),
    ),
  )
}

beforeEach(() => {
  seedViewMode('advanced')
})

async function openTab(name: string | RegExp) {
  await userEvent.click(await screen.findByRole('tab', { name }))
}

async function openDiagnosticsBlock(name: RegExp) {
  await openTab('Diagnostics')
  await userEvent.click(await screen.findByRole('button', { name }))
}

async function chooseFromMenu(name: string) {
  await userEvent.click(await screen.findByRole('button', { name: 'More actions' }))
  await userEvent.click(await screen.findByRole('menuitem', { name }))
}

beforeAll(async () => {
  seedViewMode('advanced')
  await warmUpRoute(
    { path: `/app/logical-devices/${testIds.logicalKitchenLight}` },
    (wait) => screen.findAllByText('Kitchen Light', {}, wait),
  )
})

describe('LogicalDeviceDetailPage', () => {
  it('renders the device name and type', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    const nameElements = await screen.findAllByText('Kitchen Light', {}, { timeout: 5000 })
    expect(nameElements.length).toBeGreaterThanOrEqual(1)
    expect(screen.getByText(/ · Light$/)).toBeInTheDocument()
  })

  it('shows the failover policy', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await waitFor(() => {
      expect(within(screen.getByRole('region', { name: 'At a glance' })).getByText('Prefer primary')).toBeInTheDocument()
    })
  })

  it('shows sources sub-panel', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await waitFor(() => {
      expect(screen.getByText(/Sources \(2\)/)).toBeInTheDocument()
    })
  })

  it('shows source external IDs', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await waitFor(() => {
      expect(screen.getByText('0x00124b0022aa55bb')).toBeInTheDocument()
      expect(screen.getByText('gh-kitchen-light-001')).toBeInTheDocument()
    })
  })

  it('names each source by its display name, with the external id as secondary text', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    expect(await screen.findByText('Kitchen Light Cloud')).toBeInTheDocument()
    expect(screen.getByText('Kitchen Light Zigbee')).toBeInTheDocument()
    expect(screen.getByText('gh-kitchen-light-001')).toBeInTheDocument()
    expect(screen.getByText('0x00124b0022aa55bb')).toBeInTheDocument()
  })

  it('does not repeat the external id when it is the name the source shows', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })

    expect(await screen.findAllByText('0x00158d0009cc55ee')).toHaveLength(1)
  })

  it('shows primary badge on active source', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await waitFor(() => {
      const primaryBadges = screen.getAllByText('Primary')
      expect(primaryBadges.length).toBeGreaterThanOrEqual(1)
    })
  })

  it('shows promote and detach buttons for non-primary sources', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await waitFor(() => {
      expect(screen.getByText('Promote to primary')).toBeInTheDocument()
    })

    const detachButtons = screen.getAllByText('Detach')
    expect(detachButtons.length).toBeGreaterThanOrEqual(1)
  })

  it('shows the rename button', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await waitFor(() => {
      expect(screen.getByTestId('device-rename-button')).toBeInTheDocument()
    })
  })

  it('opens the same rename from the pencil beside the device name', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await userEvent.click(await screen.findByTestId('device-rename-button'))

    expect(await screen.findByRole('dialog')).toBeInTheDocument()
  })

  it('names the helpers that stop updating after a rename and still saves it', async () => {
    server.use(http.get('/api/helpers/reading-device/:deviceId', () => HttpResponse.json([{
      id: '00000000-0000-4000-8000-00000000a001',
      type: 'ExpressionDerived',
      name: 'kitchen_bright',
      displayName: 'Kitchen brightness',
      valueJson: 'null',
      configJson: '{}',
      attachedToLogicalDeviceId: null,
      createdAtUtc: '2026-12-01T12:00:00Z',
      updatedAtUtc: '2026-12-01T12:00:00Z',
    }])))
    const rename = vi.spyOn(apiClient.logicalDevices, 'rename')
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await userEvent.click(await screen.findByTestId('device-rename-button'))
    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findByText('Kitchen brightness')).toBeInTheDocument()
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }))

    expect(rename).toHaveBeenCalled()
  })

  it('does not show the helpers of the old name when the rename dialog is opened again after a rename', async () => {
    let reading = [{
      id: '00000000-0000-4000-8000-00000000a001',
      type: 'ExpressionDerived',
      name: 'kitchen_bright',
      displayName: 'Kitchen brightness',
      valueJson: 'null',
      configJson: '{}',
      attachedToLogicalDeviceId: null,
      createdAtUtc: '2026-12-01T12:00:00Z',
      updatedAtUtc: '2026-12-01T12:00:00Z',
    }]
    server.use(http.get('/api/helpers/reading-device/:deviceId', () => HttpResponse.json(reading)))
    vi.spyOn(apiClient.logicalDevices, 'rename').mockImplementation(async () => { reading = [] })
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await userEvent.click(await screen.findByTestId('device-rename-button'))
    const first = await screen.findByRole('dialog')
    expect(await within(first).findByText('Kitchen brightness')).toBeInTheDocument()
    await userEvent.click(within(first).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    await userEvent.click(screen.getByTestId('device-rename-button'))

    const second = await screen.findByRole('dialog')
    await waitFor(() => expect(within(second).queryByText('Kitchen brightness')).not.toBeInTheDocument())
  })

  it('shows the merge button', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await waitFor(() => {
      expect(screen.getByText('Merge with another device')).toBeInTheDocument()
    })
  })

  it('finds a merge source beyond the first page by asking the server for the type and the typed name', async () => {
    const lamps = Array.from({ length: 70 }, (_, i) => ({
      ...logicalDevicesFixture[0],
      id: `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`,
      friendlyName: `Lamp ${String(i + 1).padStart(2, '0')}`,
    }))
    const sensor = { ...logicalDevicesFixture[0], id: '00000000-0000-4000-9000-000000000001', deviceType: 'Sensor', friendlyName: 'Lamp sensor' }
    const asked: URLSearchParams[] = []
    server.use(
      http.get('/api/logical-devices', ({ request }) => {
        const params = new URL(request.url).searchParams
        asked.push(params)
        const term = params.get('searchTerm')?.toLowerCase()
        const pageSize = Number(params.get('pageSize') ?? '20')
        const matching = [logicalDevicesFixture[0], ...lamps, sensor]
          .filter((d) => !params.get('deviceType') || d.deviceType === params.get('deviceType'))
          .filter((d) => !term || d.friendlyName.toLowerCase().includes(term))
        return HttpResponse.json({ items: matching.slice(0, pageSize), totalCount: matching.length, pageIndex: 0, pageSize, totalPages: 1 })
      }),
    )
    const merge = vi.spyOn(apiClient.logicalDevices, 'merge').mockResolvedValue(testIds.logicalKitchenLight)
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })
    await openTab(/^Sources/)

    await userEvent.click(await screen.findByRole('button', { name: 'Merge with another device' }))
    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findByText('21 more devices not listed; type more of the name to narrow the list.')).toBeInTheDocument()
    expect(asked.at(-1)?.get('deviceType')).toBe('Light')
    expect(within(dialog).queryByRole('option', { name: /Lamp 70/ })).not.toBeInTheDocument()

    await userEvent.type(within(dialog).getByLabelText('Search devices'), 'lamp 70')
    const option = await within(dialog).findByRole('option', { name: /Lamp 70/ })
    expect(within(dialog).queryByRole('option', { name: /Lamp sensor/ })).not.toBeInTheDocument()
    await userEvent.selectOptions(within(dialog).getByRole('combobox'), option)
    await userEvent.click(within(dialog).getByRole('button', { name: 'Merge' }))

    await waitFor(() => expect(merge).toHaveBeenCalledWith(testIds.logicalKitchenLight, lamps[69].id))
  })

  it('leaves this device out of the not-listed count and keeps the list while a new search loads', async () => {
    const self = logicalDevicesFixture[0]
    const lamps = Array.from({ length: 70 }, (_, i) => ({
      ...self,
      id: `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`,
      friendlyName: `Lamp ${String(i + 1).padStart(2, '0')}`,
    }))
    let releaseSearch: () => void = () => {}
    const searchHeld = new Promise<void>((resolve) => { releaseSearch = resolve })
    const searched = vi.fn()
    server.use(
      http.get('/api/logical-devices', async ({ request }) => {
        const params = new URL(request.url).searchParams
        const term = params.get('searchTerm')?.toLowerCase()
        if (term) {
          searched(term)
          await searchHeld
        }
        const pageSize = Number(params.get('pageSize') ?? '20')
        const matching = [...lamps, self].filter((d) => !term || d.friendlyName.toLowerCase().includes(term))
        return HttpResponse.json({ items: matching.slice(0, pageSize), totalCount: matching.length, pageIndex: 0, pageSize, totalPages: 1 })
      }),
    )
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })
    await openTab(/^Sources/)

    await userEvent.click(await screen.findByRole('button', { name: 'Merge with another device' }))
    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findByText('20 more devices not listed; type more of the name to narrow the list.')).toBeInTheDocument()

    await userEvent.type(within(dialog).getByLabelText('Search devices'), 'lamp 7')
    await waitFor(() => expect(searched).toHaveBeenCalledWith('lamp 7'))
    expect(within(dialog).queryByText('Loading devices…')).not.toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Lamp 01/ })).toBeInTheDocument()

    releaseSearch()
    expect(await within(dialog).findByRole('option', { name: /Lamp 70/ })).toBeInTheDocument()
    expect(within(dialog).queryByRole('option', { name: /Lamp 01/ })).not.toBeInTheDocument()
  })

  it('offers the Basic tile editor to a manager, and shows it read-only to a viewer', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })
    await openTab('Settings')
    expect(await screen.findByRole('heading', { name: 'Basic tile' })).toBeInTheDocument()
    expect(screen.getByLabelText('Show on Start')).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Reset to default' })).toBeInTheDocument()

    cleanup()
    await renderApp({
      path: `/app/logical-devices/${testIds.logicalKitchenLight}`,
      user: buildUser(['devices.view', 'dashboards.edit']),
    })
    await openTab('Settings')
    expect(await screen.findByRole('heading', { name: 'Basic tile' })).toBeInTheDocument()
    expect(screen.getByLabelText('Show on Start')).toBeDisabled()
    expect(screen.queryByRole('button', { name: 'Reset to default' })).not.toBeInTheDocument()
  })

  it('shows the replacement link for a retired device, keeps name and room editable, and hides source, merge, and failover controls', async () => {
    const retired = {
      ...logicalDevicesFixture[0],
      retiredAtUtc: '2026-10-07T12:00:00Z',
      replacedByDeviceId: testIds.logicalHallSensor,
      replacedByFriendlyName: 'Hall Sensor',
      sources: [],
      activeSourceId: null,
    }
    vi.spyOn(apiClient.logicalDevices, 'get').mockResolvedValue(retired)

    await renderApp({ path: `/app/logical-devices/${retired.id}` })

    const replacement = await screen.findByRole('link', { name: 'Hall Sensor' })
    expect(replacement).toHaveAttribute('href', `/app/logical-devices/${testIds.logicalHallSensor}`)
    expect(screen.getByText(/Retired after a device-type change/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Merge with another device' })).not.toBeInTheDocument()
    expect(screen.queryByRole('combobox', { name: 'Failover policy' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Promote to primary' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Detach' })).not.toBeInTheDocument()
    expect(screen.getByTestId('device-rename-button')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'More actions' }))
    expect(await screen.findByRole('menuitem', { name: 'Change room' })).toBeInTheDocument()
  })

  it('explains when a retired device replacement was removed and why deletion lifts blocks', async () => {
    const retired = {
      ...logicalDevicesFixture[0],
      retiredAtUtc: '2026-10-07T12:00:00Z',
      replacedByDeviceId: null,
      replacedByFriendlyName: null,
      replacementRemoved: true,
      sources: [],
      activeSourceId: null,
    }
    vi.spyOn(apiClient.logicalDevices, 'get').mockResolvedValue(retired)

    await renderApp({ path: `/app/logical-devices/${retired.id}` })
    expect(await screen.findByText(/Its replacement was removed/)).toBeInTheDocument()
    await chooseFromMenu('Remove device')
    expect(await screen.findByRole('dialog')).toHaveTextContent(/deleting this retired device lifts its findings and automation blocks/i)
  })

  it('does not claim the replacement was removed when the caller simply cannot view it', async () => {
    const retired = {
      ...logicalDevicesFixture[0],
      retiredAtUtc: '2026-10-07T12:00:00Z',
      replacedByDeviceId: null,
      replacedByFriendlyName: null,
      sources: [],
      activeSourceId: null,
    }
    vi.spyOn(apiClient.logicalDevices, 'get').mockResolvedValue(retired)

    await renderApp({ path: `/app/logical-devices/${retired.id}` })

    expect(await screen.findByText(/Retired after a device-type change/)).toBeInTheDocument()
    expect(screen.queryByText(/replacement was removed/)).not.toBeInTheDocument()
  })

  it('floats the Assign Room dialog label above the "No room" placeholder', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })

    await chooseFromMenu('Change room')

    await screen.findByText('Assign room')
    const roomLabel = await screen.findByText('Room', { selector: 'label' })
    await waitFor(() => {
      expect(roomLabel.className).toMatch(/MuiInputLabel-shrink/)
    })
  })

  it('links back to the logical devices list from the breadcrumb', async () => {
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    const breadcrumb = await screen.findByRole('navigation', { name: 'Breadcrumb' })
    expect(within(breadcrumb).getByRole('link', { name: 'Logical devices' })).toHaveAttribute('href', '/app/logical-devices')
  })

  it('keeps the selected tab in the address, and offers Diagnostics only in Advanced', async () => {
    const { router } = await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}?tab=sources` })

    expect(await screen.findByRole('tab', { name: /^Sources/ })).toHaveAttribute('aria-selected', 'true')
    await openTab('History')
    expect(screen.getByRole('tab', { name: 'History' })).toHaveAttribute('aria-selected', 'true')
    expect(router.state.location.search).toBe('?tab=history')
    expect(screen.getByRole('tab', { name: 'Diagnostics' })).toBeInTheDocument()
    await openTab('Overview')
    expect(router.state.location.search).toBe('')
  })

  it('offers Basic only the control and its history', async () => {
    seedViewMode('basic')
    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}?tab=settings` })

    const tabs = await screen.findAllByRole('tab')
    expect(tabs.map((tab) => tab.textContent)).toEqual(['Overview', 'History'])
    expect(tabs[0]).toHaveAttribute('aria-selected', 'true')
    expect(screen.queryByRole('link', { name: 'Edit tile' })).not.toBeInTheDocument()
    expect(screen.queryByText('Basic tile')).not.toBeInTheDocument()
  })
})

async function waitForTheDeviceToRender() {
  await screen.findAllByText('Kitchen Light', {}, { timeout: 5000 })
  await screen.findByText(/Sources \(2\)/)
  expect(screen.getByText('0x00124b0022aa55bb')).toBeInTheDocument()
  expect(screen.getByText('gh-kitchen-light-001')).toBeInTheDocument()
  await screen.findByText('At a glance')
}

function expectNoManageAffordances({
  advancedCommandPanel,
}: {
  advancedCommandPanel: 'present' | 'absent'
}) {
  expect(screen.queryByTestId('device-rename-button')).not.toBeInTheDocument()
  expect(screen.queryByRole('button', { name: 'More actions' })).not.toBeInTheDocument()
  expect(screen.queryByRole('button', { name: 'Merge with another device', hidden: true })).not.toBeInTheDocument()
  expect(screen.queryByRole('button', { name: 'Promote to primary', hidden: true })).not.toBeInTheDocument()
  expect(screen.queryByRole('button', { name: 'Detach', hidden: true })).not.toBeInTheDocument()
  expect(screen.queryAllByTestId('ArrowUpwardIcon')).toHaveLength(0)
  expect(screen.queryAllByTestId('ArrowDownwardIcon')).toHaveLength(0)
  expect(screen.getByRole('combobox', { name: 'Failover policy', hidden: true })).toBeDisabled()

  expect(screen.queryByRole('button', { name: /^Device identifiers/, hidden: true })).not.toBeInTheDocument()
  expect(screen.queryByRole('button', { name: /^Labels and metadata/, hidden: true })).not.toBeInTheDocument()

  const panelToggle = screen.queryByRole('button', { name: /^Raw command/, hidden: true })
  if (advancedCommandPanel === 'present') {
    expect(panelToggle).toBeInTheDocument()
  } else {
    expect(panelToggle).not.toBeInTheDocument()
  }
}

describe('LogicalDeviceDetailPage permissions', () => {
  it('offers every aggregate mutation to a devices.manage holder', async () => {
    await renderApp({
      path: `/app/logical-devices/${testIds.logicalKitchenLight}`,
      user: buildUser(['devices.manage']),
    })

    await waitForTheDeviceToRender()

    expect(screen.getByTestId('device-rename-button')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'More actions' }))
    expect(await screen.findByRole('menuitem', { name: 'Change room' })).toBeInTheDocument()
    await userEvent.keyboard('{Escape}')

    await openTab('Sources · 2')
    expect(screen.getByRole('button', { name: 'Merge with another device' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Promote to primary' })).toBeInTheDocument()
    expect(screen.getAllByRole('button', { name: 'Detach' }).length).toBeGreaterThanOrEqual(1)
    expect(screen.queryAllByTestId('ArrowUpwardIcon').length).toBeGreaterThanOrEqual(1)
    expect(screen.queryAllByTestId('ArrowDownwardIcon').length).toBeGreaterThanOrEqual(1)
    expect(screen.getByRole('combobox', { name: 'Failover policy' })).toBeEnabled()
    await openTab('Diagnostics')
    expect(screen.getByRole('button', { name: /^Device identifiers · \d+$/ })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Labels and metadata · \d+$/ })).toBeInTheDocument()
  })

  it('offers none of them to a devices.control holder, and still renders the device', async () => {
    await renderApp({
      path: `/app/logical-devices/${testIds.logicalKitchenLight}`,
      user: buildUser(['devices.control', 'dashboards.edit']),
    })

    await waitForTheDeviceToRender()
    expectNoManageAffordances({ advancedCommandPanel: 'present' })
  })

  it('gives a devices.control holder a WORKING advanced command panel and no manage-only block', async () => {
    await renderApp({
      path: `/app/logical-devices/${testIds.logicalKitchenLight}`,
      user: buildUser(['devices.view', 'devices.control', 'dashboards.edit']),
    })

    await waitForTheDeviceToRender()

    await openDiagnosticsBlock(/^Raw command/)
    expect(await screen.findByLabelText('Capability')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /send raw command/i })).toBeInTheDocument()

    expect(screen.queryByRole('button', { name: /^Device identifiers/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Labels and metadata/ })).not.toBeInTheDocument()
  })

  it('offers none of them to a devices.view holder, and the page is still readable', async () => {
    await renderApp({
      path: `/app/logical-devices/${testIds.logicalKitchenLight}`,
      user: buildUser(['devices.view', 'dashboards.edit']),
    })

    await waitForTheDeviceToRender()
    expectNoManageAffordances({ advancedCommandPanel: 'absent' })
  })
})

describe('LogicalDeviceDetailPage typed device surface', () => {
  it('opens on the control, with the other sections one tab away', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    const tabs = await screen.findAllByRole('tab')
    expect(tabs.map((tab) => tab.textContent)).toEqual(['Overview', 'History', 'Sources · 2', 'Settings', 'Diagnostics'])
    expect(tabs[0]).toHaveAttribute('aria-selected', 'true')

    const overview = await screen.findByRole('tabpanel', { name: 'Overview' })
    expect(await within(overview).findByRole('region', { name: /controls$/ })).toBeInTheDocument()
    expect(within(overview).getByText('At a glance')).toBeInTheDocument()
    expect(within(overview).queryByText('History chart')).not.toBeInTheDocument()
    expect(within(overview).queryByText(/^Sources \(/)).not.toBeInTheDocument()
    expect(within(overview).queryByText('Basic tile')).not.toBeInTheDocument()
    expect(within(overview).queryByText(/^Linked helpers/)).not.toBeInTheDocument()
    expect(within(overview).queryByRole('button', { name: /^Raw state/ })).not.toBeInTheDocument()

    expect(screen.queryByText('History chart')).not.toBeVisible()
    expect(screen.queryByText(/^Linked helpers/)).not.toBeVisible()
    await openTab('Settings')
    expect(screen.getByText(/^Linked helpers/)).toBeVisible()
    expect(screen.getByRole('heading', { name: 'Basic tile' })).toBeVisible()
    expect(screen.queryByRole('heading', { name: 'Average temperature' })).not.toBeInTheDocument()
  })

  it('offers the average-temperature switch in the Settings tab of a device that reads a temperature', async () => {
    const light = typedDeviceDetailsFixture[testIds.kitchenLight]
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue({
      ...light,
      canonicalState: { ...light.canonicalState, 'sensor.temperature': { kind: CapabilityKind.Number, number: 21 } },
    })
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    const overview = await screen.findByRole('tabpanel', { name: 'Overview' })
    expect(within(overview).queryByRole('heading', { name: 'Average temperature' })).not.toBeInTheDocument()
    await openTab('Settings')
    const settings = await screen.findByRole('tabpanel', { name: 'Settings' })
    expect(within(settings).getByRole('heading', { name: 'Average temperature' })).toBeVisible()
    expect(within(settings).getByLabelText('Do not include in the average temperature')).toBeEnabled()
  })

  it('lists state transitions only inside the opened Transitions block of Diagnostics', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await screen.findByText('History chart')
    expect(screen.queryByText('zigbee2mqtt.state')).not.toBeInTheDocument()

    await openDiagnosticsBlock(/^Transitions · 1$/)
    expect(await screen.findByText('zigbee2mqtt.state')).toBeVisible()
  })

  it('says who sent each recent command', async () => {
    const detail = typedDeviceDetailsFixture[testIds.kitchenLight]
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue({
      ...detail,
      recentCommands: [{
        id: '12121212-1212-4212-8212-121212121212',
        commandName: 'light.isOn',
        status: 'Accepted',
        payloadJson: null,
        failureReason: null,
        createdAtUtc: '2026-03-31T17:58:00Z',
        completedAtUtc: null,
        requestedBy: 'Alice',
      }],
    })

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })
    await openDiagnosticsBlock(/^Recent commands/)

    expect(screen.getByText(/· by Alice/)).toBeInTheDocument()
  })

  it('feeds Recent activity from the state history it already reads, not from the command log', async () => {
    const id = testIds.logicalKitchenLight
    const historyRequests: string[] = []
    server.use(
      http.get(`/api/devices/${id}`, () =>
        HttpResponse.json({
          ...typedDeviceDetailsFixture[id],
          recentCommands: [1, 2].map((n) => ({
            id: `12121212-1212-4212-8212-12121212121${n}`,
            commandName: 'light.isOn',
            status: 'Failed',
            payloadJson: '[{"key":"light.isOn","kind":"Toggle","toggleValue":true}]',
            failureReason: 'timeout',
            createdAtUtc: '2026-03-31T17:58:00Z',
            completedAtUtc: null,
            requestedBy: null,
          })),
        }),
      ),
      http.get(`/api/devices/${id}/history`, ({ request }) => {
        historyRequests.push(request.url)
        return HttpResponse.json({
          ...deviceHistoryFixture[id],
          stateEvents: [{
            id: '18181818-1818-4818-8818-181818181819',
            occurredAtUtc: '2026-03-31T15:00:00Z',
            stateProperty: 'light.isOn',
            previousValue: 'true',
            newValue: 'false',
            eventSource: 'automation',
          }],
        })
      }),
    )

    await renderApp({ path: `/app/logical-devices/${id}` })

    const overview = await screen.findByRole('tabpanel', { name: 'Overview' })
    const activity = await within(overview).findByTestId('basic-activity-card')
    expect(within(activity).getAllByTestId('basic-activity-row')).toHaveLength(1)
    expect(within(activity).getByText(/Turned off/)).toBeInTheDocument()
    expect(historyRequests).toHaveLength(1)
  })

  it('draws no Transitions or Recent events box for a device that has neither', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue({ ...deviceHistoryFixture[testIds.kitchenLight], stateEvents: [] })
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)
    const events = vi.spyOn(apiClient.events, 'list').mockResolvedValue([])

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await screen.findByText('History chart')
    await waitFor(() => expect(queryClient.getQueryData(queryKeys.deviceEvents(testIds.logicalKitchenLight, 30))).toEqual([]))
    expect(events).toHaveBeenCalled()
    expect(screen.queryByRole('button', { name: /^Transitions/, hidden: true })).not.toBeInTheDocument()
    expect(screen.queryByText(/Recent events/)).not.toBeInTheDocument()
  })

  it('shows stale telemetry clearly and view-only access for sensor', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.hallSensor])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.hallSensor])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalHallSensor}` })

    expect(await screen.findByRole('status')).toHaveTextContent(/freshness is stale/i)
    expect(await screen.findByText(/this device is read-only/i)).toBeInTheDocument()
  })

  it('still renders the device detail when the auxiliary rooms query is forbidden (403)', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.hallSensor])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.hallSensor])
    vi.spyOn(apiClient.rooms, 'list').mockRejectedValue(new ApiError('Forbidden', 403))

    await renderApp({ path: `/app/logical-devices/${testIds.logicalHallSensor}` })

    expect(await screen.findByRole('status')).toHaveTextContent(/freshness is stale/i)
    expect(screen.queryByText(/device detail is unavailable/i)).not.toBeInTheDocument()
  })

  it('shows command errors when the raw-property dispatch fails via advanced panel', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)
    vi.spyOn(apiClient.devices, 'setRawProperties').mockRejectedValue(
      new ApiError('Unsupported property: transition.', 400),
    )

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await openDiagnosticsBlock(/^Raw command/)
    await user.type(screen.getByLabelText(/^value$/i), 'ON')
    await user.click(screen.getByRole('button', { name: /send raw command/i }))

    expect(await screen.findByText(/unsupported property/i)).toBeInTheDocument()
  })

  it('advanced panel writes the chosen capability + raw value through the raw-property path', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)
    const setRawProperties = vi.spyOn(apiClient.devices, 'setRawProperties').mockResolvedValue({
      commandLogId: '00000000-0000-0000-0000-000000000001',
      deviceId: testIds.logicalKitchenLight,
      commandName: 'on',
      status: 'Accepted',
      failureReason: null,
      createdAtUtc: '2026-06-08T00:00:00Z',
      completedAtUtc: '2026-06-08T00:00:00Z',
    })

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await openDiagnosticsBlock(/^Raw command/)
    await user.type(screen.getByLabelText(/^value$/i), 'true')
    await user.click(screen.getByRole('button', { name: /send raw command/i }))

    await vi.waitFor(() => {
      expect(setRawProperties).toHaveBeenCalledTimes(1)
    })
    const [calledDeviceId, calledBody] = setRawProperties.mock.calls[0]
    expect(calledDeviceId).toBe(testIds.logicalKitchenLight)
    const writtenProps = (calledBody as { properties: Record<string, unknown> }).properties
    expect(Object.keys(writtenProps)).toHaveLength(1)
    expect(Object.values(writtenProps)[0]).toBe(true)
  })

  it('hides the Remove device button when the user lacks devices.manage', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.hallSensor])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.hallSensor])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)

    await renderApp({
      path: `/app/logical-devices/${testIds.logicalHallSensor}`,
      user: buildUser(['devices.view', 'devices.control']),
    })

    expect(await screen.findByRole('status')).toHaveTextContent(/freshness is stale/i)
    expect(screen.queryByRole('button', { name: 'More actions' })).not.toBeInTheDocument()
  })

  it('removes the device: confirm dialog calls the API with the id and navigates back to inventory', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)
    const remove = vi.spyOn(apiClient.logicalDevices, 'remove').mockResolvedValue(undefined)

    const { router } = await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await chooseFromMenu('Remove device')
    expect(remove).not.toHaveBeenCalled()

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent(/cannot be undone/i)

    await user.click(within(dialog).getByRole('button', { name: /remove device/i }))

    await vi.waitFor(() => {
      expect(remove).toHaveBeenCalledTimes(1)
    })
    expect(remove).toHaveBeenCalledWith(testIds.logicalKitchenLight)

    await vi.waitFor(() => {
      expect(router.state.location.pathname).toBe('/app/logical-devices')
    })
  })

  it('fetches the plugin notices when the remove dialog opens and shows them named after the plugin', async () => {
    const notices = vi.spyOn(apiClient.logicalDevices, 'removalNotices').mockResolvedValue([
      { pluginDisplayName: 'Matter', notice: 'The device also leaves the Matter fabric and must be paired again to return.' },
      { pluginDisplayName: 'Zigbee', notice: 'The device is told to leave the network.' },
    ])

    await renderApp({ path: `/app/logical-devices/${logicalDevicesFixture[0].id}` })
    await screen.findByRole('button', { name: 'More actions' })
    expect(notices).not.toHaveBeenCalled()
    await chooseFromMenu('Remove device')

    const dialog = await screen.findByRole('dialog')
    const found = await within(dialog).findAllByRole('note')
    expect(found).toHaveLength(2)
    expect(found[0]).toHaveTextContent('Matter notes')
    expect(found[0]).toHaveTextContent('must be paired again to return')
    expect(found[1]).toHaveTextContent('Zigbee notes')
    expect(notices).toHaveBeenCalledTimes(1)
    expect(notices.mock.calls[0][0]).toBe(logicalDevicesFixture[0].id)
  })

  it('keeps the confirm button usable while the notices load, and does not wait for them', async () => {
    vi.spyOn(apiClient.logicalDevices, 'removalNotices').mockReturnValue(new Promise(() => {}))

    await renderApp({ path: `/app/logical-devices/${logicalDevicesFixture[0].id}` })
    await chooseFromMenu('Remove device')

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByRole('button', { name: /remove device/i })).toBeEnabled()
  })

  it('shows no plugin notice in the remove dialog when no plugin has anything to add or the fetch fails', async () => {
    vi.spyOn(apiClient.logicalDevices, 'removalNotices').mockRejectedValue(new Error('boom'))

    await renderApp({ path: `/app/logical-devices/${logicalDevicesFixture[0].id}` })
    await chooseFromMenu('Remove device')

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByRole('button', { name: /remove device/i })).toBeEnabled()
    expect(within(dialog).queryByRole('note')).not.toBeInTheDocument()
  })

  it('disables the confirm button while the remove request is in flight (no double-submit)', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)

    let resolveRemove: () => void = () => {}
    const remove = vi
      .spyOn(apiClient.logicalDevices, 'remove')
      .mockReturnValue(new Promise<undefined>((resolve) => { resolveRemove = () => resolve(undefined) }))

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await chooseFromMenu('Remove device')
    const dialog = await screen.findByRole('dialog')
    const confirmBtn = within(dialog).getByRole('button', { name: /remove device/i })

    await user.click(confirmBtn)
    await vi.waitFor(() => expect(remove).toHaveBeenCalledTimes(1))
    await vi.waitFor(() => expect(confirmBtn).toBeDisabled())

    await user.click(confirmBtn)
    expect(remove).toHaveBeenCalledTimes(1)

    resolveRemove()
  })

  function buildDetail(overrides: Partial<TypedDeviceDetail>): TypedDeviceDetail {
    return {
      ...typedDeviceDetailsFixture[testIds.kitchenLight],
      capabilities: [],
      recentCommands: [],
      ...overrides,
    } as TypedDeviceDetail
  }

  function mockDetail(detail: TypedDeviceDetail) {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(detail)
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)
  }

  it('renders both gang fields of a 2-gang "State"/"State" outlet keyed by the canonical key, placeholdered "Channel 1"/"Channel 2"', async () => {
    const user = setupUser()
    mockDetail(
      buildDetail({
        deviceType: 'Outlet',
        friendlyName: 'Patio Outlet',
        availabilityDescriptor: {
          deviceType: 'Outlet',
          capabilities: [
            {
              key: 'outlet.channels',
              kind: CapabilityKind.Channel,
              controllable: true,
              isCritical: false,
              label: 'State',
              channels: [
                { number: 1, sourceId: null, label: 'State' , controllable: true },
                { number: 2, sourceId: null, label: 'State' , controllable: true },
              ],
            },
          ],
        },
        canonicalState: {
          'outlet.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: true },
          'outlet.channels[2].isOn': { kind: CapabilityKind.Toggle, toggle: false },
        },
      }),
    )

    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })
    await openDiagnosticsBlock(/^Labels and metadata/)
    await user.click(await screen.findByRole('button', { name: /show property labels/i }))

    const gang1 = await screen.findByLabelText('outlet.channels[1].isOn')
    const gang2 = await screen.findByLabelText('outlet.channels[2].isOn')

    expect(gang1).toHaveAttribute('placeholder', 'Channel 1')
    expect(gang2).toHaveAttribute('placeholder', 'Channel 2')
    expect(gang1).toHaveAccessibleName('outlet.channels[1].isOn')
    expect(gang2).toHaveAccessibleName('outlet.channels[2].isOn')
  })

  it('renders declared channel fields of a STATELESS scene controller', async () => {
    const user = setupUser()
    mockDetail(
      buildDetail({
        deviceType: 'SceneController',
        friendlyName: 'Bedroom Remote',
        availabilityDescriptor: {
          deviceType: 'SceneController',
          capabilities: [
            {
              key: 'scenecontroller.channels',
              kind: CapabilityKind.Channel,
              controllable: false,
              isCritical: false,
              label: 'Button',
              channels: [
                { number: 1, sourceId: null, label: 'Top', controllable: false },
                { number: 2, sourceId: null, label: 'Bottom', controllable: false },
              ],
            },
          ],
        },
        canonicalState: null,
      }),
    )

    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })
    await openDiagnosticsBlock(/^Labels and metadata/)
    await user.click(await screen.findByRole('button', { name: /show property labels/i }))

    const top = await screen.findByLabelText('scenecontroller.channels[1].isOn')
    const bottom = await screen.findByLabelText('scenecontroller.channels[2].isOn')
    expect(top).toHaveAttribute('placeholder', 'Top')
    expect(bottom).toHaveAttribute('placeholder', 'Bottom')
  })

  it('a Channel capability with NO channel label renders a field placeholdered with the positional fallback', async () => {
    const user = setupUser()
    mockDetail(
      buildDetail({
        deviceType: 'Outlet',
        friendlyName: 'Bare Outlet',
        availabilityDescriptor: {
          deviceType: 'Outlet',
          capabilities: [
            {
              key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, isCritical: false, label: 'State',
              channels: [{ number: 0, sourceId: null, label: '', controllable: true }],
            },
          ],
        },
        canonicalState: null,
      }),
    )

    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })
    await openDiagnosticsBlock(/^Labels and metadata/)
    await user.click(await screen.findByRole('button', { name: /show property labels/i }))

    const gang = await screen.findByLabelText('outlet.channels[0].isOn')
    expect(gang).toHaveAttribute('placeholder', 'Channel 1')
    expect(gang).toHaveAccessibleName('outlet.channels[0].isOn')
  })

  it('editing one gang field and saving sends the raw-indexed canonical key in capabilityFriendlyNames', async () => {
    const user = setupUser()
    mockDetail(
      buildDetail({
        deviceType: 'Outlet',
        friendlyName: 'Patio Outlet',
        availabilityDescriptor: {
          deviceType: 'Outlet',
          capabilities: [
            {
              key: 'outlet.channels',
              kind: CapabilityKind.Channel,
              controllable: true,
              isCritical: false,
              label: 'State',
              channels: [
                { number: 1, sourceId: null, label: 'State' , controllable: true },
                { number: 2, sourceId: null, label: 'State' , controllable: true },
              ],
            },
          ],
        },
        canonicalState: {
          'outlet.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: true },
          'outlet.channels[2].isOn': { kind: CapabilityKind.Toggle, toggle: false },
        },
      }),
    )
    const updateMetadata = vi.spyOn(apiClient.devices, 'updateMetadata').mockResolvedValue(undefined as never)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })
    await openDiagnosticsBlock(/^Labels and metadata/)
    await user.click(await screen.findByRole('button', { name: /show property labels/i }))

    await user.type(await screen.findByLabelText('outlet.channels[1].isOn'), 'Left plug')
    await user.click(screen.getByRole('button', { name: /save metadata/i }))

    await vi.waitFor(() => expect(updateMetadata).toHaveBeenCalledTimes(1))
    expect(updateMetadata.mock.calls[0][0]).toBe(testIds.logicalPatioOutlet)
    const payload = updateMetadata.mock.calls[0][1] as { capabilityFriendlyNames?: Record<string, string | null> }
    expect(payload.capabilityFriendlyNames?.['outlet.channels[1].isOn']).toBe('Left plug')
    expect(payload.capabilityFriendlyNames).not.toHaveProperty('outlet.channels[2].isOn')
  })

  it('renders and saves channelLabels in the rename editor', async () => {
    const user = setupUser()
    mockDetail(buildDetail({
      deviceType: 'Outlet',
      friendlyName: 'Labelled Outlet',
      availabilityDescriptor: {
        deviceType: 'Outlet',
        capabilities: [{
          key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, isCritical: false, label: 'Channels',
          channelLabels: [{ index: 8, label: 'Socket' }],
        }],
      },
      canonicalState: null,
    }))
    const updateMetadata = vi.spyOn(apiClient.devices, 'updateMetadata').mockResolvedValue(undefined as never)
    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })
    await openDiagnosticsBlock(/^Labels and metadata/)
    await user.click(await screen.findByRole('button', { name: /show property labels/i }))
    const field = await screen.findByLabelText('outlet.channels[8].isOn')
    expect(field).toHaveAttribute('placeholder', 'Socket')
    await user.type(field, 'Named socket')
    await user.click(screen.getByRole('button', { name: /save metadata/i }))
    await vi.waitFor(() => expect(updateMetadata).toHaveBeenCalledTimes(1))
    const payload = updateMetadata.mock.calls[0][1] as { capabilityFriendlyNames?: Record<string, string | null> }
    expect(payload.capabilityFriendlyNames?.['outlet.channels[8].isOn']).toBe('Named socket')
  })


  it('prefills the freshness window with the value currently in force', async () => {
    mockDetail(buildDetail({ deviceType: 'Sensor', freshnessTtlSecondsEffective: 1800, freshnessTtlSecondsOverride: null }))

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await openDiagnosticsBlock(/^Labels and metadata/)
    const input = await screen.findByTestId('freshness-ttl-input')
    expect(input).toHaveValue(1800)
  })

  it('prefills from the override once one is set, not from the type default', async () => {
    mockDetail(buildDetail({ deviceType: 'Sensor', freshnessTtlSecondsEffective: 2400, freshnessTtlSecondsOverride: 2400 }))

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await openDiagnosticsBlock(/^Labels and metadata/)
    expect(await screen.findByTestId('freshness-ttl-input')).toHaveValue(2400)
  })

  it('says a device with no silence window is judged by availability instead of showing a bare zero', async () => {
    mockDetail(buildDetail({ deviceType: 'Switch', freshnessTtlSecondsEffective: 0, freshnessTtlSecondsOverride: null }))

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await openDiagnosticsBlock(/^Labels and metadata/)
    expect(await screen.findByTestId('freshness-ttl-input')).toHaveValue(null)
    expect(screen.getByText(/No silence window \(judged by availability\)/)).toBeInTheDocument()
  })

  it.each([
    { deviceType: 'SmokeCoDetector', warned: true },
    { deviceType: 'GasDetector', warned: true },
    { deviceType: 'Sensor', warned: false },
  ])('warns about a once-a-day report before a $deviceType gets a window: $warned', async ({ deviceType, warned }) => {
    mockDetail(buildDetail({ deviceType, freshnessTtlSecondsEffective: 0, freshnessTtlSecondsOverride: null }))

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await openDiagnosticsBlock(/^Labels and metadata/)
    await screen.findByTestId('freshness-ttl-input')
    expect(screen.queryByText(/reports only once a day or less/) !== null).toBe(warned)
  })

  it('sends nothing for the window when the operator never touched the field', async () => {
    const user = setupUser()
    mockDetail(buildDetail({ deviceType: 'Sensor', friendlyName: 'Probe', freshnessTtlSecondsEffective: 1800, freshnessTtlSecondsOverride: 1800 }))
    const updateMetadata = vi.spyOn(apiClient.devices, 'updateMetadata').mockResolvedValue(undefined as never)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })
    await openDiagnosticsBlock(/^Labels and metadata/)
    await user.click(await screen.findByRole('button', { name: /save metadata/i }))

    await vi.waitFor(() => expect(updateMetadata).toHaveBeenCalledTimes(1))
    expect(updateMetadata.mock.calls[0][1]).not.toHaveProperty('freshnessTtlSecondsOverride')
  })

  it('sends the window the operator typed', async () => {
    const user = setupUser()
    mockDetail(buildDetail({ deviceType: 'Sensor', friendlyName: 'Probe', freshnessTtlSecondsEffective: 1800, freshnessTtlSecondsOverride: null }))
    const updateMetadata = vi.spyOn(apiClient.devices, 'updateMetadata').mockResolvedValue(undefined as never)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })
    await openDiagnosticsBlock(/^Labels and metadata/)
    const input = await screen.findByTestId('freshness-ttl-input')
    await user.clear(input)
    await user.type(input, '3600')
    await user.click(screen.getByRole('button', { name: /save metadata/i }))

    await vi.waitFor(() => expect(updateMetadata).toHaveBeenCalledTimes(1))
    const payload = updateMetadata.mock.calls[0][1] as { freshnessTtlSecondsOverride?: number }
    expect(payload.freshnessTtlSecondsOverride).toBe(3600)
  })

  it('sends zero when the operator empties the field, which is how the default is restored', async () => {
    const user = setupUser()
    mockDetail(buildDetail({ deviceType: 'Sensor', friendlyName: 'Probe', freshnessTtlSecondsEffective: 2400, freshnessTtlSecondsOverride: 2400 }))
    const updateMetadata = vi.spyOn(apiClient.devices, 'updateMetadata').mockResolvedValue(undefined as never)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })
    await openDiagnosticsBlock(/^Labels and metadata/)
    await user.clear(await screen.findByTestId('freshness-ttl-input'))
    await user.click(screen.getByRole('button', { name: /save metadata/i }))

    await vi.waitFor(() => expect(updateMetadata).toHaveBeenCalledTimes(1))
    const payload = updateMetadata.mock.calls[0][1] as { freshnessTtlSecondsOverride?: number }
    expect(payload.freshnessTtlSecondsOverride).toBe(0)
  })

  it('an untouched gang field never deletes; a typed-then-cleared gang field submits null', async () => {
    const user = setupUser()
    mockDetail(
      buildDetail({
        deviceType: 'Outlet',
        friendlyName: 'Patio Outlet',
        availabilityDescriptor: {
          deviceType: 'Outlet',
          capabilities: [
            {
              key: 'outlet.channels',
              kind: CapabilityKind.Channel,
              controllable: true,
              isCritical: false,
              label: 'State',
              channels: [{ number: 1, sourceId: null, label: 'State' , controllable: true }],
            },
          ],
        },
        canonicalState: {
          'outlet.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: true },
        },
      }),
    )
    const updateMetadata = vi.spyOn(apiClient.devices, 'updateMetadata').mockResolvedValue(undefined as never)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })

    await openDiagnosticsBlock(/^Labels and metadata/)
    await user.click(await screen.findByRole('button', { name: /show critical capabilities/i }))
    await user.click(screen.getByRole('switch', { name: /outlet\.channels/i }))
    await user.click(screen.getByRole('button', { name: /save metadata/i }))

    await vi.waitFor(() => expect(updateMetadata).toHaveBeenCalledTimes(1))
    const firstPayload = updateMetadata.mock.calls[0][1] as {
      capabilityFriendlyNames?: Record<string, string | null>
      criticalCapabilities?: Record<string, boolean>
    }
    expect(firstPayload.criticalCapabilities?.['outlet.channels']).toBe(true)
    expect(firstPayload.capabilityFriendlyNames).not.toHaveProperty('outlet.channels[1].isOn')

    await user.click(screen.getByRole('button', { name: /show property labels/i }))
    const gang = await screen.findByLabelText('outlet.channels[1].isOn')
    await user.type(gang, 'x')
    await user.clear(gang)
    await user.click(screen.getByRole('button', { name: /save metadata/i }))

    await vi.waitFor(() => expect(updateMetadata).toHaveBeenCalledTimes(2))
    const secondPayload = updateMetadata.mock.calls[1][1] as { capabilityFriendlyNames?: Record<string, string | null> }
    expect(secondPayload.capabilityFriendlyNames).toHaveProperty('outlet.channels[1].isOn')
    expect(secondPayload.capabilityFriendlyNames?.['outlet.channels[1].isOn']).toBeNull()
  })

  it('a device with an empty capabilities array but a channel-bearing descriptor still shows the panel and its gang fields', async () => {
    const user = setupUser()
    mockDetail(
      buildDetail({
        deviceType: 'Outlet',
        friendlyName: 'Descriptor Only',
        capabilities: [],
        availabilityDescriptor: {
          deviceType: 'Outlet',
          capabilities: [
            {
              key: 'outlet.channels',
              kind: CapabilityKind.Channel,
              controllable: true,
              isCritical: false,
              label: 'State',
              channels: [{ number: 1, sourceId: null, label: 'State' , controllable: true }],
            },
          ],
        },
        canonicalState: {
          'outlet.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: true },
        },
      }),
    )

    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })

    await openDiagnosticsBlock(/^Labels and metadata/)
    const toggle = await screen.findByRole('button', { name: /show property labels/i })
    await user.click(toggle)
    expect(await screen.findByLabelText('outlet.channels[1].isOn')).toBeInTheDocument()
  })

  it('collapses the critical-capabilities editor by default and reveals its switches on toggle', async () => {
    const user = setupUser()
    mockDetail(
      buildDetail({
        deviceType: 'Outlet',
        friendlyName: 'Critical Outlet',
        availabilityDescriptor: {
          deviceType: 'Outlet',
          capabilities: [
            { key: 'outlet.isOn', kind: CapabilityKind.Toggle, controllable: true, isCritical: false, label: 'State' },
          ],
        },
        canonicalState: {
          'outlet.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        },
      }),
    )

    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })

    await openDiagnosticsBlock(/^Labels and metadata/)
    const toggle = await screen.findByRole('button', { name: /show critical capabilities/i })
    expect(screen.queryByRole('switch', { name: /outlet\.isOn/i })).toBeNull()

    await user.click(toggle)
    expect(await screen.findByRole('switch', { name: /outlet\.isOn/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /hide critical capabilities/i })).toBeInTheDocument()
  })

  it('assigns the chosen room through the logical Assign Room dialog, never a null', async () => {
    const user = setupUser()
    const assignRoom = vi.spyOn(apiClient.logicalDevices, 'assignRoom').mockResolvedValue(undefined)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalPatioOutlet}` })

    await chooseFromMenu('Change room')
    const dialog = await screen.findByRole('dialog')
    await user.selectOptions(within(dialog).getByRole('combobox'), roomsFixture[1].id)
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await vi.waitFor(() => expect(assignRoom).toHaveBeenCalledTimes(1))
    expect(assignRoom.mock.calls[0][0]).toBe(testIds.logicalPatioOutlet)
    expect(assignRoom.mock.calls[0][1]).toEqual({ roomId: roomsFixture[1].id })
  })

  it('keeps the Advanced device detail on its own route, unchanged by the Basic drawer', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await openTab('Diagnostics')
    expect(await screen.findByRole('button', { name: /^Device identifiers/ })).toBeInTheDocument()
    expect(screen.queryByTestId('basic-drawer-cards')).not.toBeInTheDocument()
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })
})

describe('LogicalDeviceDetailPage typed-list invalidation', () => {
  function mockKitchenLight() {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.logicalKitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.logicalKitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)
  }

  it('invalidates the typed device LIST after a rename, not just this device’s own entry', async () => {
    const user = setupUser()
    mockKitchenLight()
    const rename = vi.spyOn(apiClient.logicalDevices, 'rename').mockResolvedValue(undefined)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })
    await screen.findByText('At a glance')

    const invalidate = vi.spyOn(queryClient, 'invalidateQueries')
    const invalidatedKeys = () => invalidate.mock.calls.map((call) => call[0]?.queryKey)

    await user.click(await screen.findByTestId('device-rename-button'))
    const dialog = await screen.findByRole('dialog')
    const field = within(dialog).getByLabelText(/friendly name/i)
    await user.clear(field)
    await user.type(field, 'Pantry Light')
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await vi.waitFor(() => expect(rename).toHaveBeenCalledTimes(1))
    expect(rename).toHaveBeenCalledWith(testIds.logicalKitchenLight, { friendlyName: 'Pantry Light' })

    await vi.waitFor(() => {
      expect(invalidatedKeys()).toContainEqual([...queryKeys.typedDevices])
    })
    expect(invalidatedKeys()).toContainEqual(['logical-devices'])
  })

  it('invalidates the typed device LIST after a room assignment too', async () => {
    const user = setupUser()
    mockKitchenLight()
    const assignRoom = vi.spyOn(apiClient.logicalDevices, 'assignRoom').mockResolvedValue(undefined)

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })
    await screen.findByText('At a glance')

    const invalidate = vi.spyOn(queryClient, 'invalidateQueries')
    const invalidatedKeys = () => invalidate.mock.calls.map((call) => call[0]?.queryKey)

    await chooseFromMenu('Change room')
    const dialog = await screen.findByRole('dialog')
    await user.selectOptions(within(dialog).getByRole('combobox'), roomsFixture[1].id)
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await vi.waitFor(() => expect(assignRoom).toHaveBeenCalledTimes(1))

    await vi.waitFor(() => {
      expect(invalidatedKeys()).toContainEqual([...queryKeys.typedDevices])
    })
  })

  describe('model findings', () => {
    const otherDevice = '99999999-9999-4999-8999-999999999999'
    const finding = (id: string, objectType: string, message: string) => ({
      id, deviceId: testIds.logicalKitchenLight, objectType, objectId: otherDevice, reference: 'x', code: 'device.channel.missing',
      message, severity: 'Error', modelEventId: null, createdAtUtc: '2026-04-09T10:00:00Z', clearedAtUtc: null,
    })

    it('lists the open findings on the device and picks up a new one pushed live', async () => {
      let open = [finding('12121212-1212-4121-8121-121212121212', 'automation', 'Channel 2 no longer exists')]
      server.use(http.get(`/api/devices/${testIds.logicalKitchenLight}/model-findings`, () => HttpResponse.json(open)))

      await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

      expect(await screen.findByRole('heading', { name: 'Error · Automation' })).toBeInTheDocument()
      expect(screen.getByText('Channel 2 no longer exists')).toBeInTheDocument()

      open = [...open, finding('34343434-3434-4343-8343-343434343434', 'scene', 'Scene lost a feature')]
      act(() => relayDeviceModelFindingsChanged({ deviceId: testIds.logicalKitchenLight, objects: [{ objectType: 'scene', objectId: otherDevice }] }))

      expect(await screen.findByText('Scene lost a feature')).toBeInTheDocument()
    })

    const wireAlert = {
      id: '77777777-7777-4777-8777-777777777777', kind: 'device.dependencies_broken', box: 'AutomationsAndDevices', lifecycle: 'Condition',
      severity: 'Error', state: 'Open', active: true, message: 'Dependencies of this device are broken', fixHint: null, repairFlowId: null,
      docsPath: null, docsUrl: null, fixRoute: null, parameters: {}, pluginInstanceId: null, occurrence: 1, occurrenceCount: 1,
      firstSeenAtUtc: '2026-01-01T00:00:00Z', lastSeenAtUtc: '2026-01-01T00:00:00Z', resolvedAtUtc: null, attentionEpoch: 1,
      attentionSinceUtc: '2026-01-01T00:00:00Z', needsAttention: true, suppressed: false, acknowledged: false, acknowledgedBy: null,
      acknowledgedAtUtc: null, suppressions: [], canAct: false, metadataJson: null,
    }

    it('shows the device\'s broken-dependencies alert above its findings for a device manager', async () => {
      let subject: string | null = null
      server.use(http.get('/api/alerts', ({ request }) => {
        subject = new URL(request.url).searchParams.get('subjectId') ?? subject
        return HttpResponse.json({ items: [wireAlert], total: 1, attentionCount: 1, criticalCount: 0 })
      }))

      await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

      const row = await screen.findByLabelText('Device alerts')
      expect(within(row).getByText('Dependencies of this device are broken')).toBeInTheDocument()
      expect(subject).toBe(testIds.logicalKitchenLight)
    })

    it('neither asks for the alert row nor draws it without devices.manage', async () => {
      let alertRequests = 0
      server.use(http.get('/api/alerts', () => { alertRequests += 1; return HttpResponse.json({ items: [wireAlert], total: 1, attentionCount: 1, criticalCount: 0 }) }))

      await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}`, user: buildUser(['devices.view']) })

      await screen.findByRole('heading', { name: 'Kitchen Light' })
      expect(screen.queryByLabelText('Device alerts')).not.toBeInTheDocument()
      expect(alertRequests).toBe(0)
    })

    it('nests the finding groups one level under the section heading', async () => {
      server.use(http.get(`/api/devices/${testIds.logicalKitchenLight}/model-findings`, () => HttpResponse.json([
        finding('12121212-1212-4121-8121-121212121212', 'automation', 'Channel 2 no longer exists'),
      ])))

      await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

      const section = await screen.findByRole('heading', { name: 'Model findings', level: 2 })
      expect(section).toBeInTheDocument()
      expect(screen.getByRole('region', { name: 'Model findings' })).toBeInTheDocument()
      expect(await screen.findByRole('heading', { name: 'Error · Automation', level: 3 })).toBeInTheDocument()
    })

    it('neither requests nor shows findings for a user without devices.view', async () => {
      let findingRequests = 0
      server.use(http.get(`/api/devices/${testIds.logicalKitchenLight}/model-findings`, () => {
        findingRequests += 1
        return HttpResponse.json([], { status: 403 })
      }))

      await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}`, user: buildUser(['devices.control']) })

      await screen.findByRole('heading', { name: 'Kitchen Light' })
      expect(screen.queryByRole('heading', { name: 'Model findings' })).not.toBeInTheDocument()
      expect(screen.queryByText('Findings could not be loaded.')).not.toBeInTheDocument()
      expect(findingRequests).toBe(0)
    })

    it('hides the findings panel for a manager without devices.view when there is no alert', async () => {
      server.use(http.get('/api/alerts', () => HttpResponse.json({ items: [], total: 0, attentionCount: 0, criticalCount: 0 })))
      await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}`, user: buildUser(['devices.manage']) })
      await screen.findByRole('heading', { name: 'Kitchen Light' })
      expect(screen.queryByRole('heading', { name: 'Model findings' })).not.toBeInTheDocument()
    })

    it('draws no findings box when the device has no findings and no alert', async () => {
      await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

      await waitFor(() => expect(queryClient.getQueryData(queryKeys.modelFindingsForDevice(testIds.logicalKitchenLight))).toEqual([]))
      await screen.findByRole('heading', { name: 'Kitchen Light' })
      expect(screen.queryByRole('heading', { name: 'Model findings' })).not.toBeInTheDocument()
      expect(screen.queryByText('No findings')).not.toBeInTheDocument()
      expect(screen.queryByText('Loading findings…')).not.toBeInTheDocument()
    })

    it('still shows a findings load error in the box', async () => {
      server.use(http.get(`/api/devices/${testIds.logicalKitchenLight}/model-findings`, () => new HttpResponse(null, { status: 404 })))

      await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

      await screen.findByRole('heading', { name: 'Kitchen Light' })
      expect(await screen.findByText('Findings could not be loaded.')).toBeInTheDocument()
      expect(screen.getByRole('heading', { name: 'Model findings', level: 2 })).toBeInTheDocument()
    })

    it('prints one Model findings heading when both a finding and the alert row exist', async () => {
      server.use(
        http.get('/api/alerts', () => HttpResponse.json({ items: [wireAlert], total: 1, attentionCount: 1, criticalCount: 0 })),
        http.get(`/api/devices/${testIds.logicalKitchenLight}/model-findings`, () => HttpResponse.json([
          finding('12121212-1212-4121-8121-121212121212', 'automation', 'Channel 2 no longer exists'),
        ])),
      )

      await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

      expect(await screen.findByText('Dependencies of this device are broken')).toBeInTheDocument()
      expect(await screen.findByText('Channel 2 no longer exists')).toBeInTheDocument()
      expect(screen.getAllByRole('heading', { name: 'Model findings' })).toHaveLength(1)
    })
  })
})

describe('LogicalDeviceDetailPage Diagnostics', () => {
  function stubKitchenLight() {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(typedDeviceDetailsFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue(deviceHistoryFixture[testIds.kitchenLight])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)
  }

  it('keeps the technical blocks collapsed, each header carrying its count, and opens one on demand', async () => {
    stubKitchenLight()
    const fieldCount = Object.keys(typedDeviceDetailsFixture[testIds.kitchenLight].state ?? {}).length

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await openTab('Diagnostics')
    const rawState = await screen.findByRole('button', { name: `Raw state · ${fieldCount}` })
    expect(rawState).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText(/"brightness"/)).not.toBeInTheDocument()

    await userEvent.click(rawState)

    expect(rawState).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText(/"brightness"/)).toBeInTheDocument()
  })

  it('shows no Diagnostics in Basic', async () => {
    seedViewMode('basic')
    stubKitchenLight()

    await renderApp({ path: `/app/logical-devices/${testIds.logicalKitchenLight}` })

    await screen.findByText('At a glance')
    expect(screen.queryByRole('heading', { name: 'Diagnostics' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Raw state/ })).not.toBeInTheDocument()
  })
})
