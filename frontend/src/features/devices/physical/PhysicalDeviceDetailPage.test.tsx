import { cleanup, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'

import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { formatTimestamp } from '../../../lib/formatDate'
import { queryKeys } from '../../../lib/queryKeys'
import { buildUser, physicalDeviceDetailsFixture, testIds } from '../../../test/fixtures'
import { renderApp, warmUpRoute } from '../../../test/render'
import { server } from '../../../test/server'
import { DIAGNOSTICS_STORAGE_KEY } from '../components/diagnosticsBlocks'
import { resetViewModeStore, useViewModeStore } from '../../viewMode/viewModeStore'

const STANDBY = `/app/devices/sources/${testIds.sourceKitchenGh}`
const PRIMARY = `/app/devices/sources/${testIds.sourceKitchenZ2m}`
const ONLY_SOURCE = `/app/devices/sources/${testIds.sourceHallZ2m}`

function seedViewMode(mode: 'basic' | 'advanced') {
  useViewModeStore.setState({ mode })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: mode } }),
    ),
  )
}

const ADVANCED_NON_MANAGER = ['devices.view', 'devices.control', 'integrations.manage']

async function openDiagnosticsBlock(name: RegExp) {
  await userEvent.click(await screen.findByRole('tab', { name: 'Diagnostics' }))
  await userEvent.click(await screen.findByRole('button', { name }))
}

async function chooseFromMenu(name: string) {
  await userEvent.click(await screen.findByRole('button', { name: 'More actions' }))
  await userEvent.click(await screen.findByRole('menuitem', { name }))
}

beforeAll(async () => {
  seedViewMode('advanced')
  await warmUpRoute({ path: STANDBY }, (wait) => screen.findByRole('heading', { name: 'Kitchen Light Cloud' }, wait))
})

beforeEach(() => {
  seedViewMode('advanced')
})

afterEach(() => {
  resetViewModeStore()
  window.localStorage.removeItem(DIAGNOSTICS_STORAGE_KEY)
})

function recordRenameBodies(): Array<Promise<{ friendlyName: string | null }>> {
  const bodies: Array<Promise<{ friendlyName: string | null }>> = []
  server.use(
    http.put('/api/devices/sources/:sourceId/name', ({ request }) => {
      bodies.push(request.clone().json() as Promise<{ friendlyName: string | null }>)
      return undefined
    }),
  )
  return bodies
}

function countSourceGets(sourceId: string) {
  const counts = { detail: 0, list: 0 }
  server.use(
    http.get('/api/devices/sources/:sourceId', ({ params }) => {
      if (String(params.sourceId) === sourceId) counts.detail += 1
      return undefined
    }),
    http.get('/api/devices/sources', () => {
      counts.list += 1
      return undefined
    }),
  )
  return counts
}

function commandResponse(deviceId: string, commandName: string) {
  return {
    commandLogId: crypto.randomUUID(),
    deviceId,
    commandName,
    status: 'Accepted',
    failureReason: null,
    createdAtUtc: '2026-03-31T18:20:00Z',
    completedAtUtc: null,
  }
}

