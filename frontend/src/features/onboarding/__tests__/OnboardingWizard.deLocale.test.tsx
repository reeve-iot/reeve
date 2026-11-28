import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { stubBrowserLocale } from '../../../test/browserLocale'
import { OnboardingWizard } from '../OnboardingWizard'
import type { OnboardingStatusResponse } from '../../../contracts/generated/ops'

stubBrowserLocale('de-DE')

const suggestions: OnboardingStatusResponse = {
  shouldShow: true,
  suggestedTimezone: 'Europe/Berlin',
  suggestedLocale: 'de-DE',
  suggestedCurrency: 'EUR',
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('OnboardingWizard coordinates in a browser that groups with "."', () => {
  it('refuses a typed "1.500" latitude instead of reading 1.5, and moves on with the comma reading', async () => {
    const user = setupUser()
    const updateLocation = vi.spyOn(apiClient.home, 'updateLocation').mockResolvedValue(undefined as never)
    vi.spyOn(apiClient.users, 'completeOnboarding').mockResolvedValue({ demoRequested: false, demoStatus: 'skipped' })
    render(<OnboardingWizard serverSuggestions={suggestions} onClose={vi.fn()} />)
    const latitude = screen.getByRole('textbox', { name: 'Latitude' })

    await user.type(latitude, '1.500')

    expect(await screen.findByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: /continue/i })).toBeDisabled())

    await user.clear(latitude)
    await user.type(latitude, '52,5')
    await user.type(screen.getByRole('textbox', { name: 'Longitude' }), '13,25')
    await waitFor(() => expect(screen.getByRole('button', { name: /continue/i })).toBeEnabled())
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))
    await user.click(await screen.findByTestId('start-empty-card'))

    await waitFor(() => expect(updateLocation).toHaveBeenCalledWith({ latitude: 52.5, longitude: 13.25, radiusMeters: 100 }))
  })
})
