import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { buildUser, geofencesFixture, testIds } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

function seedAdvanced() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } }),
    ),
    http.get('/api/locations/me/devices/latest', () => HttpResponse.json([])),
  )
}

beforeEach(() => {
  seedAdvanced()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
  resetViewModeStore()
})

beforeAll(async () => {
  seedAdvanced()
  vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)
  await warmUpRoute({ path: '/app/geofences' }, async (wait) => {
    await screen.findByRole('heading', { level: 1, name: /^geofences$/i }, wait)
    await screen.findAllByText('Home', {}, wait)
  })
  vi.restoreAllMocks()
})

describe('GeofencesPage', () => {
  it('renders saved geofences and opens edit mode', async () => {
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)

    await renderApp({ path: '/app/geofences' })

    expect(await screen.findByRole('heading', { level: 1, name: /^geofences$/i })).toBeInTheDocument()
    expect((await screen.findAllByText('Home')).length).toBeGreaterThan(0)
    expect((await screen.findAllByText('Office')).length).toBeGreaterThan(0)

    await userEvent.click(screen.getAllByRole('button', { name: /edit/i })[0])

    expect((await screen.findAllByRole('heading', { name: 'Home' })).length).toBeGreaterThan(0)
    expect(screen.getByDisplayValue('52.229700')).toBeInTheDocument()
  })

  it('validates and submits a new geofence using numeric payloads', async () => {
    const createSpy = vi.spyOn(apiClient.geofences, 'create').mockResolvedValue({
      id: testIds.geofenceHome,
      name: 'Gym',
      latitude: 52.2001,
      longitude: 21.0442,
      radiusMeters: 150,
      userId: testIds.adminUser,
    })

    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/geofences' })

    const user = setupUser()
    await user.click(await screen.findByRole('button', { name: /new geofence/i }))
    await screen.findByRole('heading', { name: /create a monitored place/i })
    const nameInput = screen.getByRole('textbox', { name: /^name/i })
    const latitudeInput = screen.getByRole('textbox', { name: /latitude/i })
    const longitudeInput = screen.getByRole('textbox', { name: /longitude/i })
    const radiusInput = screen.getByRole('textbox', { name: /radius/i })

    await user.clear(radiusInput)
    await user.click(screen.getByRole('button', { name: /create geofence/i }))

    expect(screen.getByText('Name is required')).toBeInTheDocument()
    expect(screen.getByText('Latitude is required')).toBeInTheDocument()
    expect(screen.getByText('Longitude is required')).toBeInTheDocument()
    expect(screen.getByText('Radius is required')).toBeInTheDocument()

    await user.type(nameInput, 'Gym')
    await user.type(latitudeInput, '52.2001')
    await user.type(longitudeInput, '21.0442')
    await user.clear(radiusInput)
    await user.type(radiusInput, '150')
    await user.click(screen.getByRole('button', { name: /create geofence/i }))

    await waitFor(() => {
      expect(createSpy).toHaveBeenCalled()
    })

    const firstCallPayload = createSpy.mock.calls[0]?.[0]
    expect(firstCallPayload).toEqual({
      name: 'Gym',
      latitude: 52.2001,
      longitude: 21.0442,
      radiusMeters: 150,
    })
  })

  it('allows editing geofence radius interactively from form', async () => {
    const updateSpy = vi.spyOn(apiClient.geofences, 'update').mockResolvedValue(undefined)
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)

    await renderApp({ path: '/app/geofences' })

    const user = setupUser()
    const editButtons = await screen.findAllByRole('button', { name: /edit/i })
    await user.click(editButtons[0])

    const headings = await screen.findAllByRole('heading', { level: 6, name: 'Home' })
    expect(headings.length).toBeGreaterThan(0)
    const radiusInput = screen.getByRole('textbox', { name: /radius/i })

    expect(radiusInput).toHaveValue('120')

    await user.clear(radiusInput)
    await user.type(radiusInput, '250')

    await waitFor(() => {
      expect(radiusInput).toHaveValue('250')
    })

    const saveButton = screen.getByRole('button', { name: /save changes/i })
    await user.click(saveButton)

    await waitFor(() => {
      expect(updateSpy).toHaveBeenCalled()
    })

    const updatePayload = updateSpy.mock.calls[0]?.[1]
    expect(updatePayload?.radiusMeters).toBe(250)
  })
})

describe('GeofencesPage — view-only (geofences.view without geofences.manage)', () => {
  const VIEWER = buildUser(
    ['rooms.view', 'devices.view', 'devices.control', 'utility.view', 'geofences.view'],
    ['Household Member'],
  )

  it('shows the geofences but offers nothing that would be refused', async () => {
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)

    await renderApp({ path: '/app/geofences', user: VIEWER })

    expect(await screen.findByRole('heading', { level: 1, name: /^geofences$/i })).toBeInTheDocument()
    expect((await screen.findAllByText('Home')).length).toBeGreaterThan(0)

    expect(screen.queryByRole('button', { name: /new geofence/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /create geofence/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^edit$/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^delete /i })).not.toBeInTheDocument()

    expect(await screen.findByText(/view only/i)).toBeInTheDocument()
    expect(screen.getByText(/does not include geofences.manage/i)).toBeInTheDocument()
  })

  it('still offers every editing affordance to a manager — the guard above is not vacuous', async () => {
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue(geofencesFixture)

    await renderApp({
      path: '/app/geofences',
      user: buildUser(
        ['rooms.view', 'devices.view', 'utility.view', 'geofences.view', 'geofences.manage'],
        ['Power User'],
      ),
    })

    expect(await screen.findByRole('button', { name: /new geofence/i })).toBeInTheDocument()
    expect((await screen.findAllByRole('button', { name: /^edit$/i })).length).toBeGreaterThan(0)
    expect(screen.queryByText(/view only/i)).not.toBeInTheDocument()
  })
})