describe('PhysicalDeviceDetailPage', () => {
  it('renders the non-active source’s own header, health and canonical state', async () => {
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()

    expect(screen.queryByText('gh-kitchen-light-001')).not.toBeInTheDocument()
    expect(screen.getByText(/^Degraded · stale · Kitchen · Example Plugin · /)).toBeInTheDocument()
    expect(await screen.findByText(/ · Secondary source · Light$/)).toBeInTheDocument()

    expect(screen.queryByText(/^Online/)).not.toBeInTheDocument()
    expect(screen.queryByText('Primary')).not.toBeInTheDocument()
    expect(screen.getByText('Secondary')).toBeInTheDocument()

    expect(screen.getByTestId('device-state-text')).toHaveTextContent('Off')
    const brightness = within(screen.getByTestId('brightness-slider')).getByRole('slider')
    expect((brightness as HTMLInputElement).value).toBe('12')
    expect(screen.queryByText('87 %')).not.toBeInTheDocument()
    expect(screen.queryByTestId('color-temp-slider')).not.toBeInTheDocument()

    expect(screen.getByRole('link', { name: 'Part of Kitchen Light' })).toHaveAttribute(
      'href',
      `/app/logical-devices/${testIds.logicalKitchenLight}`,
    )
    expect(screen.getByText('Last seen')).toBeInTheDocument()

    await openDiagnosticsBlock(/^Source identifiers/)
    expect(screen.getByRole('heading', { name: /^Source identifiers · \d+$/ })).toBeInTheDocument()
    expect(screen.getAllByText('gh-kitchen-light-001').length).toBeGreaterThan(0)
    expect(screen.queryByText('0x00124b0022aa55bb')).not.toBeInTheDocument()
    const priority = screen.getByText('Failover priority').parentElement as HTMLElement
    expect(within(priority).getByText('1')).toBeInTheDocument()

    const lastSeen = screen.getByText('Last seen').parentElement as HTMLElement
    expect(within(lastSeen).getByText(formatTimestamp('2026-03-31T17:55:00Z'))).toBeInTheDocument()
    expect(screen.queryByText(/^Last heard/)).not.toBeInTheDocument()

    await openDiagnosticsBlock(/^Raw state/)
    expect(screen.getByText(/"brightness": 12/)).toBeInTheDocument()
  })

  it('sends a control command to THIS SOURCE’s endpoint, addressed by the source id', async () => {
    const postedPaths: string[] = []
    server.use(
      http.post('/api/devices/sources/:sourceId/canonical-commands', ({ request, params }) => {
        postedPaths.push(new URL(request.url).pathname)
        return HttpResponse.json(
          commandResponse(testIds.logicalKitchenLight, `source:${String(params.sourceId)}`),
        )
      }),
      http.post('/api/devices/:deviceId/canonical-commands', ({ request }) => {
        postedPaths.push(new URL(request.url).pathname)
        return HttpResponse.json(commandResponse(testIds.logicalKitchenLight, 'logical'))
      }),
    )

    await renderApp({ path: STANDBY })

    const toggle = await screen.findByLabelText('Toggle Kitchen Light Cloud')
    await userEvent.click(toggle)

    await waitFor(() => expect(postedPaths).toHaveLength(1))
    expect(postedPaths[0]).toBe(
      `/api/devices/sources/${testIds.sourceKitchenGh}/canonical-commands`,
    )
    expect(postedPaths[0]).not.toContain(testIds.logicalKitchenLight)
    expect(postedPaths[0]).not.toContain(testIds.sourceKitchenZ2m)
  })

  it('hides the identifiers card and the logical-device link without devices.manage', async () => {
    await renderApp({ path: STANDBY, user: buildUser(ADVANCED_NON_MANAGER) })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    expect(screen.getByRole('tab', { name: 'Diagnostics' })).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: /^Source identifiers/ })).not.toBeInTheDocument()
    expect(screen.queryByText('Device source ID')).not.toBeInTheDocument()
    expect(screen.queryByText('Failover priority')).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Part of Kitchen Light' })).not.toBeInTheDocument()
  })

  it('warns that telemetry is not fresh for a non-fresh source, and stays quiet for a fresh one', async () => {
    await renderApp({ path: PRIMARY })
    expect(await screen.findByRole('heading', { name: 'Kitchen Light Zigbee' })).toBeInTheDocument()
    expect(screen.queryByRole('status')).not.toBeInTheDocument()

    cleanup()

    await renderApp({ path: STANDBY })
    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    expect(screen.getByRole('status')).toHaveTextContent('Freshness is stale')
  })

  it('renders no history box or chart — only a header link to the merged device’s history', async () => {
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    expect(screen.queryByTestId('device-history-legend')).not.toBeInTheDocument()
    expect(screen.queryByTestId('device-history-placeholder')).not.toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'History' })).not.toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'History (all sources)' })).toHaveAttribute(
      'href',
      `/app/logical-devices/${testIds.logicalKitchenLight}?tab=history`,
    )
  })

  it('shows the merged device’s state changes as Recent activity, since no source keeps its own', async () => {
    const id = testIds.logicalKitchenLight
    server.use(
      http.get(`/api/devices/${id}/history`, () =>
        HttpResponse.json({
          deviceId: id,
          fromUtc: '2026-03-30T18:00:00Z',
          toUtc: '2026-03-31T18:00:00Z',
          telemetry: [],
          stateEvents: [{
            id: '18181818-1818-4818-8818-181818181819',
            occurredAtUtc: '2026-03-31T15:00:00Z',
            stateProperty: 'light.isOn',
            previousValue: 'true',
            newValue: 'false',
            eventSource: 'automation',
          }],
        }),
      ),
    )

    await renderApp({ path: STANDBY })

    const activity = await screen.findByTestId('basic-activity-card')
    expect(within(activity).getAllByTestId('basic-activity-row')).toHaveLength(1)
    expect(within(activity).getByText(/Turned off/)).toBeInTheDocument()
  })

  it('links to the logical device page’s Basic tile editor, for a caller who can only view it', async () => {
    await renderApp({ path: STANDBY, user: buildUser(['devices.view', 'dashboards.edit']) })

    expect(await screen.findByRole('link', { name: 'Basic tile settings' })).toHaveAttribute(
      'href',
      `/app/logical-devices/${testIds.logicalKitchenLight}?tab=settings#basic-tile`,
    )
  })

  it('keeps the raw command in Diagnostics, collapsed until its block is opened', async () => {
    const user = setupUser()
    await renderApp({ path: STANDBY })

    await user.click(await screen.findByRole('tab', { name: 'Diagnostics' }))
    const block = await screen.findByRole('button', { name: /^Raw command/ })
    expect(screen.queryByRole('button', { name: 'Send raw command' })).not.toBeInTheDocument()

    await user.click(block)
    expect(await screen.findByRole('button', { name: 'Send raw command' })).toBeVisible()
    expect(screen.getByText(/bypassing the typed controls/)).toBeInTheDocument()

    await user.click(block)
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Send raw command' })).not.toBeInTheDocument())
  })

  it('offers the history link to a caller who only holds devices.view', async () => {
    await renderApp({ path: STANDBY, user: buildUser(['devices.view']) })

    expect(await screen.findByRole('link', { name: 'History (all sources)' })).toHaveAttribute(
      'href',
      `/app/logical-devices/${testIds.logicalKitchenLight}?tab=history`,
    )
    expect(screen.queryByRole('link', { name: 'Part of Kitchen Light' })).not.toBeInTheDocument()
  })

  it('is the page /app/devices/sources/:sourceId routes to — not the logical detail', async () => {
    await renderApp({ path: STANDBY })

    expect(within(await screen.findByRole('navigation', { name: 'Breadcrumb' })).getByRole('link', { name: 'Physical devices' })).toBeInTheDocument()
    await openDiagnosticsBlock(/^Source identifiers/)
    expect(screen.getByRole('heading', { name: /^Source identifiers · \d+$/ })).toBeInTheDocument()
    expect(screen.queryByTestId('device-assignment-card')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Save metadata' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Save assignment' })).not.toBeInTheDocument()
  })
})

