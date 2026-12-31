import { ThemeProvider, createTheme } from '@mui/material/styles'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react'
import { renderWithTheme } from '../../test/render'
import { reeveTokens } from '../../lib/designTokens'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../test/userEvent'
import { RouterProvider, createMemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from 'vitest'

import type { Room } from '../../contracts/generated/home'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CanonicalCapabilityStateValue,
  type CapabilityAvailability,
} from '../../contracts/capabilityAvailability'
import { apiClient } from '../../lib/api'
import { formatNumber } from '../../lib/formatNumber'
import { buildUser } from '../../test/fixtures'
import { HOME_LAYOUTS, layoutDevice } from '../../test/homeLayouts'
import { useAuthStore } from '../auth/authStore'
import { queryKeys } from '../../lib/queryKeys'
import { BASIC_AVAILABILITY_REFETCH_MS } from '../devices/typedDevicesQuery'
import { HomeView } from './HomeView'


const GREETING = /^Good (morning|afternoon|evening|night)$/

const SALON_ID = 'aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa'
const KUCHNIA_ID = 'bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb'

const LAMPA_KUCHNIA_ID = '11111111-1111-4111-8111-111111111111'
const LAMPA_SALON_ID = '22222222-2222-4222-8222-222222222222'
const CZUJNIK_ID = '33333333-3333-4333-8333-333333333333'
const INACCESSIBLE_FAVOURITE_ID = '44444444-4444-4444-8444-444444444444'

const ADD_FAVOURITE_LABEL = 'Add to favourites'
const REMOVE_FAVOURITE_LABEL = 'Remove from favourites'

const ROOMS: Room[] = [
  { id: SALON_ID, name: 'Salon', sortOrder: 1, icon: null, deviceCount: 1, utilityMeterCount: 0 },
  { id: KUCHNIA_ID, name: 'Kuchnia', sortOrder: 2, icon: null, deviceCount: 1, utilityMeterCount: 0 },
]

function toggleCap(key: string, label: string): CapabilityAvailability {
  return { key, kind: CapabilityKind.Toggle, controllable: true, label, isCritical: false }
}

function toggleState(value: boolean): CanonicalCapabilityStateValue {
  return { kind: CapabilityKind.Toggle, toggle: value }
}

const MINUTES_AGO = new Date(Date.now() - 3 * 60 * 1000).toISOString()

function buildDevice(
  id: string,
  friendlyName: string,
  roomId: string | null,
  roomName: string | null,
  isOn = true,
): TypedDeviceSummary {
  return {
    id,
    deviceType: 'Light',
    sourceId: `0x0000${id.slice(0, 4)}`,
    friendlyName,
    roomId,
    roomName,
    availability: 'Online',
    capturedAtUtc: MINUTES_AGO,
    lastSeenAtUtc: MINUTES_AGO,
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: {
      deviceId: id,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    availabilityDescriptor: { deviceType: 'Light', capabilities: [toggleCap('light.isOn', 'Power')] },
    canonicalState: { 'light.isOn': toggleState(isOn) },
  } as unknown as TypedDeviceSummary
}

function buildDevices(): TypedDeviceSummary[] {
  return [
    buildDevice(LAMPA_KUCHNIA_ID, 'Lampa w kuchni', KUCHNIA_ID, 'Kuchnia'),
    buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon'),
    buildDevice(CZUJNIK_ID, 'Czujnik w korytarzu', null, null),
  ]
}


let getTypedDevices: ReturnType<typeof vi.spyOn>
let getTypedDevice: ReturnType<typeof vi.spyOn>
let getTypedDevicesBulk: ReturnType<typeof vi.spyOn>
let listRooms: ReturnType<typeof vi.spyOn>
let getHome: ReturnType<typeof vi.spyOn>

function homeIn(timeZoneId: string) {
  return {
    id: 'cccccccc-3333-4333-8333-cccccccccccc',
    name: 'Home',
    latitude: 0,
    longitude: 0,
    radiusMeters: 100,
    timeZoneId,
    createdAtUtc: '2026-01-01T00:00:00Z',
  }
}

function createClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
}

function createDeferred<T>() {
  let resolve!: (value: T) => void
  const promise = new Promise<T>((res) => {
    resolve = res
  })
  return { promise, resolve }
}

const PREVIOUS_ROUTE = '/app/dashboard'
const START_ROUTE = '/app'

function renderHome(
  client: QueryClient = createClient(),
  startEntry: string | { pathname: string; state: unknown } = START_ROUTE,
) {
  const router = createMemoryRouter(
    [
      { path: PREVIOUS_ROUTE, element: <div data-testid="previous-route" /> },
      {
        path: START_ROUTE,
        children: [
          { index: true, element: <main><HomeView /></main> },
        ],
      },
    ],
    { initialEntries: [PREVIOUS_ROUTE, startEntry], initialIndex: 1 },
  )
  const result = renderWithTheme(
    <QueryClientProvider client={client}>
      <RouterProvider router={router} />
    </QueryClientProvider>,
  )
  return { ...result, client, router }
}

function sectionTitles(): string[] {
  return screen
    .getAllByRole('region')
    .map((region) => within(region).getByRole('heading', { level: 2 }).textContent ?? '')
}

beforeEach(() => {
  getTypedDevices = vi
    .spyOn(apiClient.devices, 'getTypedDevices')
    .mockResolvedValue(buildDevices() as never)
  getTypedDevice = vi.spyOn(apiClient.devices, 'getTypedDevice')
  getTypedDevicesBulk = vi.spyOn(apiClient.devices, 'getTypedDevicesBulk')
  listRooms = vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(ROOMS as never)
  getHome = vi.spyOn(apiClient.home, 'get').mockResolvedValue(homeIn('Etc/UTC') as never)
  vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
    favoriteDeviceIds: [],
    customProperties: {},
  })
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

afterEach(() => {
  cleanup()
})


