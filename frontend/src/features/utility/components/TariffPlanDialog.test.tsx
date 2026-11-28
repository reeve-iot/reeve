import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { TariffPlanDialog } from './TariffPlanDialog'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import type { HomeResponse } from '../../../contracts/generated/home'

function home(currency: string | null): HomeResponse {
  return {
    id: 'cccccccc-3333-4333-8333-cccccccccccc',
    name: 'Home',
    latitude: 0,
    longitude: 0,
    radiusMeters: 100,
    timeZoneId: 'Etc/UTC',
    createdAtUtc: '2026-01-01T00:00:00Z',
    currency,
  }
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('TariffPlanDialog currency', () => {
  it("starts a new plan in the home's currency, even when the home was not loaded before", async () => {
    vi.spyOn(apiClient.home, 'get').mockResolvedValue(home('EUR'))

    render(<TariffPlanDialog open onClose={() => {}} onSave={() => {}} />)

    expect(await screen.findByRole('textbox', { name: 'Currency' })).toHaveValue('EUR')
  })

  it('leaves the currency empty, and required, when the home has none', async () => {
    vi.spyOn(apiClient.home, 'get').mockResolvedValue(home(null))
    const onSave = vi.fn()
    const user = setupUser()

    render(<TariffPlanDialog open onClose={() => {}} onSave={onSave} />)

    expect(await screen.findByRole('textbox', { name: 'Currency' })).toHaveValue('')
    await user.type(screen.getByRole('textbox', { name: 'Plan name' }), 'G11')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Enter the currency code, e.g. EUR')).toBeInTheDocument()
    await waitFor(() => expect(onSave).not.toHaveBeenCalled())
  })
})