describe('PhysicalDeviceDetailPage — Diagnostics', () => {
  it('keeps the technical blocks collapsed, each header carrying its count', async () => {
    await renderApp({ path: STANDBY })

    await userEvent.click(await screen.findByRole('tab', { name: 'Diagnostics' }))
    expect(screen.getByRole('button', { name: /^Source identifiers · \d+$/ })).toHaveAttribute('aria-expanded', 'false')
    expect(screen.getByRole('button', { name: /^Raw command · \d+$/ })).toHaveAttribute('aria-expanded', 'false')
    expect(screen.getByRole('button', { name: 'Raw state · 2' })).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText(/"brightness": 12/)).not.toBeInTheDocument()
    expect(screen.queryByText('Device source ID')).not.toBeInTheDocument()
  })

  it('keeps the replication status off the overview and on the Diagnostics tab', async () => {
    server.use(
      http.get('/api/devices/sources/:sourceId', ({ params }) =>
        HttpResponse.json({
          ...physicalDeviceDetailsFixture[String(params.sourceId)],
          workloadObservation: [
            {
              workloadInstanceId: '55555555-5555-5555-5555-555555555555',
              workloadId: 'adapter',
              availability: 'Replicated',
              complete: true,
              behindOwnerMs: 1200,
              ownerPaused: false,
            },
          ],
        }),
      ),
    )
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    const badge = await screen.findByTestId('workload-observation-badge')
    expect(badge).toHaveTextContent('Complete · 1.2 s behind')
    expect(badge.closest('[role="tabpanel"]')).toHaveAttribute('aria-labelledby', 'device-tab-diagnostics')

    await userEvent.click(await screen.findByRole('tab', { name: 'Diagnostics' }))
    expect(badge.closest('[role="tabpanel"]')).toBeVisible()
  })

  it('remembers an opened block for the next visit, and no other', async () => {
    await renderApp({ path: STANDBY })
    await openDiagnosticsBlock(/^Raw state/)
    expect(screen.getByText(/"brightness": 12/)).toBeInTheDocument()

    cleanup()
    await renderApp({ path: STANDBY })

    await userEvent.click(await screen.findByRole('tab', { name: 'Diagnostics' }))
    expect(await screen.findByRole('button', { name: /^Raw state/ })).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText(/"brightness": 12/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Source identifiers/ })).toHaveAttribute('aria-expanded', 'false')
  })

  it('still opens and closes a block when storage is unavailable', async () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new DOMException('blocked', 'SecurityError')
    })
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('blocked', 'SecurityError')
    })
    await renderApp({ path: STANDBY })

    await openDiagnosticsBlock(/^Raw state/)
    expect(screen.getByText(/"brightness": 12/)).toBeInTheDocument()
  })

  it('shows no Diagnostics in Basic', async () => {
    seedViewMode('basic')
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: 'Diagnostics' })).not.toBeInTheDocument()
    expect(screen.queryByText(/^Raw state/)).not.toBeInTheDocument()
    await waitFor(() => expect(queryClient.getQueryData(queryKeys.physicalDevices)).toBeDefined())
    expect(screen.queryByText(/ source · Light$/)).not.toBeInTheDocument()
  })
})

