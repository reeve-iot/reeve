import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { act, fireEvent, screen, waitFor, within, cleanup } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import type { LogicalDevice, SourceHealth } from '../../../contracts/generated/devices'
import type { UserPreferencesResponse } from '../../../contracts/generated/dashboards'
import { apiClient } from '../../../lib/api'
import { FAVOURITES_MUTATION_KEY } from '../../../lib/favouritesMutation'
import { ApiError } from '../../../lib/http'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { logicalDevicesFixture, testIds, typedDevicesFixture } from '../../../test/fixtures'
import { renderApp, warmUpRoute } from '../../../test/render'
import { server } from '../../../test/server'
import { flushPending } from '../../../test/settle'
import { BASIC_AVAILABILITY_REFETCH_MS } from '../typedDevicesQuery'
import { resetViewModeStore } from '../../viewMode/viewModeStore'

const CARD = '[data-testid="logical-device-card"]'

function cardFor(friendlyName: string): HTMLElement {
  const card = screen.getByText(friendlyName).closest(CARD)
  expect(card).not.toBeNull()
  return card as HTMLElement
}

function serveLogicalDevices(devices: LogicalDevice[]): void {
  server.use(
    http.get('/api/logical-devices', () =>
      HttpResponse.json({
        items: devices,
        totalCount: devices.length,
        pageIndex: 0,
        pageSize: 20,
        totalPages: 1,
      }),
    ),
  )
}

function serveTypedDevicesOnLogicalIds(
  edit: (typed: TypedDeviceSummary) => TypedDeviceSummary = (typed) => typed,
): void {
  const logicalIdByTypedId: Record<string, string> = {
    [testIds.kitchenLight]: testIds.logicalKitchenLight,
    [testIds.hallSensor]: testIds.logicalHallSensor,
    [testIds.patioOutlet]: testIds.logicalPatioOutlet,
  }

  const rekeyed = typedDevicesFixture.map((typed) => {
    const logicalId = logicalIdByTypedId[typed.id] ?? typed.id
    return edit({
      ...typed,
      id: logicalId,
      effectiveAccess: { ...typed.effectiveAccess, deviceId: logicalId },
    })
  })

  server.use(http.get('/api/devices', () => HttpResponse.json(rekeyed)))
}

function withSourceHealth(
  device: LogicalDevice,
  sourceId: string,
  health: SourceHealth,
): LogicalDevice {
  return {
    ...device,
    sources: device.sources.map((source) => (source.id === sourceId ? { ...source, health } : source)),
  }
}

beforeAll(async () => {
  await warmUpRoute({ path: '/app/logical-devices' }, async (wait) => {
    await screen.findByRole('heading', { level: 1, name: 'Logical devices' }, wait)
    await screen.findAllByText('Kitchen Light', {}, wait)
  })
})

afterEach(() => {
  queryClient.clear()
})

