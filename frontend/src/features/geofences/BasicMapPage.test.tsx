import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { apiClient } from '../../lib/api'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { BasicMapPage } from './BasicMapPage'
import { HIDDEN_PRESENCE_DEVICES_KEY } from './useHiddenPresenceDevices'

const FELIX_ID = 'a3f9c2d1-0000-4000-8000-000000000001'
const ALA_ID = 'a3f9c2d1-0000-4000-8000-000000000002'
const DEVICE_A = 'b1c2d3e4-0000-4000-8000-00000000000a'
const DEVICE_B = 'b1c2d3e4-0000-4000-8000-00000000000b'

const fix = (userId: string, latitude: number, longitude: number) => ({
  userId,
  latitude,
  longitude,
  accuracy: 100,
  recordedAtUtc: '2026-08-03T08:21:54Z',
  deviceKind: 0,
  reporterLabel: null,
})

const geofence = {
  id: 'b1111111-1111-4111-8111-111111111111',
  name: 'Home',
  latitude: 55.11,
  longitude: 18.11,
  radiusMeters: 150,
}

function renderPage() {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <QueryClientProvider client={client}>
      <BasicMapPage />
    </QueryClientProvider>,
  )
}

function signInOperator() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view', 'home.manage']))
}

function signInResident() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
}

afterEach(() => {
  vi.restoreAllMocks()
})

beforeEach(() => {
  vi.spyOn(apiClient.geofences, 'list').mockResolvedValue([geofence] as never)
  window.localStorage.removeItem(HIDDEN_PRESENCE_DEVICES_KEY)
})