describe('PhysicalDeviceDetailPage — rename', () => {
  it('renames from the pencil beside the device name, and the heading shows the new name', async () => {
    await renderApp({ path: STANDBY })

    await userEvent.click(await screen.findByRole('button', { name: 'Rename Kitchen Light Cloud' }))
    const field = await screen.findByLabelText('Name')
    await userEvent.clear(field)
    await userEvent.type(field, 'Hall plug')
    await userEvent.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('heading', { name: 'Hall plug' })).toBeInTheDocument()
  })

  it('offers a plain Rename that does not claim the name stays on this page', async () => {
    await renderApp({ path: STANDBY })

    await userEvent.click(await screen.findByRole('button', { name: 'Rename Kitchen Light Cloud' }))
    const dialog = await screen.findByRole('dialog', { name: 'Rename' })

    expect(within(dialog).queryByText(/this page only|keeps its own name/i)).not.toBeInTheDocument()
    expect(within(dialog).queryByRole('link')).not.toBeInTheDocument()
    expect(screen.queryByText(/this page only/i)).not.toBeInTheDocument()
  })

  it('refreshes the logical device that lists this source, so its Sources tab shows the new name', async () => {
    const logicalDeviceId = testIds.logicalKitchenLight
    await renderApp({ path: STANDBY })
    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()

    const sourcesOf = async () =>
      (await queryClient.fetchQuery({
        queryKey: queryKeys.logicalDevices.detail(logicalDeviceId),
        queryFn: () => apiClient.logicalDevices.get(logicalDeviceId),
        staleTime: Infinity,
      })).sources
    expect((await sourcesOf()).find((source) => source.id === testIds.sourceKitchenGh)?.displayName).toBe('Kitchen Light Cloud')

    await userEvent.click(screen.getByTestId('device-rename-button'))
    const field = await screen.findByLabelText('Name')
    await userEvent.clear(field)
    await userEvent.type(field, 'Ceiling feed')
    await userEvent.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByRole('heading', { name: 'Ceiling feed' })).toBeInTheDocument()

    await waitFor(async () =>
      expect((await sourcesOf()).find((source) => source.id === testIds.sourceKitchenGh)?.displayName).toBe('Ceiling feed'),
    )
  })

  it('sends the trimmed override, and the list card’s label follows', async () => {
    const renameBodies = recordRenameBodies()
    const gets = countSourceGets(testIds.sourceKitchenGh)
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    await userEvent.click(screen.getByTestId('device-rename-button'))

    const field = await screen.findByLabelText('Name')
    await userEvent.clear(field)
    await userEvent.type(field, '   Kitchen Ceiling Feed   ')
    await userEvent.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(renameBodies).toHaveLength(1))
    expect(await renameBodies[0]).toEqual({ friendlyName: 'Kitchen Ceiling Feed' })

    expect(await screen.findByRole('heading', { name: 'Kitchen Ceiling Feed' })).toBeInTheDocument()
    expect(gets.detail).toBe(1)
    expect(gets.list).toBe(2)

    await userEvent.click(within(screen.getByRole('navigation', { name: 'Breadcrumb' })).getByRole('link', { name: 'Physical devices' }))
    expect(await screen.findByText('Kitchen Ceiling Feed')).toBeInTheDocument()
    expect(screen.queryByText('Kitchen Light Cloud')).not.toBeInTheDocument()
    expect(screen.getByText('Kitchen Light Zigbee')).toBeInTheDocument()
  })

  it('sends null for an empty field, so the display name falls back to the reported name', async () => {
    const renameBodies = recordRenameBodies()
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    await userEvent.click(screen.getByTestId('device-rename-button'))
    await userEvent.clear(await screen.findByLabelText('Name'))
    await userEvent.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(renameBodies).toHaveLength(1))
    expect(await renameBodies[0]).toEqual({ friendlyName: null })

    expect(await screen.findByRole('heading', { name: 'kitchen light' })).toBeInTheDocument()
  })

  it('seeds the field from friendlyName, so an unedited Save on a provider-named source sends null', async () => {
    const renameBodies = recordRenameBodies()
    await renderApp({ path: PRIMARY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Zigbee' })).toBeInTheDocument()
    await userEvent.click(screen.getByTestId('device-rename-button'))

    const field = await screen.findByLabelText('Name')
    expect(field).toHaveValue('')
    expect(field).not.toHaveValue('Kitchen Light Zigbee')

    await userEvent.click(screen.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(renameBodies).toHaveLength(1))
    const body = await renameBodies[0]
    expect(body).toEqual({ friendlyName: null })
    expect(body.friendlyName).not.toBe('Kitchen Light Zigbee')
  })
})