describe('room-grouped Start home', () => {
  it('renders a Start landmark with one labelled section per room', async () => {
    renderHome()

    expect(await screen.findByRole('heading', { level: 1, name: GREETING })).toBeInTheDocument()
    await screen.findByRole('region', { name: 'Salon' })

    expect(screen.getByRole('region', { name: 'Kuchnia' })).toBeInTheDocument()
    expect(
      within(screen.getByRole('region', { name: 'Salon' })).getByText('Lampa w salonie'),
    ).toBeInTheDocument()
    expect(
      within(screen.getByRole('region', { name: 'Kuchnia' })).getByText('Lampa w kuchni'),
    ).toBeInTheDocument()
  })

  it('takes every device from the existing typed-device query and adds no second device source', async () => {
    const { client } = renderHome()

    await screen.findByRole('region', { name: 'Salon' })

    expect(getTypedDevices).toHaveBeenCalled()
    expect(client.getQueryData(queryKeys.typedDevices)).toHaveLength(3)
    expect(getTypedDevice).not.toHaveBeenCalled()
    expect(getTypedDevicesBulk).not.toHaveBeenCalled()
  })

  it('renders no tile for a device the user cannot view', async () => {
    const hidden = buildDevice(
      '55555555-5555-4555-8555-555555555555',
      'Serwerownia',
      SALON_ID,
      'Salon',
    )
    ;(hidden.effectiveAccess as { canView: boolean }).canView = false
    getTypedDevices.mockResolvedValue([...buildDevices(), hidden] as never)

    renderHome()

    await screen.findByRole('region', { name: 'Salon' })
    expect(screen.queryByText('Serwerownia')).not.toBeInTheDocument()
    expect(screen.getAllByTestId('basic-device-tile')).toHaveLength(3)
  })
})

describe('the greeting follows the household zone', () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-01-15T23:02:00Z'))
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('greets with the night band and the household date just after midnight', async () => {
    getHome.mockResolvedValue(homeIn('Europe/Warsaw') as never)
    renderHome()

    expect(await screen.findByRole('heading', { level: 1, name: 'Good night' })).toBeInTheDocument()
    expect(screen.getByText('Friday, January 16')).toBeInTheDocument()
  })

  it('reads the same instant as evening in a household zone that is still in the evening', async () => {
    getHome.mockResolvedValue(homeIn('America/New_York') as never)
    renderHome()

    expect(await screen.findByRole('heading', { level: 1, name: 'Good evening' })).toBeInTheDocument()
    expect(screen.getByText('Thursday, January 15')).toBeInTheDocument()
  })

  it('falls back to the browser zone while the household zone cannot be read', async () => {
    getHome.mockRejectedValue(new Error('forbidden'))
    renderHome()

    expect(await screen.findByRole('heading', { level: 1, name: GREETING })).toBeInTheDocument()
  })
})

describe('home summary and quick scenes', () => {
  it('summarises the lights that are on above the rooms', async () => {
    renderHome()

    const summary = await screen.findByRole('group', { name: 'Home summary' })
    expect(within(summary).getByText('3 lights on')).toBeInTheDocument()
  })

  it('activates a scene from its quick button and leaves a disabled scene out', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([
      { id: '11111111-1111-4111-8111-111111111111', name: 'Movie', isEnabled: true },
      { id: '22222222-2222-4222-8222-222222222222', name: 'Hidden', isEnabled: false },
    ] as never)
    const activate = vi
      .spyOn(apiClient.scenes, 'activate')
      .mockResolvedValue({ dispatchedActionCount: 1, skippedActions: [] })
    useAuthStore.setState({ user: buildUser(['devices.view', 'scenes.control']), status: 'authenticated' })

    renderHome()

    const scenes = await screen.findByRole('group', { name: 'Quick scenes' })
    expect(within(scenes).queryByRole('button', { name: 'Hidden' })).not.toBeInTheDocument()
    await userEvent.click(within(scenes).getByRole('button', { name: 'Movie' }))
    expect(activate).toHaveBeenCalledWith('11111111-1111-4111-8111-111111111111')
  })

  it('neither asks for scenes nor draws quick buttons for a user who may not run them', async () => {
    const list = vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([
      { id: '11111111-1111-4111-8111-111111111111', name: 'Movie', isEnabled: true },
    ] as never)
    useAuthStore.setState({ user: buildUser(['devices.view', 'devices.control']), status: 'authenticated' })

    renderHome()

    await screen.findByRole('group', { name: 'Home summary' })
    expect(screen.queryByRole('group', { name: 'Quick scenes' })).not.toBeInTheDocument()
    expect(list).not.toHaveBeenCalled()
  })
})

describe('drawing now with a whole-home main meter', () => {
  const MAINS_ID = '55555555-5555-4555-8555-555555555555'
  const TV_ID = '66666666-6666-4666-8666-666666666666'
  const COFFEE_ID = '77777777-7777-4777-8777-777777777777'

  function powered(id: string, name: string, watts: number): TypedDeviceSummary {
    return {
      ...buildDevice(id, name, SALON_ID, 'Salon'),
      deviceType: 'Outlet',
      availabilityDescriptor: {
        deviceType: 'Outlet',
        capabilities: [{ key: 'outlet.power.power', kind: CapabilityKind.Number, controllable: false, label: 'Power', isCritical: false }],
      },
      canonicalState: { 'outlet.power.power': { kind: CapabilityKind.Number, number: watts } },
    } as unknown as TypedDeviceSummary
  }

  beforeEach(() => {
    getTypedDevices.mockResolvedValue([
      powered(MAINS_ID, 'Mains Energy Meter', 1446),
      powered(TV_ID, 'TV Smart Plug', 96),
      powered(COFFEE_ID, 'Coffee Machine Plug', 3.2),
    ] as never)
  })

  async function drawingNow(): Promise<string> {
    const summary = await screen.findByRole('group', { name: 'Home summary' })
    const card = within(summary).getByText('Drawing now').closest('[data-testid="home-summary-card"]')
    return card?.textContent ?? ''
  }

  function answer(...counted: string[]) {
    return {
      mains: [],
      draw: {
        basis: 'MainMeters' as const,
        readings: counted.map((deviceId) => ({ deviceId, deviceName: deviceId, property: 'outlet.power.power' })),
        silentMains: [],
        loneMeters: [],
      },
    }
  }

  it('adds up what the server says, for a user who cannot read the meters', async () => {
    const mainDevices = vi.spyOn(apiClient.utility.meters, 'mainDevices').mockResolvedValue(answer(MAINS_ID))
    const meters = vi.spyOn(apiClient.utility.meters, 'list')
    useAuthStore.setState({ user: buildUser(['devices.view']), status: 'authenticated' })

    renderHome()

    await waitFor(async () => expect(await drawingNow()).toContain(formatNumber(1446, 'watt')))
    expect(mainDevices).toHaveBeenCalled()
    expect(meters).not.toHaveBeenCalled()
  })

  it('adds up every reading the server lists', async () => {
    vi.spyOn(apiClient.utility.meters, 'mainDevices').mockResolvedValue(answer(MAINS_ID, TV_ID, COFFEE_ID))
    useAuthStore.setState({ user: buildUser(['devices.view']), status: 'authenticated' })

    renderHome()

    await waitFor(async () => expect(await drawingNow()).toContain(formatNumber(1545.2, 'watt')))
  })

  it.each(HOME_LAYOUTS)('says what the draw of $name is', async (layout) => {
    getTypedDevices.mockResolvedValue(
      layout.present.map((letter) => powered(layoutDevice(letter).id, layoutDevice(letter).name, layoutDevice(letter).amount)) as never,
    )
    vi.spyOn(apiClient.utility.meters, 'mainDevices').mockResolvedValue({
      mains: [],
      draw: {
        basis: layout.basis,
        readings: layout.counted.map((device) => ({ ...device, property: 'outlet.power.power' })),
        silentMains: [...layout.silent],
        loneMeters: [...layout.lone],
      },
    })
    useAuthStore.setState({ user: buildUser(['devices.view']), status: 'authenticated' })

    renderHome()

    const summary = await screen.findByRole('group', { name: 'Home summary' })
    await waitFor(() => expect(within(summary).getByText(layout.drawingNow)).toBeInTheDocument())
    const card = within(summary).getByText(layout.drawingNow).closest('[data-testid="home-summary-card"]')
    expect(card?.textContent).toContain(formatNumber(layout.total, 'watt'))
  })
})

