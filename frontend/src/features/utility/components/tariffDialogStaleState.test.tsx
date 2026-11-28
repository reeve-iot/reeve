import { screen, waitFor, waitForElementToBeRemoved } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { TariffVariablesList } from './TariffVariablesList'
import { TariffComponentsEditor } from './TariffComponentsEditor'
import { ScheduledRulesDialog } from './ScheduledRulesDialog'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import type { TariffPlanResponse, TariffVariableResponse } from '../../../contracts/generated/dashboards'

const PLAN_ID = '11111111-1111-1111-1111-111111111111'

const CONSTANT_VARIABLE: TariffVariableResponse = {
  id: '22222222-2222-2222-2222-222222222222',
  tariffPlanId: PLAN_ID,
  name: 'energy_rate',
  kind: 'Constant',
  unit: 'PLN/kWh',
  value: 0.75,
  mappingConfigJson: null,
  rules: [],
}

const SCHEDULED_VARIABLE: TariffVariableResponse = {
  id: '33333333-3333-3333-3333-333333333333',
  tariffPlanId: PLAN_ID,
  name: 'night_factor',
  kind: 'ScheduledCoefficient',
  unit: null,
  value: 1,
  mappingConfigJson: null,
  rules: [
    {
      id: '44444444-4444-4444-4444-444444444444',
      tariffVariableId: '33333333-3333-3333-3333-333333333333',
      priority: 7,
      daysOfWeek: 0,
      startTime: '22:00:00',
      endTime: '06:00:00',
      value: 0.6,
      validFrom: null,
      validTo: null,
    },
  ],
}

const PLAN: TariffPlanResponse = {
  id: PLAN_ID,
  name: 'Standard Tariff',
  utilityType: 'Electricity',
  currency: 'PLN',
  validFrom: null,
  validTo: null,
  billingPeriodStartDay: 1,
  mode: 'SimpleComponents',
  variables: [CONSTANT_VARIABLE, SCHEDULED_VARIABLE],
  formula: null,
  components: [
    {
      id: '55555555-5555-5555-5555-555555555555',
      tariffPlanId: PLAN_ID,
      name: 'Energy charge',
      componentType: 'PerUsage',
      usageVariableName: 'usage',
      rateVariableName: 'energy_rate',
      fixedValue: null,
      unit: 'kWh',
    },
  ],
}

async function cancelDialog(user: ReturnType<typeof setupUser>, title: string) {
  await user.click(screen.getByRole('button', { name: /^cancel$/i }))
  await waitForElementToBeRemoved(() => screen.queryByRole('heading', { name: title }))
}

beforeEach(() => {
  queryClient.clear()
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('TariffVariableDialog opened from the variables list', () => {
  it('shows the clicked variable after the add dialog has already been opened', async () => {
    const user = setupUser()
    render(<TariffVariablesList plan={PLAN} />)

    await user.click(screen.getByRole('button', { name: /add variable/i }))
    expect(await screen.findByRole('heading', { name: 'Add variable' })).toBeInTheDocument()
    await cancelDialog(user, 'Add variable')

    await user.click(screen.getByRole('button', { name: `Edit variable ${CONSTANT_VARIABLE.name}` }))

    expect(await screen.findByRole('heading', { name: 'Edit variable' })).toBeInTheDocument()
    expect(await screen.findByDisplayValue('energy_rate')).toBeInTheDocument()
    expect(screen.getByDisplayValue('PLN/kWh')).toBeInTheDocument()
  })

  it('shows a blank form when Add follows an Edit', async () => {
    const user = setupUser()
    render(<TariffVariablesList plan={PLAN} />)

    await user.click(screen.getByRole('button', { name: `Edit variable ${CONSTANT_VARIABLE.name}` }))
    await screen.findByDisplayValue('energy_rate')
    await cancelDialog(user, 'Edit variable')

    await user.click(screen.getByRole('button', { name: /add variable/i }))

    expect(await screen.findByRole('heading', { name: 'Add variable' })).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByDisplayValue('energy_rate')).not.toBeInTheDocument())
  })
})

describe('TariffComponentDialog opened from the components editor', () => {
  it('shows the clicked component after the add dialog has already been opened', async () => {
    const user = setupUser()
    render(<TariffComponentsEditor plan={PLAN} />)

    await user.click(screen.getByRole('button', { name: /add component/i }))
    expect(await screen.findByRole('heading', { name: 'Add component' })).toBeInTheDocument()
    await cancelDialog(user, 'Add component')

    await user.click(screen.getByRole('button', { name: 'Edit component Energy charge' }))

    expect(await screen.findByRole('heading', { name: 'Edit component' })).toBeInTheDocument()
    expect(await screen.findByDisplayValue('Energy charge')).toBeInTheDocument()
  })
})

describe('ScheduledRuleDialog opened from the rules dialog', () => {
  it('shows the clicked rule after the add dialog has already been opened', async () => {
    const user = setupUser()
    render(
      <ScheduledRulesDialog open onClose={vi.fn()} planId={PLAN_ID} variable={SCHEDULED_VARIABLE} />,
    )

    await user.click(screen.getByRole('button', { name: /add rule/i }))
    expect(await screen.findByRole('heading', { name: 'Add rule' })).toBeInTheDocument()
    await cancelDialog(user, 'Add rule')

    await user.click(screen.getByRole('button', { name: 'Edit rule with priority 7' }))

    expect(await screen.findByRole('heading', { name: 'Edit rule' })).toBeInTheDocument()
    expect(await screen.findByDisplayValue('22:00:00')).toBeInTheDocument()
    expect(screen.getByDisplayValue('06:00:00')).toBeInTheDocument()
    expect(screen.getByLabelText('Priority')).toHaveValue(7)
  })
})