describe('PhysicalDeviceDetailPage — remove', () => {
  it('says the merged device keeps its other source when a sibling survives', async () => {
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    await chooseFromMenu('Remove source')

    expect(
      await screen.findByText('Removes this copy. Kitchen Light keeps its other 1 source.'),
    ).toBeInTheDocument()
    expect(screen.queryByText(/Kitchen Light Cloud keeps/)).not.toBeInTheDocument()
    expect(screen.queryByText(/removes the device itself/)).not.toBeInTheDocument()
  })

  it('fetches the plugin\'s notice when the dialog opens and shows it named after the plugin', async () => {
    let asked = 0
    server.use(
      http.get('/api/devices/sources/:sourceId/removal-notices', ({ params }) => {
        asked += 1
        expect(String(params.sourceId)).toBe(testIds.sourceKitchenGh)
        return HttpResponse.json([
          { pluginDisplayName: 'Matter', notice: 'This device also leaves Reeve\'s Matter fabric and must be paired again to return.' },
        ])
      }),
    )
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    expect(asked).toBe(0)
    await chooseFromMenu('Remove source')

    const dialog = await screen.findByRole('dialog')
    const notice = await within(dialog).findByRole('note')
    expect(notice).toHaveTextContent('Matter notes')
    expect(notice).toHaveTextContent('must be paired again to return')
    expect(asked).toBe(1)
  })

  it('keeps the confirm button usable while the notice loads', async () => {
    server.use(http.get('/api/devices/sources/:sourceId/removal-notices', () => new Promise<never>(() => {})))
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    await chooseFromMenu('Remove source')

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByRole('button', { name: /remove source permanently/i })).toBeEnabled()
  })

  it('shows no notice when the plugin has nothing to add', async () => {
    await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    await chooseFromMenu('Remove source')

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).queryByRole('note')).not.toBeInTheDocument()
  })

  it('says the device itself goes when this is its only source', async () => {
    await renderApp({ path: ONLY_SOURCE })

    expect(await screen.findByRole('heading', { name: 'Hall Sensor Zigbee' })).toBeInTheDocument()
    await chooseFromMenu('Remove source')

    expect(
      await screen.findByText(
        "This is the only source of Hall Sensor. Removing it removes the device itself, with its scenes' actions, helpers and access grants.",
      ),
    ).toBeInTheDocument()
    expect(screen.queryByText(/keeps its other/)).not.toBeInTheDocument()
  })

  it('navigates to the surviving logical device when only this copy went', async () => {
    const { router } = await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    await chooseFromMenu('Remove source')
    await userEvent.click(await screen.findByRole('button', { name: 'Remove source permanently' }))

    await waitFor(() =>
      expect(router.state.location.pathname).toBe(
        `/app/logical-devices/${testIds.logicalKitchenLight}`,
      ),
    )
  })

  it('still navigates to the surviving logical device when the realtime removal beats the response', async () => {
    let removed = false
    let detailRefetched = () => {}
    const refetched = new Promise<void>((resolve) => {
      detailRefetched = resolve
    })
    server.use(
      http.get('/api/devices/sources/:sourceId', () => {
        if (!removed) return undefined
        detailRefetched()
        return new HttpResponse(null, { status: 404 })
      }),
      http.delete('/api/devices/sources/:sourceId', async ({ params }) => {
        removed = true
        queryClient.removeQueries({ queryKey: queryKeys.physicalDevice(String(params.sourceId)), exact: true })
        void queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevices })
        await refetched
        return HttpResponse.json({ removedSourceId: String(params.sourceId), removedLogicalDeviceId: null })
      }),
    )
    const { router } = await renderApp({ path: STANDBY })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    await chooseFromMenu('Remove source')
    await userEvent.click(await screen.findByRole('button', { name: 'Remove source permanently' }))

    await waitFor(() =>
      expect(router.state.location.pathname).toBe(
        `/app/logical-devices/${testIds.logicalKitchenLight}`,
      ),
    )
  })

  it('leaves the typed-devices inventory stale when a surviving sibling was promoted', async () => {
    queryClient.setQueryData(queryKeys.typedDevices, [{ id: testIds.logicalKitchenLight }])
    expect(queryClient.getQueryState(queryKeys.typedDevices)?.isInvalidated).toBe(false)

    const { router } = await renderApp({ path: STANDBY })
    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    await chooseFromMenu('Remove source')
    await userEvent.click(await screen.findByRole('button', { name: 'Remove source permanently' }))

    await waitFor(() =>
      expect(router.state.location.pathname).toBe(
        `/app/logical-devices/${testIds.logicalKitchenLight}`,
      ),
    )
    expect(queryClient.getQueryState(queryKeys.typedDevices)?.isInvalidated).toBe(true)
    expect(router.state.location.pathname).not.toBe('/app/devices')
  })

  it('navigates to the physical inventory when the last source took the device with it', async () => {
    const { router } = await renderApp({ path: ONLY_SOURCE })

    expect(await screen.findByRole('heading', { name: 'Hall Sensor Zigbee' })).toBeInTheDocument()
    await chooseFromMenu('Remove source')
    await userEvent.click(await screen.findByRole('button', { name: 'Remove source permanently' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/app/devices'))
    expect(await screen.findByText('Kitchen Light Zigbee')).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByText('Hall Sensor Zigbee')).not.toBeInTheDocument())
  })

  it('offers neither Rename nor Remove without devices.manage', async () => {
    await renderApp({ path: STANDBY, user: buildUser(['devices.view', 'devices.control']) })

    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    expect(screen.queryByTestId('device-rename-button')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'More actions' })).not.toBeInTheDocument()
  })

  it('cannot double-submit the removal', async () => {
    const deletedSourceIds: string[] = []
    let releaseDelete = () => {}
    const inFlight = new Promise<void>((resolve) => {
      releaseDelete = resolve
    })
    server.use(
      http.delete('/api/devices/sources/:sourceId', async ({ params }) => {
        deletedSourceIds.push(String(params.sourceId))
        await inFlight
        return HttpResponse.json({
          removedSourceId: String(params.sourceId),
          removedLogicalDeviceId: null,
        })
      }),
    )

    const { router } = await renderApp({ path: STANDBY })
    expect(await screen.findByRole('heading', { name: 'Kitchen Light Cloud' })).toBeInTheDocument()
    await chooseFromMenu('Remove source')
    await userEvent.click(await screen.findByRole('button', { name: 'Remove source permanently' }))

    await waitFor(() => expect(deletedSourceIds).toHaveLength(1))
    expect(screen.getByRole('button', { name: 'Remove source permanently' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Cancel' })).toBeDisabled()

    releaseDelete()
    await waitFor(() =>
      expect(router.state.location.pathname).toBe(
        `/app/logical-devices/${testIds.logicalKitchenLight}`,
      ),
    )
    expect(deletedSourceIds).toEqual([testIds.sourceKitchenGh])
  })
})