describe('favourites section', () => {
  it('renders the seeded favourites in a leading Favourites section', async () => {
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [LAMPA_SALON_ID],
      customProperties: {},
    })

    renderHome()

    const favourites = await screen.findByRole('region', { name: 'Favourites' })
    expect(within(favourites).getByText('Lampa w salonie')).toBeInTheDocument()
    expect(sectionTitles()[0]).toBe('Favourites')
  })

  it('produces no tile for a favourite with no accessible device', async () => {
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [INACCESSIBLE_FAVOURITE_ID, LAMPA_SALON_ID],
      customProperties: {},
    })

    renderHome()

    const favourites = await screen.findByRole('region', { name: 'Favourites' })
    expect(within(favourites).getAllByTestId('basic-device-tile')).toHaveLength(1)
    expect(within(favourites).getByText('Lampa w salonie')).toBeInTheDocument()
  })

  it('renders no Favourites section when the user has no favourites', async () => {
    renderHome()

    await screen.findByRole('region', { name: 'Salon' })
    expect(screen.queryByRole('region', { name: 'Favourites' })).not.toBeInTheDocument()
    expect(sectionTitles()).toEqual(['Salon', 'Kuchnia', 'Other'])
  })
})

describe('grouping', () => {
  it('orders favourites, then rooms in the existing room order, then Other', async () => {
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [LAMPA_SALON_ID],
      customProperties: {},
    })

    renderHome()

    await screen.findByRole('region', { name: 'Favourites' })
    expect(sectionTitles()).toEqual(['Favourites', 'Salon', 'Kuchnia', 'Other'])
  })

  it('puts a device with no room in the trailing Other section', async () => {
    renderHome()

    const other = await screen.findByRole('region', { name: 'Other' })
    expect(within(other).getByText('Czujnik w korytarzu')).toBeInTheDocument()
    expect(sectionTitles().at(-1)).toBe('Other')
    expect(
      within(screen.getByRole('region', { name: 'Salon' })).queryByText('Czujnik w korytarzu'),
    ).not.toBeInTheDocument()
  })

  it('renders no Other section when every device has a room', async () => {
    getTypedDevices.mockResolvedValue(
      buildDevices().filter((device) => device.roomId !== null) as never,
    )

    renderHome()

    await screen.findByRole('region', { name: 'Salon' })
    expect(screen.queryByRole('region', { name: 'Other' })).not.toBeInTheDocument()
  })

  it('still groups by room when the room ordering cannot be read', async () => {
    listRooms.mockRejectedValue(new Error('Forbidden') as never)

    renderHome()

    await screen.findByRole('region', { name: 'Kuchnia' })
    expect(sectionTitles()).toEqual(['Kuchnia', 'Salon', 'Other'])
    expect(screen.getAllByTestId('basic-device-tile')).toHaveLength(3)
  })
})

describe('shared device state', () => {
  it('renders a favourited in-room device in both sections, bound to one shared summary', async () => {
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [LAMPA_SALON_ID],
      customProperties: {},
    })
    getTypedDevices.mockResolvedValue([
      buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon', false),
    ] as never)

    const { client } = renderHome()

    const favourites = await screen.findByRole('region', { name: 'Favourites' })
    const salon = screen.getByRole('region', { name: 'Salon' })

    expect(within(favourites).getByText('Lampa w salonie')).toBeInTheDocument()
    expect(within(salon).getByText('Lampa w salonie')).toBeInTheDocument()
    expect(screen.getAllByTestId('basic-device-tile')).toHaveLength(2)
    for (const state of screen.getAllByTestId('basic-device-state')) {
      expect(state).toHaveTextContent('Off')
    }

    getTypedDevices.mockResolvedValue([
      buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon', true),
    ] as never)
    await act(async () => {
      await client.refetchQueries({ queryKey: queryKeys.typedDevices })
    })

    await waitFor(() => {
      const states = screen.getAllByTestId('basic-device-state')
      expect(states).toHaveLength(2)
      for (const state of states) {
        expect(state).toHaveTextContent('On')
      }
    })
    for (const quickAction of screen.getAllByRole('switch')) {
      expect(quickAction).toBeChecked()
    }
  })

  it('moves BOTH tiles the moment ONE of them is commanded, before the confirmation lands', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [LAMPA_SALON_ID],
      customProperties: {},
    })
    const off = buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon', false)
    let fetches = 0
    getTypedDevices.mockImplementation((() => {
      fetches += 1
      return Promise.resolve([off])
    }) as never)
    const confirmation = createDeferred<TypedDeviceSummary>()
    getTypedDevice.mockReturnValue(confirmation.promise as never)

    renderHome()

    const favourites = await screen.findByRole('region', { name: 'Favourites' })
    await waitFor(() => {
      expect(screen.getAllByRole('switch')).toHaveLength(2)
    })
    for (const quickAction of screen.getAllByRole('switch')) {
      expect(quickAction).not.toBeChecked()
    }
    expect(fetches).toBe(1)

    await user.click(within(favourites).getByRole('switch'))

    await waitFor(() => {
      expect(getTypedDevice).toHaveBeenCalledTimes(1)
    })
    expect(getTypedDevice.mock.calls[0]?.[0]).toBe(LAMPA_SALON_ID)
    expect(fetches).toBe(1)

    await waitFor(() => {
      const quickActions = screen.getAllByRole('switch')
      expect(quickActions).toHaveLength(2)
      for (const quickAction of quickActions) {
        expect(quickAction).toBeChecked()
      }
    })
    for (const state of screen.getAllByTestId('basic-device-state')) {
      expect(state).toHaveTextContent('On')
    }

    await act(async () => {
      confirmation.resolve(buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon', true))
      await confirmation.promise
    })
    await waitFor(() => {
      for (const state of screen.getAllByTestId('basic-device-state')) {
        expect(state).toHaveTextContent('On')
      }
    })
    for (const quickAction of screen.getAllByRole('switch')) {
      expect(quickAction).toBeChecked()
    }
    expect(fetches).toBe(1)
  })
})

