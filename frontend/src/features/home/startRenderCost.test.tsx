import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, screen } from '@testing-library/react'
import { renderWithTheme } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { useState } from 'react'
import { RouterProvider, createMemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { Room } from '../../contracts/generated/home'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import type { UserPreferencesResponse } from '../../contracts/generated/dashboards'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { formatCanonicalNumber } from '../devices/controls/capabilityRendering'
import { DeviceTile } from './DeviceTile'
import { HomeView } from './HomeView'
import { RoomSection } from './RoomSection'
import { flushPending, settleQueries } from '../../test/settle'

const SALON_ID = 'aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa'
const DEVICE_A_ID = '11111111-1111-4111-8111-111111111111'
const DEVICE_B_ID = '22222222-2222-4222-8222-222222222222'

const ROOMS: Room[] = [{ id: SALON_ID, name: 'Salon', sortOrder: 1, icon: null, deviceCount: 2, utilityMeterCount: 0 }]

const MINUTES_AGO = new Date(Date.now() - 3 * 60 * 1000).toISOString()

function buildDevice(id: string, friendlyName: string, roomId: string | null): TypedDeviceSummary {
  return {
    id,
    deviceType: 'Light',
    sourceId: `0x0000${id.slice(0, 4)}`,
    friendlyName,
    roomId,
    roomName: roomId === null ? null : 'Salon',
    availability: 'Online',
    capturedAtUtc: MINUTES_AGO,
    lastSeenAtUtc: MINUTES_AGO,
    freshness: 'fresh',
    isControllable: true,
    effectiveAccess: {
      deviceId: id,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    availabilityDescriptor: {
      deviceType: 'Light',
      capabilities: [
        {
          key: 'light.isOn',
          kind: CapabilityKind.Toggle,
          controllable: true,
          label: 'Power',
          isCritical: false,
        },
        {
          key: 'sensor.temperature',
          kind: CapabilityKind.Number,
          controllable: false,
          label: 'Temperature',
          isCritical: false,
          unit: 'celsius',
          min: -50,
          max: 100,
          step: 0.1,
        },
      ],
    },
    canonicalState: {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'sensor.temperature': { kind: CapabilityKind.Number, number: 21.5 },
    },
  } as unknown as TypedDeviceSummary
}

interface DeviceReadCounts {
  name: number
  capabilities: number
  room: number
}

function instrument(device: TypedDeviceSummary): DeviceReadCounts {
  const counts: DeviceReadCounts = { name: 0, capabilities: 0, room: 0 }

  const friendlyName = device.friendlyName
  Object.defineProperty(device, 'friendlyName', {
    configurable: true,
    enumerable: true,
    get() {
      counts.name += 1
      return friendlyName
    },
  })

  const roomId = device.roomId
  Object.defineProperty(device, 'roomId', {
    configurable: true,
    enumerable: true,
    get() {
      counts.room += 1
      return roomId
    },
  })

  const descriptor = device.availabilityDescriptor as { capabilities: unknown }
  const capabilities = descriptor.capabilities
  Object.defineProperty(descriptor, 'capabilities', {
    configurable: true,
    enumerable: true,
    get() {
      counts.capabilities += 1
      return capabilities
    },
  })

  return counts
}

function countingArray(devices: TypedDeviceSummary[]): {
  proxy: TypedDeviceSummary[]
  counts: { map: number }
} {
  const counts = { map: 0 }
  const proxy = new Proxy(devices, {
    get(target, property, receiver) {
      if (property === 'map') counts.map += 1
      return Reflect.get(target, property, receiver) as unknown
    },
  })
  return { proxy, counts }
}

async function quiesce(read: () => number): Promise<void> {
  for (let attempt = 0; attempt < 10; attempt += 1) {
    const before = read()
    await flushPending()
    if (read() === before) return
  }
}

function createClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false, staleTime: Infinity }, mutations: { retry: false } },
  })
}

const RERENDER_LABEL = 'wymuś render rodzica'
const NOOP_OPEN = () => undefined

function StableTileParent({ device }: { device: TypedDeviceSummary }) {
  const [, setTick] = useState(0)
  return (
    <>
      <button
        type="button"
        onClick={() => {
          setTick((tick) => tick + 1)
        }}
      >
        {RERENDER_LABEL}
      </button>
      <DeviceTile device={device} onOpen={NOOP_OPEN} />
    </>
  )
}