describe('LogicalDevicesPage', () => {
  it('rides the shell\'s device-hub connection instead of opening a second one', async () => {
    ;(globalThis as Record<string, unknown>).__signalRConns = []

    await renderApp({ path: '/app/logical-devices' })
    await screen.findByRole('heading', { level: 1, name: 'Logical devices' })

    const deviceHubs = ((globalThis as Record<string, unknown>).__signalRConns as { url: string }[])
      .filter((conn) => conn.url.includes('/hubs/devices'))
    expect(deviceHubs).toHaveLength(1)
  })

  it('titles the page with the nav label, as the page\'s only level-1 heading', async () => {
    await renderApp({ path: '/app/logical-devices' })

    await screen.findByRole('heading', { level: 1, name: 'Logical devices' })
    expect(screen.getAllByRole('heading', { level: 1 })).toHaveLength(1)
  })

  it('lists logical devices from the API', async () => {
    await renderApp({ path: '/app/logical-devices' })

    await waitFor(() => {
      expect(screen.getByText('Kitchen Light')).toBeInTheDocument()
      expect(screen.getByText('Hall Sensor')).toBeInTheDocument()
      expect(screen.getByText('Patio Outlet')).toBeInTheDocument()
    })
  })

  it('marks retired logical devices in the inventory', async () => {
    serveLogicalDevices([
      { ...logicalDevicesFixture[0], retiredAtUtc: '2026-10-07T12:00:00Z', sources: [], activeSourceId: null },
      logicalDevicesFixture[1],
      logicalDevicesFixture[2],
    ])

    await renderApp({ path: '/app/logical-devices' })

    const card = await screen.findByText('Kitchen Light')
    expect(cardFor('Kitchen Light')).toHaveTextContent('Retired')
    expect(card.closest(CARD)).toBeInTheDocument()
  })

  it('captions each card with its room and device type', async () => {
    await renderApp({ path: '/app/logical-devices' })

    await screen.findByText('Kitchen Light')
    expect(cardFor('Kitchen Light')).toHaveTextContent('Kitchen · Light')
    expect(cardFor('Hall Sensor')).toHaveTextContent('Hall · Sensor')
    expect(cardFor('Patio Outlet')).toHaveTextContent('Unassigned room · Outlet')
  })

  it('shows the ACTIVE source’s health, not a fold across the sources', async () => {
    serveLogicalDevices([
      withSourceHealth(logicalDevicesFixture[0], testIds.sourceKitchenZ2m, 'Degraded'),
      logicalDevicesFixture[1],
      logicalDevicesFixture[2],
    ])

    await renderApp({ path: '/app/logical-devices' })

    await screen.findByText('Kitchen Light')
    const status = (name: string) => within(cardFor(name)).getByTestId('device-status')
    expect(status('Kitchen Light')).toHaveTextContent(/^Degraded/)
    expect(status('Kitchen Light')).not.toHaveTextContent('Online')
    expect(screen.queryByText(/\d\/\d online/)).not.toBeInTheDocument()

    expect(status('Patio Outlet')).toHaveTextContent(/^Offline/)
  })

  it('renders the physical inventory’s card, without the per-source facts', async () => {
    serveTypedDevicesOnLogicalIds()

    await renderApp({ path: '/app/logical-devices' })

    await screen.findByText('Kitchen Light')
    const card = cardFor('Kitchen Light')

    const header = within(card).getByRole('link', { name: 'Open Kitchen Light detail' })
    expect(within(header).getByTestId('LightbulbOutlinedIcon')).toBeInTheDocument()
    expect(within(header).getByTestId('ChevronRightIcon')).toBeInTheDocument()

    expect(within(card).queryByText('0x00124b0022aa55bb')).not.toBeInTheDocument()
    expect(within(card).queryByText('gh-kitchen-light-001')).not.toBeInTheDocument()
    expect(within(card).queryByText('Zigbee2MQTT')).not.toBeInTheDocument()
    expect(within(card).queryByText('Prefer primary')).not.toBeInTheDocument()

    expect(
      within(card).getByRole('button', { name: 'Add to favourites: Kitchen Light' }),
    ).toBeInTheDocument()
  })

  it('takes the freshness from the canonical projection of the active source', async () => {
    serveTypedDevicesOnLogicalIds()

    await renderApp({ path: '/app/logical-devices' })

    await screen.findByText('Kitchen Light')
    expect(within(cardFor('Kitchen Light')).getByTestId('device-status')).toHaveTextContent(/^Online/)
    expect(within(cardFor('Hall Sensor')).getByTestId('device-status')).toHaveTextContent(/^Not reporting/)
  })

  it('renders the inline state preview from the active source’s canonical state', async () => {
    serveTypedDevicesOnLogicalIds()

    await renderApp({ path: '/app/logical-devices' })

    await screen.findByText('Kitchen Light')
    const preview = within(cardFor('Kitchen Light')).getByTestId('light-control-compact')
    expect(preview).toHaveAttribute('data-state-on', 'true')

    cleanup()
    queryClient.clear()
    serveTypedDevicesOnLogicalIds((typed) =>
      typed.id === testIds.logicalKitchenLight
        ? {
            ...typed,
            canonicalState: {
              ...typed.canonicalState,
              'light.isOn': { kind: CapabilityKind.Toggle, toggle: false },
            },
          }
        : typed,
    )
    await renderApp({ path: '/app/logical-devices' })
    await screen.findByText('Kitchen Light')
    expect(
      within(cardFor('Kitchen Light')).getByTestId('light-control-compact'),
    ).toHaveAttribute('data-state-on', 'false')
  })

  it('still renders a card for a device the canonical list does not carry', async () => {
    await renderApp({ path: '/app/logical-devices' })

    await screen.findByText('Kitchen Light')
    const card = cardFor('Kitchen Light')
    expect(within(card).getByTestId('device-status')).toHaveTextContent(/^Online/)
    expect(within(card).queryByTestId('light-control-compact')).not.toBeInTheDocument()
  })

  it('renders the Room/Type filter labels in the shrunk (floating) position', async () => {
    await renderApp({ path: '/app/logical-devices' })

    const roomLabel = await screen.findByText('Room', { selector: 'label' })
    const typeLabel = await screen.findByText('Type', { selector: 'label' })

    await waitFor(() => {
      expect(roomLabel.className).toMatch(/MuiInputLabel-shrink/)
      expect(typeLabel.className).toMatch(/MuiInputLabel-shrink/)
    })
  })

  it('links the whole card header to the logical device detail page', async () => {
    await renderApp({ path: '/app/logical-devices' })

    const link = await screen.findByRole('link', { name: 'Open Kitchen Light detail' })
    expect(link).toHaveAttribute('href', `/app/logical-devices/${testIds.logicalKitchenLight}`)
    expect(link.getAttribute('href')).not.toContain('/sources/')
  })

  it('puts a favourite star on every card and toggles it with the LOGICAL device id', async () => {
    const user = setupUser()
    const addSpy = vi.spyOn(apiClient.users, 'addMyFavourite')
    const removeSpy = vi.spyOn(apiClient.users, 'removeMyFavourite')

    await renderApp({ path: '/app/logical-devices' })

    expect(
      await screen.findByRole('button', { name: 'Add to favourites: Kitchen Light' }),
    ).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add to favourites: Hall Sensor' })).toBeInTheDocument()
    expect(
      screen.getByRole('button', { name: 'Add to favourites: Patio Outlet' }),
    ).toBeInTheDocument()

    const kitchenStar = screen.getByRole('button', { name: 'Add to favourites: Kitchen Light' })
    await waitFor(() => expect(kitchenStar).toBeEnabled())

    await user.click(kitchenStar)

    await waitFor(() => expect(addSpy).toHaveBeenCalledTimes(1))
    expect(addSpy).toHaveBeenCalledWith(testIds.logicalKitchenLight)

    const remove = await screen.findByRole('button', {
      name: 'Remove from favourites: Kitchen Light',
    })

    await waitFor(() => expect(remove).toBeEnabled())
    await user.click(remove)
    await waitFor(() => expect(removeSpy).toHaveBeenCalledTimes(1))
    expect(removeSpy).toHaveBeenCalledWith(testIds.logicalKitchenLight)
    expect(
      await screen.findByRole('button', { name: 'Add to favourites: Kitchen Light' }),
    ).toBeInTheDocument()
  })

  it('locks every card’s star while one card’s favourites write is unacknowledged', async () => {
    const user = setupUser()
    let acknowledge: (value: UserPreferencesResponse) => void = () => {}
    const acknowledged = new Promise<UserPreferencesResponse>((resolve) => {
      acknowledge = resolve
    })
    const updateSpy = vi
      .spyOn(apiClient.users, 'addMyFavourite')
      .mockImplementation((() => acknowledged) as never)

    await renderApp({ path: '/app/logical-devices' })

    const kitchenStar = await screen.findByRole('button', {
      name: 'Add to favourites: Kitchen Light',
    })
    await waitFor(() => expect(kitchenStar).toBeEnabled())
    await user.click(kitchenStar)
    await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))

    const hallStar = screen.getByRole('button', { name: 'Add to favourites: Hall Sensor' })
    expect(hallStar).toBeDisabled()

    fireEvent.click(hallStar)
    expect(updateSpy).toHaveBeenCalledTimes(1)

    acknowledge({ favoriteDeviceIds: [testIds.logicalKitchenLight], customProperties: {} })
    await waitFor(() => {
      expect(screen.getByRole('button', { name: /favourites: Hall Sensor$/ })).toBeEnabled()
    })
  })

  it('keeps every favorite button dead until the favourites baseline has loaded', async () => {
    let loadPreferences: (value: UserPreferencesResponse) => void = () => {}
    const preferencesLoaded = new Promise<UserPreferencesResponse>((resolve) => {
      loadPreferences = resolve
    })
    vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(
      (() => preferencesLoaded) as never,
    )
    const updateSpy = vi
      .spyOn(apiClient.users, 'addMyFavourite')
      .mockResolvedValue({ favoriteDeviceIds: [testIds.logicalKitchenLight], customProperties: {} })

    await renderApp({ path: '/app/logical-devices' })

    const kitchenStar = await screen.findByRole('button', { name: /: Kitchen Light$/ })
    expect(kitchenStar).toBeDisabled()

    fireEvent.click(kitchenStar)
    await flushPending()
    expect(updateSpy).not.toHaveBeenCalled()

    expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toBeUndefined()

    loadPreferences({ favoriteDeviceIds: [], customProperties: {} })
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Add to favourites: Kitchen Light' })).toBeEnabled()
    })
  })

  it('reports a failed favourites write and rolls the star back', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [],
      customProperties: {},
    })
    const updateSpy = vi
      .spyOn(apiClient.users, 'addMyFavourite')
      .mockRejectedValue(new ApiError('Forbidden', 403))

    const notifications: { level?: string; title?: string }[] = []
    const listener = (event: Event) => {
      notifications.push((event as CustomEvent<{ level?: string; title?: string }>).detail)
    }
    window.addEventListener('reeve:notification', listener)

    try {
      await renderApp({ path: '/app/logical-devices' })

      const kitchenStar = await screen.findByRole('button', {
        name: 'Add to favourites: Kitchen Light',
      })
      await waitFor(() => expect(kitchenStar).toBeEnabled())
      await user.click(kitchenStar)
      await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))

      await waitFor(() => expect(notifications.length).toBeGreaterThan(0))
      expect(notifications[0]?.level).toBe('error')
      expect(notifications[0]?.title).toBe('Command failed')

      await waitFor(() => {
        expect(
          screen.getByRole('button', { name: 'Add to favourites: Kitchen Light' }),
        ).toBeInTheDocument()
      })
    } finally {
      window.removeEventListener('reeve:notification', listener)
    }
  })

  it('leaves the Advanced favourites write enrolled in the global error net', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [],
      customProperties: {},
    })
    const updateSpy = vi.spyOn(apiClient.users, 'addMyFavourite').mockResolvedValue({
      favoriteDeviceIds: [testIds.logicalKitchenLight],
      customProperties: {},
    })

    await renderApp({ path: '/app/logical-devices' })

    const kitchenStar = await screen.findByRole('button', {
      name: 'Add to favourites: Kitchen Light',
    })
    await waitFor(() => expect(kitchenStar).toBeEnabled())
    await user.click(kitchenStar)
    await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))

    const starWrites = queryClient
      .getMutationCache()
      .getAll()
      .filter((mutation) => typeof mutation.state.variables === 'boolean')

    expect(starWrites).toHaveLength(1)
    expect(starWrites[0]?.options.onError).toBeUndefined()
    expect(starWrites[0]?.options.mutationKey).toEqual(FAVOURITES_MUTATION_KEY)
  })

  it('greys out every Advanced favourite button while a mode toggle is writing', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [],
      customProperties: {},
    })
    let acknowledge: (value: UserPreferencesResponse) => void = () => {}
    const acknowledged = new Promise<UserPreferencesResponse>((resolve) => {
      acknowledge = resolve
    })
    const updateSpy = vi
      .spyOn(apiClient.users, 'updateMyPreferences')
      .mockImplementation((() => acknowledged) as never)

    try {
      await renderApp({ path: '/app/logical-devices' })

      const kitchenStar = await screen.findByRole('button', {
        name: 'Add to favourites: Kitchen Light',
      })
      await waitFor(() => expect(kitchenStar).toBeEnabled())

      const advancedSegments = screen.getAllByRole('button', { name: 'Advanced view' })
      expect(advancedSegments[0]).toHaveAttribute('aria-pressed', 'false')
      await user.click(advancedSegments[0])

      await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))
      expect(updateSpy).toHaveBeenCalledWith(
        expect.objectContaining({
          customProperties: expect.objectContaining({ viewMode: 'advanced' }),
        }),
      )

      const lockedStar = screen.getByRole('button', { name: 'Add to favourites: Kitchen Light' })
      expect(lockedStar).toBeDisabled()

      fireEvent.click(lockedStar)
      await flushPending()
      expect(updateSpy).toHaveBeenCalledTimes(1)

      acknowledge({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })
      await waitFor(() => {
        expect(
          screen.getByRole('button', { name: 'Add to favourites: Kitchen Light' }),
        ).toBeEnabled()
      })
    } finally {
      resetViewModeStore()
    }
  })

  it('keeps the shared favourites lock to the disabled state alone, and no card grows a spinner', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [],
      customProperties: {},
    })
    let acknowledge: (value: UserPreferencesResponse) => void = () => {}
    const acknowledged = new Promise<UserPreferencesResponse>((resolve) => {
      acknowledge = resolve
    })
    const updateSpy = vi
      .spyOn(apiClient.users, 'addMyFavourite')
      .mockImplementation((() => acknowledged) as never)

    await renderApp({ path: '/app/logical-devices' })

    const kitchenStar = await screen.findByRole('button', {
      name: 'Add to favourites: Kitchen Light',
    })
    await waitFor(() => expect(kitchenStar).toBeEnabled())
    await user.click(kitchenStar)
    await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))

    const originating = await screen.findByRole('button', {
      name: 'Remove from favourites: Kitchen Light',
    })
    expect(within(originating).queryByRole('progressbar')).not.toBeInTheDocument()

    const hallStar = screen.getByRole('button', { name: 'Add to favourites: Hall Sensor' })
    expect(hallStar).toBeDisabled()
    expect(within(hallStar).queryByRole('progressbar')).not.toBeInTheDocument()
    expect(within(hallStar).getByTestId('StarBorderIcon')).toBeInTheDocument()

    acknowledge({ favoriteDeviceIds: [testIds.logicalKitchenLight], customProperties: {} })
    await waitFor(() => {
      expect(screen.getByRole('button', { name: /favourites: Hall Sensor$/ })).toBeEnabled()
    })
  })
})

describe('Logical devices page left open', () => {
  const leak = (silent: boolean) => (typed: TypedDeviceSummary): TypedDeviceSummary =>
    typed.id !== testIds.logicalHallSensor
      ? typed
      : {
          ...typed,
          availability: 'Online',
          silent,
          availabilityDescriptor: {
            deviceType: 'Sensor',
            capabilities: [{ key: 'sensor.leakDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Leak', isCritical: false }],
          },
          canonicalState: { 'sensor.leakDetected': { kind: CapabilityKind.Toggle, toggle: false } },
        }

  afterEach(() => vi.useRealTimers())

  it('stops calling a leak sensor dry once the list says it went silent', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'], shouldAdvanceTime: true })
    serveTypedDevicesOnLogicalIds(leak(false))
    await renderApp({ path: '/app/logical-devices' })
    expect(await screen.findByText('Dry')).toBeInTheDocument()

    serveTypedDevicesOnLogicalIds(leak(true))
    await act(() => vi.advanceTimersByTimeAsync(BASIC_AVAILABILITY_REFETCH_MS + 1_000))

    expect(await screen.findByText('Unknown')).toBeInTheDocument()
    expect(screen.queryByText('Dry')).not.toBeInTheDocument()
  })
})