describe('shared favourites write lock', () => {
  it('keeps the surviving duplicate star locked while the first favourites write is unacknowledged', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [LAMPA_SALON_ID],
      customProperties: {},
    })
    getTypedDevices.mockResolvedValue([
      buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon'),
    ] as never)
    const acknowledged = createDeferred<{ favoriteDeviceIds: string[]; customProperties: object }>()
    const write = vi
      .spyOn(apiClient.users, 'updateMyPreferences')
      .mockImplementation((() => acknowledged.promise) as never)

    renderHome()

    const favourites = await screen.findByRole('region', { name: 'Favourites' })
    const favouritesStar = within(favourites).getByRole('button', {
      name: `${REMOVE_FAVOURITE_LABEL}: Lampa w salonie`,
    })
    await waitFor(() => expect(favouritesStar).toBeEnabled())
    expect(
      screen.getAllByRole('button', { name: `${REMOVE_FAVOURITE_LABEL}: Lampa w salonie` }),
    ).toHaveLength(2)

    await user.click(favouritesStar)
    await waitFor(() => expect(write).toHaveBeenCalledTimes(1))

    await waitFor(() =>
      expect(screen.queryByRole('region', { name: 'Favourites' })).not.toBeInTheDocument(),
    )
    const salonStar = within(screen.getByRole('region', { name: 'Salon' })).getByRole('button', {
      name: `${ADD_FAVOURITE_LABEL}: Lampa w salonie`,
    })
    expect(salonStar).toBeDisabled()

    fireEvent.click(salonStar)
    expect(write).toHaveBeenCalledTimes(1)
    expect(write).toHaveBeenCalledWith({ favoriteDeviceIds: [] })

    await act(async () => {
      acknowledged.resolve({ favoriteDeviceIds: [], customProperties: {} })
      await acknowledged.promise
    })
    await waitFor(() => {
      for (const star of screen.getAllByRole('button', { name: /favourites: Lampa w salonie$/ })) {
        expect(star).toBeEnabled()
      }
    })
  })
})

describe('failed favourites read', () => {
  it('shows a retryable failure instead of a silent, favourite-less Start', async () => {
    const user = setupUser()
    const read = vi
      .spyOn(apiClient.users, 'getMyPreferences')
      .mockRejectedValue(new Error('preferences read failed'))

    renderHome()

    await screen.findByRole('region', { name: 'Salon' })
    expect(await screen.findByText('Favourites could not be loaded.')).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Favourites' })).not.toBeInTheDocument()

    expect(
      screen.queryByRole('button', { name: `${ADD_FAVOURITE_LABEL}: Lampa w salonie` }),
    ).not.toBeInTheDocument()
    expect(
      screen.getByRole('button', { name: 'Favourites unavailable: Lampa w salonie' }),
    ).toBeDisabled()

    read.mockResolvedValue({ favoriteDeviceIds: [LAMPA_SALON_ID], customProperties: {} } as never)
    await user.click(screen.getByRole('button', { name: 'Try again' }))

    const favourites = await screen.findByRole('region', { name: 'Favourites' })
    expect(within(favourites).getByText('Lampa w salonie')).toBeInTheDocument()
    expect(screen.queryByText('Favourites could not be loaded.')).not.toBeInTheDocument()
    await waitFor(() => {
      for (const star of screen.getAllByRole('button', {
        name: `${REMOVE_FAVOURITE_LABEL}: Lampa w salonie`,
      })) {
        expect(star).toBeEnabled()
      }
    })
  })
})

describe('opening the Basic drawer', () => {
  it('opens BasicDeviceDrawer for the tapped device instead of the Advanced device page', async () => {
    const user = setupUser()
    getTypedDevices.mockResolvedValue([
      buildDevice(CZUJNIK_ID, 'Czujnik w korytarzu', null, null),
    ] as never)

    renderHome()

    await screen.findByRole('region', { name: 'Other' })
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Czujnik w korytarzu' }))

    const drawer = await screen.findByRole('dialog', { name: 'Czujnik w korytarzu' })
    expect(within(drawer).getByRole('button', { name: 'Close' })).toBeInTheDocument()
    expect(document.querySelector(`a[href*="/app/devices/${CZUJNIK_ID}"]`)).toBeNull()
  })

  it('clears the selection when the open device leaves the list, and keeps it closed when the device returns', async () => {
    const user = setupUser()
    getTypedDevices.mockResolvedValue([
      buildDevice(CZUJNIK_ID, 'Czujnik w korytarzu', null, null),
    ] as never)

    const { client } = renderHome()

    await screen.findByRole('region', { name: 'Other' })
    await user.click(screen.getByRole('button', { name: 'Czujnik w korytarzu' }))
    await screen.findByRole('dialog', { name: 'Czujnik w korytarzu' })

    getTypedDevices.mockResolvedValue([] as never)
    await act(async () => {
      await client.refetchQueries({ queryKey: queryKeys.typedDevices })
    })
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })

    getTypedDevices.mockResolvedValue([
      buildDevice(CZUJNIK_ID, 'Czujnik w korytarzu', null, null),
    ] as never)
    await act(async () => {
      await client.refetchQueries({ queryKey: queryKeys.typedDevices })
    })

    await screen.findByRole('region', { name: 'Other' })
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Czujnik w korytarzu' }))
    expect(await screen.findByRole('dialog', { name: 'Czujnik w korytarzu' })).toBeInTheDocument()
  })

  it('clears the selection when the open device merely loses canView, and keeps it closed when access returns', async () => {
    const user = setupUser()
    const visible = () => buildDevice(CZUJNIK_ID, 'Czujnik w korytarzu', null, null)
    const revoked = () => {
      const device = visible()
      ;(device.effectiveAccess as { canView: boolean }).canView = false
      return device
    }
    getTypedDevices.mockResolvedValue([visible()] as never)

    const { client } = renderHome()

    await screen.findByRole('region', { name: 'Other' })
    await user.click(screen.getByRole('button', { name: 'Czujnik w korytarzu' }))
    await screen.findByRole('dialog', { name: 'Czujnik w korytarzu' })

    getTypedDevices.mockResolvedValue([revoked()] as never)
    await act(async () => {
      await client.refetchQueries({ queryKey: queryKeys.typedDevices })
    })
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })

    getTypedDevices.mockResolvedValue([visible()] as never)
    await act(async () => {
      await client.refetchQueries({ queryKey: queryKeys.typedDevices })
    })

    await screen.findByRole('region', { name: 'Other' })
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('closes the drawer again without leaving the Start home', async () => {
    const user = setupUser()
    getTypedDevices.mockResolvedValue([
      buildDevice(CZUJNIK_ID, 'Czujnik w korytarzu', null, null),
    ] as never)

    renderHome()

    await screen.findByRole('region', { name: 'Other' })
    await user.click(screen.getByRole('button', { name: 'Czujnik w korytarzu' }))
    const drawer = await screen.findByRole('dialog', { name: 'Czujnik w korytarzu' })

    await user.click(within(drawer).getByRole('button', { name: 'Close' }))

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(screen.getByRole('region', { name: 'Other' })).toBeInTheDocument()
  })
})