function UnstableHandlerParent({ device }: { device: TypedDeviceSummary }) {
  const [, setTick] = useState(0)
  return (
    <>
      <button
        type="button"
        onClick={() => {
          setTick((tick) => tick + 1)
        }}
      >
        {RERENDER_LABEL}
      </button>
      <DeviceTile device={device} onOpen={() => undefined} />
    </>
  )
}

function StableSectionParent({ devices }: { devices: TypedDeviceSummary[] }) {
  const [, setTick] = useState(0)
  return (
    <>
      <button
        type="button"
        onClick={() => {
          setTick((tick) => tick + 1)
        }}
      >
        {RERENDER_LABEL}
      </button>
      <RoomSection title="Salon" devices={devices} onOpenDevice={NOOP_OPEN} />
    </>
  )
}

beforeEach(() => {
  vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
    favoriteDeviceIds: [],
    customProperties: {},
  })
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

function homeRouter() {
  return createMemoryRouter(
    [{ path: '/app', element: <main><HomeView /></main> }],
    { initialEntries: ['/app'] },
  )
}

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

describe('formatCanonicalNumber cost', () => {
  it('reuses one Intl.NumberFormat across calls instead of constructing one per reading', () => {
    expect(formatCanonicalNumber(21.5, 'celsius')).toBe('21.5\u00a0°C')

    const constructor = vi.spyOn(Intl, 'NumberFormat')
    try {
      for (let index = 0; index < 50; index += 1) {
        formatCanonicalNumber(index + 0.25, 'celsius')
        formatCanonicalNumber(1000 * (index + 1), 'watt_hour')
      }

      expect(constructor).not.toHaveBeenCalled()
    } finally {
      constructor.mockRestore()
    }

    expect(formatCanonicalNumber(52859.129, 'lux')).toBe(`${new Intl.NumberFormat().format(52859)}\u00a0lx`)
    expect(formatCanonicalNumber(284500, 'watt_hour')).toBe('284.5\u00a0kWh')
  })
})

describe('DeviceTile render cost', () => {
  it('does not re-render when its props are unchanged', async () => {
    const user = setupUser()
    const device = buildDevice(DEVICE_A_ID, 'Lampa w salonie', SALON_ID)
    const counts = instrument(device)

    renderWithTheme(
      <QueryClientProvider client={createClient()}>
        <StableTileParent device={device} />
      </QueryClientProvider>,
    )

    await screen.findByTestId('basic-device-tile')
    await quiesce(() => counts.name)
    const before = counts.name
    expect(before).toBeGreaterThan(0)

    await user.click(screen.getByRole('button', { name: RERENDER_LABEL }))
    await quiesce(() => counts.name)

    expect(counts.name).toBe(before)
  })

  it('does not rebuild the capability model on a render it cannot skip', async () => {
    const user = setupUser()
    const device = buildDevice(DEVICE_A_ID, 'Lampa w salonie', SALON_ID)
    const counts = instrument(device)

    renderWithTheme(
      <QueryClientProvider client={createClient()}>
        <UnstableHandlerParent device={device} />
      </QueryClientProvider>,
    )

    await screen.findByTestId('basic-device-tile')
    await quiesce(() => counts.name)
    const namesBefore = counts.name
    const modelsBefore = counts.capabilities
    expect(modelsBefore).toBeGreaterThan(0)

    await user.click(screen.getByRole('button', { name: RERENDER_LABEL }))
    await quiesce(() => counts.name)

    expect(counts.name).toBeGreaterThan(namesBefore)
    expect(counts.capabilities).toBe(modelsBefore)
  })
})

describe('RoomSection render cost', () => {
  it('does not re-render its tiles when its props are unchanged', async () => {
    const user = setupUser()
    const { proxy, counts } = countingArray([
      buildDevice(DEVICE_A_ID, 'Lampa w salonie', SALON_ID),
      buildDevice(DEVICE_B_ID, 'Lampka nocna', SALON_ID),
    ])

    renderWithTheme(
      <QueryClientProvider client={createClient()}>
        <StableSectionParent devices={proxy} />
      </QueryClientProvider>,
    )

    await screen.findByRole('region', { name: 'Salon' })
    await quiesce(() => counts.map)
    const before = counts.map
    expect(before).toBeGreaterThan(0)

    await user.click(screen.getByRole('button', { name: RERENDER_LABEL }))
    await quiesce(() => counts.map)

    expect(counts.map).toBe(before)
  })
})

