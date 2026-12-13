import { screen, waitForElementToBeRemoved } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { renderApp, warmUpRoute } from '../../test/render'

afterEach(() => {
  vi.restoreAllMocks()
})

describe('TariffPlansPage', () => {
  const mockPlans = [
    {
      id: 'plan-1',
      name: 'Standard Tariff',
      utilityType: 'Electricity',
      currency: 'PLN',
      mode: 'SimpleComponents',
      updatedAtUtc: new Date().toISOString(),
    },
  ]

  beforeAll(async () => {
    vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue(mockPlans)
    await warmUpRoute({ path: '/app/utility/tariffs' }, async (wait) => {
      await screen.findByText('Standard Tariff', {}, wait)
      await screen.findByRole('button', { name: /create plan/i }, wait)
    })
    vi.restoreAllMocks()
  })

  it('reopens the create dialog blank after a cancelled draft', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue(mockPlans)

    await renderApp({ path: '/app/utility/tariffs' })

    await user.click(await screen.findByRole('button', { name: /create plan/i }))
    await user.type(await screen.findByLabelText(/plan name/i), 'Draft I abandoned')
    await user.click(screen.getByRole('button', { name: /^cancel$/i }))
    await waitForElementToBeRemoved(() => screen.queryByRole('heading', { name: 'Create tariff plan' }))

    await user.click(screen.getByRole('button', { name: /create plan/i }))

    expect(await screen.findByRole('heading', { name: 'Create tariff plan' })).toBeInTheDocument()
    expect(screen.queryByDisplayValue('Draft I abandoned')).not.toBeInTheDocument()
  })

  it('renders a list of tariff plans', async () => {
    vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue(mockPlans)

    await renderApp({ path: '/app/utility/tariffs' })

    expect(await screen.findByText('Standard Tariff')).toBeInTheDocument()
    expect(screen.getByText('PLN')).toBeInTheDocument()
  })
})
