import { focusManager } from '@tanstack/react-query'
import { act, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { render } from '../../../test/render'
import { usersFixture } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { hiddenPresenceDevicesKey } from '../../geofences/useHiddenPresenceDevices'
import type { MapWidget as MapWidgetType } from '../types'
import { MapWidget } from './MapWidget'

const ME = '11111111-1111-4111-8111-111111111111'
const OLGA = '99999999-9999-4999-8999-999999999999'
const NINA = '88888888-8888-4888-8888-888888888888'

const base: MapWidgetType = {
  id: 'map-1',
  type: 'map',
  label: null,
  centerLat: 52.2,
  centerLng: 21,
  zoom: 13,
  showLocations: true,
  showGeofences: false,
  historyHours: 0,
  tileUrl: null,
  tileAttribution: null,
}

const fix = (userId: string, latitude = 52.1) => ({
  userId,
  latitude,
  longitude: 21,
  altitude: null,
  accuracy: null,
  speed: null,
  heading: null,
  recordedAtUtc: '2026-10-27T11:00:00Z',
  deviceKind: 'Phone',
  reporterLabel: 'install',
  logicalDeviceId: null,
  deviceLabel: null,
})

const trail = (userId: string) => [fix(userId, 52.1), fix(userId, 52.2)]

function signIn(...permissions: string[]) {
  useAuthStore.setState({
    status: 'authenticated',
    user: {
      id: ME,
      userName: 'petra',
      displayName: 'Petra',
      email: 'petra@example.com',
      mustChangePassword: false,
      roles: [],
      permissions,
    },
  })
}

const passTime = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms))
const answered = async () => {
  await passTime(10)
  await passTime(10)
}

function backend() {
  return {
    roster: vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([{ ...usersFixture[0], id: OLGA, displayName: 'Olga' }]),
    everyone: vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([fix(OLGA)]),
    mine: vi.spyOn(apiClient.locations, 'getMyDevicesLatest').mockResolvedValue([fix(ME)]),
    userTrail: vi.spyOn(apiClient.locations, 'getUserHistory').mockImplementation(async (userId) => trail(userId)),
    myTrail: vi.spyOn(apiClient.locations, 'getMyHistory').mockResolvedValue(trail(ME)),
    fences: vi.spyOn(apiClient.geofences, 'list').mockResolvedValue([]),
  }
}

const calls = (reads: ReturnType<typeof backend>) =>
  Object.fromEntries(Object.entries(reads).map(([name, spy]) => [name, spy.mock.calls.length]))

const none = { roster: 0, everyone: 0, mine: 0, userTrail: 0, myTrail: 0, fences: 0 }

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-10-27T12:00:00Z'))
})

afterEach(() => {
  focusManager.setFocused(undefined)
  vi.useRealTimers()
  vi.restoreAllMocks()
  window.localStorage.clear()
})

describe('MapWidget names', () => {
  it('names people from the roster for a viewer who manages the home', async () => {
    signIn('home.manage')
    backend()
    render(<MapWidget widget={base} />)
    await answered()

    expect(screen.getByTestId('map-popup')).toHaveTextContent('Olga')
    expect(screen.getByTestId('map-popup')).toHaveTextContent('Last seen:')
  })

  it('replaces the user id with the name when the roster answers after the marker is drawn', async () => {
    signIn('home.manage')
    const roster = Promise.withResolvers<typeof usersFixture>()
    backend().roster.mockReturnValue(roster.promise)
    render(<MapWidget widget={base} />)
    await answered()
    expect(screen.getByTestId('map-popup')).toHaveTextContent(OLGA)

    roster.resolve([{ ...usersFixture[0], id: OLGA, displayName: 'Olga' }])
    await answered()

    expect(screen.getByTestId('map-popup')).toHaveTextContent('Olga')
    expect(screen.getByTestId('map-popup')).not.toHaveTextContent(OLGA)
  })

  it('draws the marker under the user id while the roster cannot be read', async () => {
    signIn('home.manage')
    backend().roster.mockRejectedValue(new Error('down'))
    render(<MapWidget widget={base} />)
    await answered()

    expect(screen.getByTestId('map-popup')).toHaveTextContent(OLGA)
  })

  it('names other people by user id for a member who may see them but not the roster', async () => {
    signIn('locations.view')
    backend().everyone.mockResolvedValue([fix(ME)])
    render(<MapWidget widget={base} />)
    await answered()

    expect(screen.getByTestId('map-popup')).toHaveTextContent(ME)
  })

  it('names the own marker with the name of a viewer who sees only themselves', async () => {
    signIn()
    backend()
    render(<MapWidget widget={base} />)
    await answered()

    expect(screen.getByTestId('map-popup')).toHaveTextContent('Petra')
  })

  it('leaves out a device the viewer has hidden', async () => {
    signIn()
    backend()
    window.localStorage.setItem(hiddenPresenceDevicesKey(ME), JSON.stringify([`${ME}:Phone:install`]))
    render(<MapWidget widget={{ ...base, historyHours: 24 }} />)
    await answered()

    expect(screen.queryByTestId('map-marker')).not.toBeInTheDocument()
    expect(screen.queryByTestId('map-polyline')).not.toBeInTheDocument()
  })
})

