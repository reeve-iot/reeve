import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { FavouriteStar } from '../components/FavouriteStar'
import { useAuthStore } from '../features/auth/authStore'
import { NextStepsChecklistCard } from '../features/dashboard/components/NextStepsChecklistCard'
import { resetViewModeStore } from '../features/viewMode/viewModeStore'
import { buildUser } from '../test/fixtures'
import { setupUser } from '../test/userEvent'
import { apiClient } from './api'

const BROWSER_DEVICE = '11111111-1111-4111-8111-111111111111'
const PHONE_DEVICE = '22222222-2222-4222-8222-222222222222'

function renderPage() {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false, staleTime: Infinity }, mutations: { retry: false } },
  })
  render(
    <QueryClientProvider client={client}>
      <MemoryRouter>
        <NextStepsChecklistCard />
        <FavouriteStar deviceId={BROWSER_DEVICE} />
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

async function phoneChangesPreferences() {
  await apiClient.users.addMyFavourite(PHONE_DEVICE)
  await apiClient.users.updateMyPreferences({ customProperties: { phone: 'kept' } })
}

describe('a browser holding a stale copy of the preferences', () => {
  beforeEach(() => {
    resetViewModeStore()
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('keeps the favourite and the setting of the phone when a star is clicked', async () => {
    const user = setupUser()
    renderPage()
    const star = await screen.findByRole('button', { name: 'Add to favourites' })
    await waitFor(() => expect(star).toBeEnabled())
    await phoneChangesPreferences()

    await user.click(star)

    await waitFor(async () => {
      const stored = await apiClient.users.getMyPreferences()
      expect(stored.favoriteDeviceIds).toEqual([PHONE_DEVICE, BROWSER_DEVICE])
      expect(stored.customProperties).toEqual({ phone: 'kept' })
    })
  })

  it('keeps the favourite and the setting of the phone when the card is dismissed', async () => {
    const user = setupUser()
    renderPage()
    const dismiss = await screen.findByRole('button', { name: 'Dismiss' })
    await phoneChangesPreferences()

    await user.click(dismiss)

    await waitFor(async () => {
      const stored = await apiClient.users.getMyPreferences()
      expect(stored.favoriteDeviceIds).toEqual([PHONE_DEVICE])
      expect(stored.customProperties).toEqual({ phone: 'kept', 'onboarding.checklistDismissed': true })
    })
  })
})