const BIG_ROOM_COUNT = 12
const BIG_DEVICES_PER_ROOM = 25
const BIG_DEVICE_COUNT = BIG_ROOM_COUNT * BIG_DEVICES_PER_ROOM
const MOUNTED_TILE_CEILING = 100

function bigRoomName(roomIndex: number): string {
  return `Pokój ${String(roomIndex + 1)}`
}

function buildBigHousehold(): { rooms: Room[]; devices: TypedDeviceSummary[] } {
  const rooms: Room[] = []
  const devices: TypedDeviceSummary[] = []

  for (let roomIndex = 0; roomIndex < BIG_ROOM_COUNT; roomIndex += 1) {
    const roomId = `cccccccc-${String(roomIndex).padStart(4, '0')}-4111-8111-cccccccccccc`
    rooms.push({
      id: roomId,
      name: bigRoomName(roomIndex),
      sortOrder: roomIndex + 1,
      icon: null,
      deviceCount: BIG_DEVICES_PER_ROOM,
      utilityMeterCount: 0,
    })

    for (let deviceIndex = 0; deviceIndex < BIG_DEVICES_PER_ROOM; deviceIndex += 1) {
      devices.push(
        buildDevice(
          `dddddddd-${String(roomIndex).padStart(4, '0')}-4111-8111-${String(deviceIndex).padStart(12, '0')}`,
          `Urządzenie ${String(roomIndex + 1)}-${String(deviceIndex + 1)}`,
          roomId,
          bigRoomName(roomIndex),
        ),
      )
    }
  }

  return { rooms, devices }
}

describe('mounted-tile bound', () => {
  function seedBigHousehold(): void {
    const { rooms, devices } = buildBigHousehold()
    getTypedDevices.mockResolvedValue(devices as never)
    listRooms.mockResolvedValue(rooms as never)
  }

  it('lists every room but mounts far fewer tiles than the household holds', async () => {
    seedBigHousehold()

    renderHome()

    await screen.findByRole('region', { name: bigRoomName(0) })

    expect(sectionTitles()).toEqual(
      Array.from({ length: BIG_ROOM_COUNT }, (_, index) => bigRoomName(index)),
    )

    const tiles = screen.getAllByTestId('basic-device-tile')
    expect(tiles.length).toBeGreaterThan(0)
    expect(tiles.length).toBeLessThanOrEqual(MOUNTED_TILE_CEILING)
    expect(tiles.length).toBeLessThan(BIG_DEVICE_COUNT)
    expect(
      within(screen.getByRole('region', { name: bigRoomName(0) })).getAllByTestId(
        'basic-device-tile',
      ),
    ).toHaveLength(BIG_DEVICES_PER_ROOM)
  })

  it('offers a reveal control on every section it did not mount in full', async () => {
    seedBigHousehold()

    renderHome()

    await screen.findByRole('region', { name: bigRoomName(0) })

    let deferredSections = 0
    for (let roomIndex = 0; roomIndex < BIG_ROOM_COUNT; roomIndex += 1) {
      const section = screen.getByRole('region', { name: bigRoomName(roomIndex) })
      const mounted = within(section).queryAllByTestId('basic-device-tile').length
      const reveal = within(section).queryByRole('button', { name: /^Show all/ })

      if (mounted < BIG_DEVICES_PER_ROOM) {
        expect(reveal).toBeInTheDocument()
        expect(reveal).toHaveAccessibleName(`Show all (${String(BIG_DEVICES_PER_ROOM)})`)
        deferredSections += 1
      } else {
        expect(reveal).not.toBeInTheDocument()
      }
    }

    expect(deferredSections).toBeGreaterThan(0)
  })

  it('mounts a deferred room on demand and opens the drawer for a device inside it', async () => {
    const user = setupUser()
    seedBigHousehold()

    renderHome()

    await screen.findByRole('region', { name: bigRoomName(0) })
    const lastRoom = screen.getByRole('region', { name: bigRoomName(BIG_ROOM_COUNT - 1) })
    expect(within(lastRoom).queryAllByTestId('basic-device-tile')).toHaveLength(0)

    await user.click(within(lastRoom).getByRole('button', { name: /^Show all/ }))

    await waitFor(() => {
      expect(within(lastRoom).getAllByTestId('basic-device-tile')).toHaveLength(
        BIG_DEVICES_PER_ROOM,
      )
    })

    const deviceName = `Urządzenie ${String(BIG_ROOM_COUNT)}-1`
    await user.click(within(lastRoom).getByRole('button', { name: deviceName }))
    expect(await screen.findByRole('dialog', { name: deviceName })).toBeInTheDocument()
  })

  it('adds no reveal control to a household that fits the bound', async () => {
    renderHome()

    await screen.findByRole('region', { name: 'Salon' })
    expect(screen.getAllByTestId('basic-device-tile')).toHaveLength(3)
    expect(screen.queryByRole('button', { name: /^Show all/ })).not.toBeInTheDocument()
  })
})

