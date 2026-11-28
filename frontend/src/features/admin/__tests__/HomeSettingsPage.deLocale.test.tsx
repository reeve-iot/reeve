import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { stubBrowserLocale } from '../../../test/browserLocale'
import { buildUser } from '../../../test/fixtures'
import { resetLeafletMockState } from '../../../test/leafletMockState'
import { useAuthStore } from '../../auth/authStore'
import type { HomeResponse } from '../../../contracts/generated/home'
import { HomeSettingsPage } from '../HomeSettingsPage'

const home: HomeResponse = {
  id: '11111111-1111-1111-1111-111111111111',
  name: 'My Home',
  latitude: 52.2297,
  longitude: 21.0122,
  radiusMeters: 100,
  timeZoneId: 'Europe/Berlin',
  createdAtUtc: '2026-01-01T00:00:00Z',
  locale: 'de-DE',
  currency: 'EUR',
}

stubBrowserLocale('de-DE')

beforeEach(() => {
  resetLeafletMockState()
  useAuthStore.setState({ status: 'authenticated', user: buildUser(['home.manage']) })
  vi.spyOn(apiClient.home, 'get').mockResolvedValue(home)
})

afterEach(() => {
  useAuthStore.setState({ status: 'unknown', user: null })
  queryClient.clear()
  vi.restoreAllMocks()
})

describe('HomeSettingsPage in a browser that groups with "."', () => {
  it('refuses a typed "1.500" radius instead of saving 1.5, and saves the comma reading', async () => {
    const user = setupUser()
    const update = vi.spyOn(apiClient.home, 'updateSettings').mockResolvedValue(home)
    render(<HomeSettingsPage />)
    const radius = (await screen.findByTestId('home-radius-input')).querySelector('input') as HTMLInputElement
    const save = screen.getByTestId('home-settings-save-button')

    await user.clear(radius)
    await user.type(radius, '1.500')

    expect(await screen.findByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    await waitFor(() => expect(save).toBeDisabled())

    await user.clear(radius)
    await user.type(radius, '1,5')
    await waitFor(() => expect(save).toBeEnabled())
    await user.click(save)
    await waitFor(() => expect(update).toHaveBeenCalledTimes(1))
    expect(update.mock.calls[0][0].radiusMeters).toBe(1.5)
  })
})