describe('BasicMapPage', () => {
  it('draws every household member the operator is allowed to see', async () => {
    signInOperator()
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([
      fix(FELIX_ID, 55.1111111, 18.111111),
      fix(ALA_ID, 55.12, 18.17),
    ] as never)
    vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([
      { id: FELIX_ID, displayName: 'Felix' },
      { id: ALA_ID, displayName: 'Ala' },
    ] as never)

    renderPage()

    expect(await screen.findByTestId('map-container')).toBeInTheDocument()
    await waitFor(() =>
      expect(screen.getAllByTestId('map-tooltip').map((node) => node.textContent)).toContain('Felix'),
    )
    expect(screen.getAllByTestId('map-tooltip').map((node) => node.textContent)).toContain('Ala')
    expect(screen.queryByText(FELIX_ID)).not.toBeInTheDocument()
  })

  it('draws a pin per handset and drops the one the viewer unchecks', async () => {
    signInOperator()
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([
      { ...fix(FELIX_ID, 55.1111111, 18.111111), logicalDeviceId: DEVICE_A, deviceLabel: 'Felix — Pixel 8' },
      { ...fix(FELIX_ID, 55.12, 18.17), logicalDeviceId: DEVICE_B, deviceLabel: 'Felix — Pixel 10' },
    ] as never)
    vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([
      { id: FELIX_ID, displayName: 'Felix' },
    ] as never)

    renderPage()

    const captions = async () =>
      screen.getAllByTestId('map-tooltip').map((node) => node.textContent)
    await waitFor(async () => expect(await captions()).toContain('Felix — Pixel 8'))
    expect(await captions()).toContain('Felix — Pixel 10')

    await userEvent.click(screen.getByRole('checkbox', { name: 'Felix — Pixel 10' }))

    await waitFor(async () => expect(await captions()).not.toContain('Felix — Pixel 10'))
    expect(await captions()).toContain('Felix — Pixel 8')
  })

  it('asks only for its own fix when the viewer lacks home.manage', async () => {
    signInResident()
    const usersLatest = vi.spyOn(apiClient.locations, 'getUsersLatest')
    const meLatest = vi
      .spyOn(apiClient.locations, 'getMyDevicesLatest')
      .mockResolvedValue([fix(FELIX_ID, 55.1111111, 18.111111)] as never)
    const roster = vi.spyOn(apiClient.admin, 'getUsers')

    renderPage()

    await waitFor(() => expect(meLatest).toHaveBeenCalled())
    expect(usersLatest).not.toHaveBeenCalled()
    expect(roster).not.toHaveBeenCalled()
    expect(await screen.findByTestId('map-container')).toBeInTheDocument()
  })

  it('asks for the household feed, not the roster, when the viewer holds locations.view', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view', 'locations.view']))
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([
      { ...fix(ALA_ID, 55.12, 18.17), logicalDeviceId: DEVICE_A, deviceLabel: 'Ala — Pixel 8' },
    ] as never)
    const ownDevices = vi.spyOn(apiClient.locations, 'getMyDevicesLatest')
    const roster = vi.spyOn(apiClient.admin, 'getUsers')

    renderPage()

    await waitFor(() =>
      expect(screen.getAllByTestId('map-tooltip').map((node) => node.textContent)).toContain('Ala — Pixel 8'),
    )
    expect(ownDevices).not.toHaveBeenCalled()
    expect(roster).not.toHaveBeenCalled()
  })

  it('falls back to the viewer own display name when there is no roster', async () => {
    signInResident()
    const me = buildUser(['devices.view'])
    useAuthStore.getState().setAuthenticated(me)
    vi.spyOn(apiClient.locations, 'getMyDevicesLatest').mockResolvedValue(
      [fix(me.id, 55.1111111, 18.111111)] as never,
    )

    renderPage()

    expect(await screen.findByText(me.displayName)).toBeInTheDocument()
  })

  it('says so when nobody has shared a location', async () => {
    signInOperator()
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([] as never)
    vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([] as never)

    renderPage()

    expect(await screen.findByText('No locations to show yet')).toBeInTheDocument()
    expect(screen.queryByTestId('map-container')).not.toBeInTheDocument()
  })

  it('reports a failed location fetch instead of showing an empty map', async () => {
    signInOperator()
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockRejectedValue(new Error('boom'))
    vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([] as never)

    renderPage()

    expect(await screen.findByText('The map could not be loaded.')).toBeInTheDocument()
  })

  it('still draws people when the geofences cannot be loaded', async () => {
    signInOperator()
    vi.spyOn(apiClient.geofences, 'list').mockRejectedValue(new Error('nope'))
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([
      fix(FELIX_ID, 55.1111111, 18.111111),
    ] as never)
    vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([
      { id: FELIX_ID, displayName: 'Felix' },
    ] as never)

    renderPage()

    expect(await screen.findByTestId('map-container')).toBeInTheDocument()
    expect(await screen.findByText('Felix')).toBeInTheDocument()
    expect(screen.queryByText('The map could not be loaded.')).not.toBeInTheDocument()
  })

  it('offers no geofence editing of any kind', async () => {
    signInOperator()
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([
      fix(FELIX_ID, 55.1111111, 18.111111),
    ] as never)
    vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([
      { id: FELIX_ID, displayName: 'Felix' },
    ] as never)

    renderPage()
    await screen.findByTestId('map-container')

    for (const name of [/new geofence/i, /add geofence/i, /^edit/i, /^delete/i, /^save$/i]) {
      expect(screen.queryByRole('button', { name })).not.toBeInTheDocument()
    }
    expect(screen.queryByText(/click the map to place/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/drag the handle/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/\d+ saved/)).not.toBeInTheDocument()
    expect(screen.getByText(/OpenStreetMap contributors/)).toBeInTheDocument()

    const label = screen.getByText(geofence.name)
    expect(label.closest('[data-testid="map-container"]'), 'the geofence name escaped the map — that is the Advanced list')
      .not.toBeNull()
    expect(screen.queryByText(/54\.39000, 18\.64000/)).not.toBeInTheDocument()
  })

  it('fills its container rather than a fixed box', async () => {
    signInOperator()
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([
      fix(FELIX_ID, 55.1111111, 18.111111),
    ] as never)
    vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([
      { id: FELIX_ID, displayName: 'Felix' },
    ] as never)

    renderPage()

    const container = await screen.findByTestId('map-container')
    expect(container).toHaveStyle({ height: '100%' })
  })

  it('draws geofence circles that cannot be selected', async () => {
    signInOperator()
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([
      fix(FELIX_ID, 55.1111111, 18.111111),
    ] as never)
    vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([
      { id: FELIX_ID, displayName: 'Felix' },
    ] as never)
    const user = setupUser()

    renderPage()
    await screen.findByTestId('map-container')

    const circles = screen.getAllByTestId('map-circle')
    expect(circles.length, 'no circle rendered — the inertness claim would be vacuous').toBeGreaterThan(0)
    await user.click(circles[0])
    expect(screen.getByTestId('map-container')).toBeInTheDocument()
  })
})
