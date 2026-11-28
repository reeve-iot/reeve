import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { FormulaPreview } from './FormulaPreview'
import { apiClient } from '../../../lib/api'
import { render } from '../../../test/render'
import type { TariffPlanResponse } from '../../../contracts/generated/dashboards'

const PLAN_ID = '2825538d-fe8d-4872-9bb5-c55ee961f5b9'

function variable(name: string, kind: string, constantValue: number | null, unit: string | null = null) {
  return {
    id: `00000000-0000-4000-8000-${name.length.toString().padStart(12, '0')}`,
    tariffPlanId: PLAN_ID,
    name,
    kind,
    unit,
    constantValue,
    mappingConfigJson: null,
    rules: [],
  }
}

const PLAN = {
  id: PLAN_ID,
  name: 'energa',
  utilityType: 'Electricity',
  currency: 'PLN',
  validFrom: null,
  validTo: null,
  billingPeriodStartDay: 1,
  mode: 'AdvancedFormula',
  variables: [
    variable('usage_kwh', 'MeasuredUsage', null, 'kWh'),
    variable('energia_czynna', 'Constant', 0.62, 'zl/kWh'),
    variable('vat', 'Constant', 1.23, 'x'),
    variable('days_in_period', 'BillingPeriodValue', null, 'dni'),
  ],
  formula: {
    id: '39e3af63-29a8-4bc4-823c-a550fa3fe1c5',
    tariffPlanId: PLAN_ID,
    variableCostExpression: 'usage_kwh * energia_czynna * vat',
    fixedCostExpression: 'days_in_period * 0',
  },
  components: [],
  createdAtUtc: '2026-08-06T12:58:18.745306+00:00',
  updatedAtUtc: '2026-08-06T12:58:18.745306+00:00',
} as unknown as TariffPlanResponse

beforeEach(() => {
  vi.restoreAllMocks()
})

describe('FormulaPreview', () => {
  it('sends the rates it is showing, without the user retyping them', async () => {
    const user = setupUser()
    const manual = vi
      .spyOn(apiClient.utility.preview, 'manual')
      .mockResolvedValue({ variableCost: 76.26, fixedCost: 0, totalCost: 76.26, errorMessage: null })

    render(<FormulaPreview plan={PLAN} />)

    await user.click(await screen.findByRole('button', { name: /calculate/i }))

    await waitFor(() => expect(manual).toHaveBeenCalledTimes(1))
    expect(manual.mock.calls[0][0].variableValues).toMatchObject({
      energia_czynna: 0.62,
      vat: 1.23,
    })
  })

  it('sends a zero for variables that carry no constant', async () => {
    const user = setupUser()
    const manual = vi
      .spyOn(apiClient.utility.preview, 'manual')
      .mockResolvedValue({ variableCost: 0, fixedCost: 0, totalCost: 0, errorMessage: null })

    render(<FormulaPreview plan={PLAN} />)
    await user.click(await screen.findByRole('button', { name: /calculate/i }))

    await waitFor(() => expect(manual).toHaveBeenCalledTimes(1))
    const sent = manual.mock.calls[0][0].variableValues
    expect(sent).toHaveProperty('usage_kwh', 0)
    expect(sent).toHaveProperty('days_in_period', 0)
  })

  it('prefers a value the user typed over the stored constant', async () => {
    const user = setupUser()
    const manual = vi
      .spyOn(apiClient.utility.preview, 'manual')
      .mockResolvedValue({ variableCost: 1, fixedCost: 0, totalCost: 1, errorMessage: null })

    render(<FormulaPreview plan={PLAN} />)

    const usage = await screen.findByLabelText(/^usage_kwh/)
    await user.clear(usage)
    await user.type(usage, '100')
    await user.click(screen.getByRole('button', { name: /calculate/i }))

    await waitFor(() => expect(manual).toHaveBeenCalledTimes(1))
    expect(manual.mock.calls[0][0].variableValues).toMatchObject({ usage_kwh: 100, energia_czynna: 0.62 })
  })

  it('keeps a cleared per-window usage empty and says why Calculate is off', async () => {
    const user = setupUser()
    const rule = {
      id: '00000000-0000-4000-8000-0000000000aa',
      tariffVariableId: '00000000-0000-4000-8000-0000000000bb',
      priority: 0,
      daysOfWeek: 127,
      startTime: '06:00',
      endTime: '13:00',
      value: 1,
      validFrom: null,
      validTo: null,
    }
    const scheduled = { ...variable('g12_rate', 'ScheduledCoefficient', 0.5), rules: [rule] }
    render(<FormulaPreview plan={{ ...PLAN, variables: [...PLAN.variables, scheduled] } as TariffPlanResponse} />)

    const window = await screen.findByLabelText(/^06:00 - 13:00/)
    expect(window).toHaveValue('0')
    await user.clear(window)

    expect(window).toHaveValue('')
    expect(screen.getByText('Enter a value')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /calculate/i })).toBeDisabled()
  })

  it('says why Calculate is off while the plan has no formula', async () => {
    render(<FormulaPreview plan={{ ...PLAN, formula: null }} />)

    expect(await screen.findByText(/has no formula yet/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /calculate/i })).toBeDisabled()
  })

  it('turns Calculate off while a value is not a number', async () => {
    const user = setupUser()
    render(<FormulaPreview plan={PLAN} />)

    const usage = await screen.findByLabelText(/^usage_kwh/)
    await user.clear(usage)
    await user.type(usage, '1.2.3')

    expect(screen.getByRole('button', { name: /calculate/i })).toBeDisabled()
  })
})