describe('Start render fan-out', () => {
  it('re-renders no other tile when HomeView state changes', async () => {
    const user = setupUser()
    const deviceA = buildDevice(DEVICE_A_ID, 'Lampa w salonie', SALON_ID)
    const deviceB = buildDevice(DEVICE_B_ID, 'Lampka nocna', SALON_ID)
    const countsB = instrument(deviceB)

    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([deviceA, deviceB] as never)
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(ROOMS as never)
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({ id: 'cccccccc-3333-4333-8333-cccccccccccc', name: 'Home', latitude: 0, longitude: 0, radiusMeters: 100, timeZoneId: 'Etc/UTC', createdAtUtc: '2026-01-01T00:00:00Z' } as never)

    const client = createClient()
    renderWithTheme(
      <QueryClientProvider client={client}>
        <RouterProvider router={homeRouter()} />
      </QueryClientProvider>,
    )

    await screen.findByRole('region', { name: 'Salon' })
    await settleQueries(client)
    await quiesce(() => countsB.name)
    const before = countsB.name
    expect(before).toBeGreaterThan(0)

    await user.click(screen.getByRole('button', { name: 'Lampa w salonie' }))
    expect(await screen.findByRole('dialog')).toBeInTheDocument()
    await quiesce(() => countsB.name)

    expect(countsB.name).toBe(before)
  })
})

describe('Start preferences-write fan-out', () => {
  async function renderStart() {
    const deviceA = buildDevice(DEVICE_A_ID, 'Lampa w salonie', SALON_ID)
    const deviceB = buildDevice(DEVICE_B_ID, 'Lampka nocna', SALON_ID)
    const countsB = instrument(deviceB)

    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([deviceA, deviceB] as never)
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(ROOMS as never)
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({ id: 'cccccccc-3333-4333-8333-cccccccccccc', name: 'Home', latitude: 0, longitude: 0, radiusMeters: 100, timeZoneId: 'Etc/UTC', createdAtUtc: '2026-01-01T00:00:00Z' } as never)

    const client = createClient()
    renderWithTheme(
      <QueryClientProvider client={client}>
        <RouterProvider router={homeRouter()} />
      </QueryClientProvider>,
    )

    await screen.findByRole('region', { name: 'Salon' })
    await settleQueries(client)
    await quiesce(() => countsB.name + countsB.room)
    expect(countsB.name).toBeGreaterThan(0)
    expect(countsB.room).toBeGreaterThan(0)

    return { client, countsB }
  }

  function readPreferences(client: ReturnType<typeof createClient>): UserPreferencesResponse {
    const preferences = client.getQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me)
    if (preferences === undefined) throw new Error('preferences were never cached')
    return preferences
  }

  it('does not rebuild the room sections when the favourites list changes', async () => {
    const { client, countsB } = await renderStart()
    const groupingBefore = countsB.room
    const tileBodiesBefore = countsB.name

    await act(async () => {
      client.setQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me, (previous) => ({
        ...(previous as UserPreferencesResponse),
        favoriteDeviceIds: [DEVICE_A_ID],
      }))
      await Promise.resolve()
    })

    await screen.findByRole('region', { name: 'Favourites' })
    await settleQueries(client)
    await quiesce(() => countsB.room)

    expect(readPreferences(client).favoriteDeviceIds).toEqual([DEVICE_A_ID])
    expect(screen.getByRole('region', { name: 'Favourites' })).toBeInTheDocument()
    expect(countsB.room).toBe(groupingBefore)
    expect(countsB.name).toBe(tileBodiesBefore)
  })

  it('does not rebuild the room sections when an unrelated preferences field is written', async () => {
    const { client, countsB } = await renderStart()
    const groupingBefore = countsB.room
    const tileBodiesBefore = countsB.name
    const favouritesBefore = readPreferences(client).favoriteDeviceIds

    await act(async () => {
      client.setQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me, (previous) => ({
        ...(previous as UserPreferencesResponse),
        customProperties: { viewMode: 'basic' },
      }))
      await Promise.resolve()
    })

    const after = readPreferences(client)
    expect(after.customProperties).toEqual({ viewMode: 'basic' })
    expect(after.favoriteDeviceIds).toBe(favouritesBefore)

    await quiesce(() => countsB.room)
    expect(countsB.room).toBe(groupingBefore)
    expect(countsB.name).toBe(tileBodiesBefore)
  })
})