describe('drawer dismissal + history contract', () => {
  const DEVICE_NAME = 'Czujnik w korytarzu'

  async function openDrawer() {
    const user = setupUser()
    getTypedDevices.mockResolvedValue([buildDevice(CZUJNIK_ID, DEVICE_NAME, null, null)] as never)
    const rendered = renderHome()
    await screen.findByRole('region', { name: 'Other' })
    await user.click(screen.getByRole('button', { name: DEVICE_NAME }))
    await screen.findByRole('dialog', { name: DEVICE_NAME })
    return { user, ...rendered }
  }

  async function expectClosed() {
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
  }

  it('pushes a history entry without moving the route off Start', async () => {
    const { router } = await openDrawer()

    expect(router.state.location.pathname).toBe(START_ROUTE)
    expect(router.state.location.search).toBe('')
    expect(router.state.location.hash).toBe('')
    expect(document.querySelector(`a[href*="/app/devices/${CZUJNIK_ID}"]`)).toBeNull()
  })

  it('is dismissed by the browser Back button, staying on Start', async () => {
    const { router } = await openDrawer()

    await act(async () => {
      await router.navigate(-1)
    })

    await expectClosed()
    expect(router.state.location.pathname).toBe(START_ROUTE)
  })

  it.each([
    ['the explicit close control', async (user: ReturnType<typeof setupUser>) => {
      await user.click(screen.getByRole('button', { name: 'Close' }))
    }],
    ['Esc', async (user: ReturnType<typeof setupUser>) => {
      await user.keyboard('{Escape}')
    }],
    ['a backdrop click', async () => {
      const backdrop = document.querySelector('.MuiBackdrop-root')
      expect(backdrop, 'the drawer rendered no backdrop to dismiss').not.toBeNull()
      fireEvent.click(backdrop as Element)
    }],
  ])('is dismissed by %s, and CANNOT move the route', async (_label, dismiss) => {
    const { user, router } = await openDrawer()

    await dismiss(user)
    await expectClosed()
    expect(router.state.location.pathname).toBe(START_ROUTE)

    await act(async () => {
      await router.navigate(-1)
    })
    expect(router.state.location.pathname).toBe(START_ROUTE)
  })

  it('re-opening does not stack another dead entry', async () => {
    const { user, router } = await openDrawer()

    for (let cycle = 0; cycle < 2; cycle += 1) {
      await user.click(screen.getByRole('button', { name: 'Close' }))
      await expectClosed()
      await user.click(screen.getByRole('button', { name: DEVICE_NAME }))
      await screen.findByRole('dialog', { name: DEVICE_NAME })
    }
    await user.click(screen.getByRole('button', { name: 'Close' }))
    await expectClosed()

    await act(async () => {
      await router.navigate(-1)
    })
    expect(router.state.location.pathname).toBe(START_ROUTE)
    await act(async () => {
      await router.navigate(-1)
    })
    expect(router.state.location.pathname).toBe(PREVIOUS_ROUTE)
  })

  type TestRouter = ReturnType<typeof renderHome>['router']
  interface PatchableRouter {
    navigate: (to: unknown, options?: unknown) => Promise<void>
  }

  function deferHistoryPops(router: TestRouter) {
    const patchable = router as unknown as PatchableRouter
    const real = patchable.navigate.bind(patchable)
    const deferred: number[] = []

    patchable.navigate = async (to: unknown, options?: unknown) => {
      if (typeof to === 'number') {
        deferred.push(to)
        return
      }
      await real(to, options)
    }

    return {
      get popCount() {
        return deferred.length
      },
      async land() {
        patchable.navigate = real
        for (const delta of deferred) {
          await act(async () => {
            await real(delta)
          })
        }
      },
    }
  }

  it.each([
    ['a doubled backdrop click', async () => {
      const backdrop = document.querySelector('.MuiBackdrop-root')
      expect(backdrop, 'the drawer rendered no backdrop to dismiss').not.toBeNull()
      fireEvent.click(backdrop as Element)
      expect(screen.getByRole('dialog')).toBeInTheDocument()
      fireEvent.click(backdrop as Element)
    }],
    ['a held Escape key', async (user: ReturnType<typeof setupUser>) => {
      await user.keyboard('{Escape}')
      expect(screen.getByRole('dialog')).toBeInTheDocument()
      await user.keyboard('{Escape}')
    }],
    ['a double-clicked close control', async (user: ReturnType<typeof setupUser>) => {
      await user.click(screen.getByRole('button', { name: 'Close' }))
      expect(screen.getByRole('dialog')).toBeInTheDocument()
      const second = screen.queryByRole('button', { name: 'Close' })
      if (second) await user.click(second)
    }],
  ])('issues NO pop at all for %s, leaving the resident on Start', async (_label, dismiss) => {
    const { user, router } = await openDrawer()
    const history = deferHistoryPops(router)

    await dismiss(user)

    expect(history.popCount).toBe(0)

    await history.land()
    await expectClosed()
    expect(router.state.location.pathname).toBe(START_ROUTE)

    await act(async () => {
      await router.navigate(-1)
    })
    expect(router.state.location.pathname).toBe(START_ROUTE)
  })

  it('ignores a click on the fading backdrop after the drawer has closed', async () => {
    const { router } = await openDrawer()

    const backdrop = document.querySelector('.MuiBackdrop-root')
    expect(backdrop, 'the drawer rendered no backdrop to dismiss').not.toBeNull()
    fireEvent.click(backdrop as Element)

    expect(router.state.location.pathname).toBe(START_ROUTE)
    expect(
      document.querySelector('.MuiBackdrop-root'),
      'MUI unmounted the backdrop synchronously, so the exit-transition window this row exists for is gone',
    ).not.toBeNull()

    fireEvent.click(document.querySelector('.MuiBackdrop-root') as Element)

    expect(router.state.location.pathname).toBe(START_ROUTE)
    await act(async () => {
      await router.navigate(-1)
    })
    expect(router.state.location.pathname).toBe(START_ROUTE)
  })

  it('does NOT pop an entry it never pushed — a restored drawer clears in place', async () => {
    const user = setupUser()
    getTypedDevices.mockResolvedValue([buildDevice(CZUJNIK_ID, DEVICE_NAME, null, null)] as never)
    const { router } = renderHome(createClient(), {
      pathname: START_ROUTE,
      state: { basicDrawerDeviceId: CZUJNIK_ID },
    })

    await screen.findByRole('dialog', { name: DEVICE_NAME })
    expect(router.state.location.pathname).toBe(START_ROUTE)

    await user.click(screen.getByRole('button', { name: 'Close' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(router.state.location.pathname).toBe(START_ROUTE)
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    await act(async () => {
      await router.navigate(-1)
    })
    expect(router.state.location.pathname).toBe(PREVIOUS_ROUTE)
  })

  const shield = () => screen.queryByTestId('basic-drawer-dismiss-shield')

  async function openDrawerOnFakeClock() {
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'], shouldAdvanceTime: true })
    onTestFinished(() => { vi.useRealTimers() })
    return openDrawer()
  }

  it('shields the screen after a dismissal', async () => {
    const { user } = await openDrawer()
    expect(shield()).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Close' }))

    const el = await screen.findByTestId('basic-drawer-dismiss-shield')
    expect(el).toHaveAttribute('aria-hidden')
  })

  it('retires when the pointer MOVES away from the dismissing click', async () => {
    const { user } = await openDrawerOnFakeClock()
    await user.click(screen.getByRole('button', { name: 'Close' }))
    await screen.findByTestId('basic-drawer-dismiss-shield')

    fireEvent.pointerMove(window, { clientX: 400, clientY: 400 })
    expect(shield()).toBeInTheDocument()

    await act(() => vi.advanceTimersByTimeAsync(350))
    fireEvent.pointerMove(window, { clientX: 400, clientY: 400 })
    await waitFor(() => expect(shield()).not.toBeInTheDocument())
  })

  it('ignores jitter — a few pixels is not a new intent', async () => {
    const { user } = await openDrawerOnFakeClock()
    await user.click(screen.getByRole('button', { name: 'Close' }))
    await screen.findByTestId('basic-drawer-dismiss-shield')

    await act(() => vi.advanceTimersByTimeAsync(350))
    fireEvent.pointerMove(window, { clientX: 5, clientY: 5 })
    expect(shield()).toBeInTheDocument()
  })

  it('retires on its own even when the pointer never moves', async () => {
    const { user } = await openDrawer()
    await user.click(screen.getByRole('button', { name: 'Close' }))
    await screen.findByTestId('basic-drawer-dismiss-shield')

    await waitFor(() => expect(shield()).not.toBeInTheDocument(), { timeout: 4000 })
  })
})

describe('Start hides non-resident devices', () => {
  const COORDINATOR_ID = '99999999-9999-4999-8999-999999999999'
  const PHONE_ID = '88888888-8888-4888-8888-888888888888'
  const ROUTER_ID = '77777777-7777-4777-8777-777777777777'
  const MYSTERY_ID = '66666666-6666-4666-8666-666666666666'

  function asType(device: TypedDeviceSummary, deviceType: string): TypedDeviceSummary {
    return { ...device, deviceType } as TypedDeviceSummary
  }

  it('drops the coordinator and the phone while keeping the room devices', async () => {
    getTypedDevices.mockResolvedValue([
      buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon'),
      asType(buildDevice(COORDINATOR_ID, 'Coordinator', SALON_ID, 'Salon'), 'Coordinator'),
      asType(buildDevice(PHONE_ID, 'Telefon Felix Pixel 8', null, null), 'Phone'),
    ] as never)

    renderHome()

    expect(await screen.findByRole('button', { name: 'Lampa w salonie' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Coordinator' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Telefon Felix Pixel 8' })).not.toBeInTheDocument()
  })

  it('drops an Unknown device from its room and from Other, and renders no Other section for it', async () => {
    getTypedDevices.mockResolvedValue([
      buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon'),
      asType(buildDevice(ROUTER_ID, 'Router Zigbee w salonie', SALON_ID, 'Salon'), 'Unknown'),
      asType(buildDevice(MYSTERY_ID, 'Tajemnicze urządzenie', null, null), 'AcmeSuperSensor'),
    ] as never)

    renderHome()

    expect(await screen.findByRole('button', { name: 'Lampa w salonie' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Router Zigbee w salonie' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Tajemnicze urządzenie' })).not.toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Other' })).not.toBeInTheDocument()
  })

  function withVisibility(device: TypedDeviceSummary, visibility: 'shown' | 'hidden'): TypedDeviceSummary {
    return { ...device, basicTilePreferences: { quickAction: 'auto', stateLine: 'auto', visibility } } as TypedDeviceSummary
  }

  it('keeps a hidden device off Start, and brings back an unknown one the household chose to show', async () => {
    getTypedDevices.mockResolvedValue([
      buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon'),
      withVisibility(buildDevice(LAMPA_KUCHNIA_ID, 'Lampa w kuchni', KUCHNIA_ID, 'Kuchnia'), 'hidden'),
      withVisibility(asType(buildDevice(ROUTER_ID, 'Router Zigbee w salonie', SALON_ID, 'Salon'), 'Unknown'), 'shown'),
    ] as never)

    renderHome()

    expect(await screen.findByRole('button', { name: 'Lampa w salonie' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Router Zigbee w salonie' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Lampa w kuchni' })).not.toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Kuchnia' })).not.toBeInTheDocument()
  })

  it('drops a FAVOURITED phone from the favourites section too', async () => {
    getTypedDevices.mockResolvedValue([
      buildDevice(LAMPA_SALON_ID, 'Lampa w salonie', SALON_ID, 'Salon'),
      asType(buildDevice(PHONE_ID, 'Telefon Felix Pixel 8', null, null), 'Phone'),
    ] as never)
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [PHONE_ID],
      customProperties: {},
    } as never)

    renderHome()

    await screen.findByRole('button', { name: 'Lampa w salonie' })
    expect(screen.queryByRole('button', { name: 'Telefon Felix Pixel 8' })).not.toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Favourites' })).not.toBeInTheDocument()
  })
})

describe('dark-theme parity', () => {
  it('renders the same Start structure under the dark theme as under the light one', async () => {
    const dark = createTheme({ palette: { mode: 'dark' }, reeve: reeveTokens })
    renderWithTheme(
      <ThemeProvider theme={dark}>
        <QueryClientProvider client={createClient()}>
          <RouterProvider
            router={createMemoryRouter(
              [
                {
                  path: START_ROUTE,
                  children: [{ index: true, element: <main><HomeView /></main> }],
                },
              ],
              { initialEntries: [START_ROUTE] },
            )}
          />
        </QueryClientProvider>
      </ThemeProvider>,
    )

    await screen.findByRole('region', { name: 'Salon' })
    expect(sectionTitles()).toEqual(['Salon', 'Kuchnia', 'Other'])
    expect(screen.getAllByTestId('basic-device-tile')).toHaveLength(3)
    expect(screen.getByRole('heading', { level: 1, name: GREETING })).toBeInTheDocument()
    expect(
      screen.getByRole('button', { name: `${ADD_FAVOURITE_LABEL}: Lampa w salonie` }),
    ).toBeInTheDocument()
  })

  it('resolves the tokens these surfaces use differently per theme mode, so parity is not vacuous', () => {
    const light = createTheme({ palette: { mode: 'light' } })
    const dark = createTheme({ palette: { mode: 'dark' } })

    for (const token of ['primary', 'secondary', 'disabled'] as const) {
      expect(
        dark.palette.text[token],
        `text.${token} is identical in both themes — the tokens these surfaces name are not mode-aware`,
      ).not.toBe(light.palette.text[token])
    }
  })
})

describe('Start empty state', () => {
  it('renders a heading, copy and a decorative icon when the household has no devices', async () => {
    getTypedDevices.mockResolvedValue([] as never)

    renderHome()

    const empty = await screen.findByTestId('basic-start-empty')

    expect(within(empty).getByRole('heading', { level: 2, name: 'No devices yet' })).toBeInTheDocument()
    expect(within(empty).getByText('You do not have any devices yet.')).toBeInTheDocument()

    const icon = empty.querySelector('svg')
    expect(icon, 'the empty state renders no icon').not.toBeNull()
    expect(icon).toHaveAttribute('aria-hidden', 'true')

    expect(screen.getByRole('heading', { level: 1, name: GREETING })).toBeInTheDocument()
    expect(screen.queryAllByRole('region')).toHaveLength(0)
    expect(screen.queryAllByTestId('basic-device-tile')).toHaveLength(0)
  })

  it('renders sections instead of the placeholder as soon as the household has one device', async () => {
    renderHome()

    await screen.findByRole('region', { name: 'Salon' })
    expect(screen.queryAllByRole('region').length).toBeGreaterThan(0)
    expect(screen.getAllByTestId('basic-device-tile').length).toBeGreaterThan(0)
    expect(screen.queryByTestId('basic-start-empty')).not.toBeInTheDocument()
    expect(screen.queryByRole('heading', { level: 2, name: 'No devices yet' })).not.toBeInTheDocument()
  })

  it('renders the placeholder for a resident whose stored favourites resolve to no device', async () => {
    getTypedDevices.mockResolvedValue([] as never)
    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [INACCESSIBLE_FAVOURITE_ID, LAMPA_SALON_ID],
      customProperties: {},
    })

    renderHome()

    const empty = await screen.findByTestId('basic-start-empty')
    expect(within(empty).getByRole('heading', { level: 2, name: 'No devices yet' })).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Favourites' })).not.toBeInTheDocument()
  })

  it('renders no placeholder while the devices are still loading', async () => {
    const pending = createDeferred<TypedDeviceSummary[]>()
    getTypedDevices.mockReturnValue(pending.promise as never)

    renderHome()

    expect(await screen.findByLabelText('Loading devices')).toBeInTheDocument()
    expect(screen.queryByTestId('basic-start-empty')).not.toBeInTheDocument()

    await act(async () => {
      pending.resolve([])
    })
    expect(await screen.findByTestId('basic-start-empty')).toBeInTheDocument()
  })

  it('renders the error alert instead of the placeholder when the device list fails', async () => {
    getTypedDevices.mockRejectedValue(new Error('boom') as never)

    renderHome()

    expect(await screen.findByText('Devices could not be loaded.')).toBeInTheDocument()
    expect(screen.queryByTestId('basic-start-empty')).not.toBeInTheDocument()
  })
})

