import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'
import { apiClient } from '../../../lib/api'
import { WidgetConfigDialog } from './WidgetConfigDialog'
import type { UtilityWidget } from '../types'

const PLAN_ID = '2825538d-fe8d-4872-9bb5-c55ee961f5b9'

const utilityWidget: UtilityWidget = {
  id: 'w1',
  type: 'utility',
  label: 'Utilities',
  utilityTypes: ['Electricity'],
  meterIds: null,
  tariffPlanId: null,
  granularity: 'Day',
  groupBy: 'UtilityType',
  displayMode: 'both',
  includeFixedCosts: true,
  periodMode: 'month',
  billingCycleDay: 1,
  currency: 'PLN',
  showProjection: true,
  showComparison: true,
  multiMeter: false,
  budgetLimit: null,
}

const plans = [
  { id: PLAN_ID, name: 'energa', utilityType: 'Electricity', currency: 'PLN', mode: 'AdvancedFormula', updatedAtUtc: '2026-08-12T00:00:00Z' },
  { id: '11111111-1111-1111-1111-111111111111', name: 'gaz', utilityType: 'Gas', currency: 'PLN', mode: 'SimpleComponents', updatedAtUtc: '2026-08-12T00:00:00Z' },
]

beforeEach(() => {
  queryClient.clear()
  vi.restoreAllMocks()
  vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue(plans as never)
})

describe('WidgetConfigDialog — utility widget', () => {
  it('offers the tariff plans as a choice', async () => {
    const user = setupUser()
    render(<WidgetConfigDialog open widget={utilityWidget} onClose={() => {}} onSave={() => {}} />)

    await user.click(await screen.findByLabelText(/tariff plan/i))

    const listbox = within(await screen.findByRole('listbox'))
    expect(listbox.getByRole('option', { name: /energa/i })).toBeInTheDocument()
    expect(listbox.getByRole('option', { name: /gaz/i })).toBeInTheDocument()
  })

  it('stores the picked plan so the cost column has something to price with', async () => {
    const user = setupUser()
    const onSave = vi.fn()
    render(<WidgetConfigDialog open widget={utilityWidget} onClose={() => {}} onSave={onSave} />)

    await user.click(await screen.findByLabelText(/tariff plan/i))
    await user.click(await screen.findByRole('option', { name: /energa/i }))
    await user.click(screen.getByRole('button', { name: /save changes/i }))

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    expect(onSave.mock.calls[0][0]).toMatchObject({ tariffPlanId: PLAN_ID })
  })

  it('can be cleared back to no plan', async () => {
    const user = setupUser()
    const onSave = vi.fn()
    render(
      <WidgetConfigDialog open widget={{ ...utilityWidget, tariffPlanId: PLAN_ID }} onClose={() => {}} onSave={onSave} />,
    )

    await user.click(await screen.findByLabelText(/tariff plan/i))
    await user.click(await screen.findByRole('option', { name: /none/i }))
    await user.click(screen.getByRole('button', { name: /save changes/i }))

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    expect(onSave.mock.calls[0][0].tariffPlanId).toBeNull()
  })

  it("says an empty currency follows the tariff's and saves no override", async () => {
    const user = setupUser()
    const onSave = vi.fn()
    render(
      <WidgetConfigDialog
        open
        widget={{ ...utilityWidget, tariffPlanId: PLAN_ID, currency: 'EUR' }}
        onClose={() => {}}
        onSave={onSave}
      />,
    )

    await user.clear(await screen.findByRole('textbox', { name: /currency code/i }))
    expect(await screen.findByText("Empty shows the tariff's currency, PLN.")).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /save changes/i }))

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    expect(onSave.mock.calls[0][0].currency).toBeUndefined()
  })

  it('says the USD default is not applied over a PLN tariff', async () => {
    render(
      <WidgetConfigDialog
        open
        widget={{ ...utilityWidget, tariffPlanId: PLAN_ID, currency: 'USD' }}
        onClose={() => {}}
        onSave={() => {}}
      />,
    )

    expect(await screen.findByText(/not applied: amounts are in PLN/i)).toBeInTheDocument()
  })

  it('refuses to save a budget limit that is not a number', async () => {
    const user = setupUser()
    const onSave = vi.fn()
    render(<WidgetConfigDialog open widget={utilityWidget} onClose={() => {}} onSave={onSave} />)

    await user.type(await screen.findByRole('textbox', { name: /budget limit/i }), '12,5,0')

    expect(screen.getByText('Enter a number, e.g. 1.5 or 1,5')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /save changes/i })).toBeDisabled()
  })

  it('refuses to save a negative budget limit', async () => {
    const user = setupUser()
    render(<WidgetConfigDialog open widget={utilityWidget} onClose={() => {}} onSave={vi.fn()} />)

    await user.type(await screen.findByRole('textbox', { name: /budget limit/i }), '-5')

    expect(screen.getByText('Must be at least 0')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: /save changes/i })).toBeDisabled())
  })

  it('saves a budget limit typed with a decimal comma', async () => {
    const user = setupUser()
    const onSave = vi.fn()
    render(<WidgetConfigDialog open widget={utilityWidget} onClose={() => {}} onSave={onSave} />)

    await user.type(await screen.findByRole('textbox', { name: /budget limit/i }), '250,5')
    await user.click(screen.getByRole('button', { name: /save changes/i }))

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    expect(onSave.mock.calls[0][0].budgetLimit).toBe(250.5)
  })
})
