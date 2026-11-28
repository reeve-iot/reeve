import { act, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { buildUser } from '../../../test/fixtures'
import { leafletMockState, resetLeafletMockState } from '../../../test/leafletMockState'
import { useAuthStore } from '../../auth/authStore'
import type { HomeResponse } from '../../../contracts/generated/home'
import { HomeSettingsPage } from '../HomeSettingsPage'

const homeFixture: HomeResponse = {
  id: '11111111-1111-1111-1111-111111111111',
  name: 'My Home',
  latitude: 52.2297,
  longitude: 21.0122,
  radiusMeters: 100,
  timeZoneId: 'Europe/Warsaw',
  createdAtUtc: '2026-01-01T00:00:00Z',
  locale: 'en-US',
  currency: 'EUR',
}

function latitudeInput() {
  return screen.getByTestId('home-latitude-input').querySelector('input') as HTMLInputElement
}

beforeEach(() => {
  resetLeafletMockState()
  useAuthStore.setState({ status: 'authenticated', user: buildUser(['home.manage']) })
  vi.spyOn(apiClient.home, 'get').mockResolvedValue(homeFixture)
})

afterEach(() => {
  useAuthStore.setState({ status: 'unknown', user: null })
  queryClient.clear()
  vi.restoreAllMocks()
})

describe('HomeSettingsPage location picker', () => {
  it('renders the map seeded from the saved home, with a marker and a radius circle', async () => {
    render(<HomeSettingsPage />)

    expect(await screen.findByTestId('location-picker-map')).toBeInTheDocument()

    const marker = await screen.findByTestId('map-marker')
    expect(marker.getAttribute('data-lat')).toBe('52.2297')
    expect(marker.getAttribute('data-lng')).toBe('21.0122')

    const circle = screen.getByTestId('map-circle')
    expect(circle.getAttribute('data-radius')).toBe('100')
  })

  it('keeps the radius circle in sync with the radius field', async () => {
    render(<HomeSettingsPage />)
    await screen.findByTestId('location-picker-map')

    const user = setupUser()
    const radius = screen.getByTestId('home-radius-input').querySelector('input') as HTMLInputElement
    await user.clear(radius)
    await user.type(radius, '250')

    expect(screen.getByTestId('map-circle').getAttribute('data-radius')).toBe('250')
  })

  it('writes a clicked map location back into the coordinate fields', async () => {
    render(<HomeSettingsPage />)
    await screen.findByTestId('location-picker-map')

    expect(latitudeInput().value).toBe('52.2297')

    if (!leafletMockState.lastClick) throw new Error('map click handler was not registered')
    act(() => leafletMockState.lastClick!({ latlng: { lat: 12.3456789, lng: 98.7654321 } }))

    await waitFor(() => expect(latitudeInput().value).toBe('12.345679'))
  })
})

describe('HomeSettingsPage save', () => {
  it('saves the location settings without a baby monitor value, which the deployment owns', async () => {
    const user = setupUser()
    const update = vi.spyOn(apiClient.home, 'updateSettings').mockResolvedValue(homeFixture)

    render(<HomeSettingsPage />)
    await user.click(await screen.findByTestId('home-settings-save-button'))

    expect(await screen.findByText('Home settings saved.')).toBeInTheDocument()
    expect(update).toHaveBeenCalledTimes(1)
    expect(update.mock.calls[0][0]).not.toHaveProperty('babyMonitorEnabled')
    expect(screen.queryByRole('switch', { name: /baby monitor/i })).not.toBeInTheDocument()
  })
})

describe('HomeSettingsPage without a home location', () => {
  it('saves the time zone of a home that has no location, without inventing one', async () => {
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({ ...homeFixture, latitude: null, longitude: null })
    const user = setupUser()
    const update = vi.spyOn(apiClient.home, 'updateSettings').mockResolvedValue({ ...homeFixture, latitude: null, longitude: null })

    render(<HomeSettingsPage />)
    expect(await screen.findByTestId('home-location-missing')).toHaveTextContent(/sun triggers never fire/i)
    await user.click(screen.getByTestId('home-settings-save-button'))

    expect(await screen.findByText('Home settings saved.')).toBeInTheDocument()
    expect(update.mock.calls[0][0]).toMatchObject({ latitude: null, longitude: null })
  })

  it('refuses to save only one of the two coordinates', async () => {
    vi.spyOn(apiClient.home, 'get').mockResolvedValue({ ...homeFixture, latitude: null, longitude: null })
    const user = setupUser()

    render(<HomeSettingsPage />)
    await user.type(await screen.findByLabelText('Latitude'), '52.2')

    expect(screen.getByTestId('home-settings-save-button')).toBeDisabled()
    expect(screen.getByText('Enter both, or clear both.')).toBeInTheDocument()
  })
})