describe('reveal control accessibility', () => {
  it('names the room a deferred section belongs to through its DESCRIPTION, not its name', async () => {
    const { rooms, devices } = buildBigHousehold()
    listRooms.mockResolvedValue(rooms as never)
    getTypedDevices.mockResolvedValue(devices as never)

    renderHome()

    const lastRoomName = bigRoomName(BIG_ROOM_COUNT - 1)
    const lastRoom = await screen.findByRole('region', { name: lastRoomName })
    const reveal = within(lastRoom).getByRole('button', { name: /^Show all/ })

    expect(reveal).toHaveAccessibleName(`Show all (${String(BIG_DEVICES_PER_ROOM)})`)
    expect(reveal).toHaveAccessibleDescription(lastRoomName)

    const describedBy = reveal.getAttribute('aria-describedby')
    expect(describedBy, 'the reveal control carries no description at all').not.toBeNull()
    expect(lastRoom).toHaveAttribute('aria-labelledby', describedBy as string)
  })

  it('is reachable and operable from the keyboard alone', async () => {
    const user = setupUser()
    const { rooms, devices } = buildBigHousehold()
    listRooms.mockResolvedValue(rooms as never)
    getTypedDevices.mockResolvedValue(devices as never)

    renderHome()

    const lastRoom = await screen.findByRole('region', { name: bigRoomName(BIG_ROOM_COUNT - 1) })
    expect(within(lastRoom).queryAllByTestId('basic-device-tile')).toHaveLength(0)

    const reveal = within(lastRoom).getByRole('button', { name: /^Show all/ })
    reveal.focus()
    expect(reveal).toHaveFocus()
    await user.keyboard('{Enter}')

    await waitFor(() =>
      expect(within(lastRoom).getAllByTestId('basic-device-tile')).toHaveLength(BIG_DEVICES_PER_ROOM),
    )
  })

  it('says "Show 1 device" rather than "Show all (1)" for a one-device section', async () => {
    const { rooms, devices } = buildBigHousehold()
    const loneRoomId = 'cccccccc-3333-4333-8333-cccccccccccc'
    const loneRoom: Room = { id: loneRoomId, name: 'Strych', sortOrder: 99, icon: null, deviceCount: 1, utilityMeterCount: 0 }
    const loneDevice = buildDevice(
      '66666666-6666-4666-8666-666666666666',
      'Lampa na strychu',
      loneRoomId,
      'Strych',
    )
    listRooms.mockResolvedValue([...rooms, loneRoom] as never)
    getTypedDevices.mockResolvedValue([...devices, loneDevice] as never)

    renderHome()

    const attic = await screen.findByRole('region', { name: 'Strych' })
    expect(within(attic).queryAllByTestId('basic-device-tile')).toHaveLength(0)

    expect(within(attic).getByRole('button', { name: 'Show 1 device' })).toBeInTheDocument()
    expect(within(attic).queryByRole('button', { name: 'Show all (1)' })).not.toBeInTheDocument()

    const bigRoom = screen.getByRole('region', { name: bigRoomName(BIG_ROOM_COUNT - 1) })
    expect(
      within(bigRoom).getByRole('button', { name: `Show all (${String(BIG_DEVICES_PER_ROOM)})` }),
    ).toBeInTheDocument()
  })
})


describe('a silent sensor on an open Start', () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'], shouldAdvanceTime: true })
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('is shown as unavailable once a periodic re-read of the list says it went silent', async () => {
    const reporting = buildDevice(CZUJNIK_ID, 'Czujnik w korytarzu', null, null)
    getTypedDevices.mockResolvedValueOnce([reporting] as never)
    getTypedDevices.mockResolvedValueOnce([{ ...reporting, silent: true }] as never)

    renderHome()

    const tile = await screen.findByTestId('basic-device-tile')
    expect(tile).not.toHaveAttribute('data-unavailable', 'true')
    expect(getTypedDevices).toHaveBeenCalledTimes(1)

    await act(() => vi.advanceTimersByTimeAsync(BASIC_AVAILABILITY_REFETCH_MS + 1_000))

    await waitFor(() => expect(getTypedDevices).toHaveBeenCalledTimes(2))
    await waitFor(() => expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'true'))
  })
})