describe('MapWidget reads', () => {
  it.each([
    [['home.manage'], {}, { roster: 1, everyone: 1 }],
    [['home.manage'], { showLocations: false, historyHours: 24 }, { everyone: 1, userTrail: 1 }],
    [['locations.view'], { historyHours: 24, showGeofences: true }, { everyone: 1, userTrail: 1, fences: 1 }],
    [[], {}, { mine: 1 }],
    [[], { showLocations: false, historyHours: 24 }, { myTrail: 1 }],
    [['home.manage'], { showLocations: false }, {}],
  ])('asks only what a viewer with %j sees of %j', async (permissions, options, expected) => {
    signIn(...permissions)
    const reads = backend()
    render(<MapWidget widget={{ ...base, ...options }} />)
    await answered()

    expect(calls(reads)).toEqual({ ...none, ...expected })
  })

  it('reads positions every 30 s and trails every minute, and nothing else again', async () => {
    signIn('home.manage')
    const reads = backend()
    render(<MapWidget widget={{ ...base, historyHours: 24, showGeofences: true }} />)
    await answered()
    const first = { ...none, roster: 1, everyone: 1, userTrail: 1, fences: 1 }
    expect(calls(reads)).toEqual(first)

    await passTime(30_000)
    expect(calls(reads)).toEqual({ ...first, everyone: 2 })
    await passTime(30_000)
    expect(calls(reads)).toEqual({ ...first, everyone: 3, userTrail: 2 })
  })

  it('goes on looking for new members when it shows only trails', async () => {
    signIn('locations.view')
    const reads = backend()
    render(<MapWidget widget={{ ...base, showLocations: false, historyHours: 24 }} />)
    await answered()
    expect(screen.getAllByTestId('map-polyline')).toHaveLength(1)

    reads.everyone.mockResolvedValue([fix(OLGA), fix(NINA)])
    await passTime(30_000)
    await answered()

    expect(screen.getAllByTestId('map-polyline')).toHaveLength(2)
  })

  it('draws the trails it can read when one member cannot be read', async () => {
    signIn('locations.view')
    const reads = backend()
    reads.everyone.mockResolvedValue([fix(OLGA), fix(NINA)])
    reads.userTrail.mockImplementation(async (userId) => {
      if (userId === NINA) throw new Error('down')
      return trail(userId)
    })
    render(<MapWidget widget={{ ...base, showLocations: false, historyHours: 24 }} />)
    await answered()

    expect(screen.getAllByTestId('map-polyline')).toHaveLength(1)
  })

  it('keeps the markers while a refresh fails and holds it back in a hidden tab', async () => {
    signIn()
    const reads = backend()
    render(<MapWidget widget={base} />)
    await answered()

    reads.mine.mockRejectedValue(new Error('down'))
    await passTime(30_000)
    await answered()
    expect(reads.mine).toHaveBeenCalledTimes(2)
    expect(screen.getByTestId('map-marker')).toBeInTheDocument()

    focusManager.setFocused(false)
    await passTime(600_000)
    expect(reads.mine).toHaveBeenCalledTimes(2)
  })
})
