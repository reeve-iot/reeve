import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { TariffVariableDialog } from './TariffVariableDialog'
import { TariffComponentDialog } from './TariffComponentDialog'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import type {
  UtilityType,
  TariffPlanResponse,
  TariffVariableResponse,
  UtilityMeterResponse,
} from '../../../contracts/generated/dashboards'

const PLAN_ID = '11111111-1111-1111-1111-111111111111'
const MAIN_METER_ID = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
const WATER_METER_ID = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'

function meter(id: string, name: string, utilityType: UtilityType): UtilityMeterResponse {
  return {
    id,
    name,
    utilityType,
    sourceDeviceId: 'cccccccc-cccc-cccc-cccc-cccccccccccc',
    sourceProperty: 'energy',
    unit: 'kWh',
    measurementKind: 'CumulativeCounter',
    locationId: null,
    locationName: null,
    parentMeterId: null,
    includeInCalculations: true,
    description: null,
    createdAtUtc: null,
    updatedAtUtc: null,
  }
}

const METERS = [meter(MAIN_METER_ID, 'Main meter', 'Electricity'), meter(WATER_METER_ID, 'Garden tap', 'Water')]

function measuredVariable(mappingConfigJson: string | null): TariffVariableResponse {
  return {
    id: '22222222-2222-2222-2222-222222222222',
    tariffPlanId: PLAN_ID,
    name: 'usage_kwh',
    kind: 'MeasuredUsage',
    unit: 'kWh',
    constantValue: null,
    mappingConfigJson,
    rules: [],
  }
}

function renderDialog(initialData: TariffVariableResponse | null = null) {
  return render(
    <TariffVariableDialog
      open
      onClose={() => {}}
      planId={PLAN_ID}
      utilityType={'Electricity'}
      initialData={initialData}
    />,
  )
}

let upsert: ReturnType<typeof vi.fn>

beforeEach(() => {
  queryClient.clear()
  vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue(METERS)
  upsert = vi.fn().mockResolvedValue({})
  vi.spyOn(apiClient.utility.tariffs, 'upsertVariable').mockImplementation(upsert)
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('TariffVariableDialog value', () => {
  it.each(['1.1', '1,1'])('saves a typed %j as 1.1', async (typed) => {
    const user = setupUser()
    renderDialog()

    await user.type(screen.getByRole('textbox', { name: /variable name/i }), 'energy_rate')
    const value = screen.getByRole('textbox', { name: 'Value' })
    await user.clear(value)
    await user.type(value, typed)
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(upsert).toHaveBeenCalledTimes(1))
    expect(upsert.mock.calls[0][2]).toMatchObject({ kind: 'Constant', constantValue: 1.1 })
  })

  it('refuses to save a value that is not a number', async () => {
    const user = setupUser()
    renderDialog()

    await user.type(screen.getByRole('textbox', { name: /variable name/i }), 'energy_rate')
    const value = screen.getByRole('textbox', { name: 'Value' })
    await user.clear(value)
    await user.type(value, '0.8.5')

    expect(await screen.findByText('Enter a number, e.g. 1.5 or 1,5')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()
    expect(upsert).not.toHaveBeenCalled()
  })

  it('refuses to save a fixed value left empty', async () => {
    const user = setupUser()
    renderDialog()

    await user.type(screen.getByRole('textbox', { name: /variable name/i }), 'energy_rate')
    await user.clear(screen.getByRole('textbox', { name: 'Value' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Enter a value')).toBeInTheDocument()
    expect(upsert).not.toHaveBeenCalled()
  })

  it('does not hold a save on a value field the chosen kind hides', async () => {
    const user = setupUser()
    renderDialog()

    await user.type(screen.getByRole('textbox', { name: /variable name/i }), 'usage_kwh')
    await user.type(screen.getByRole('textbox', { name: 'Value' }), 'x')
    await user.click(screen.getByRole('combobox', { name: 'Variable kind' }))
    await user.click(await screen.findByRole('option', { name: 'Measured usage' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(upsert).toHaveBeenCalledTimes(1))
    expect(upsert.mock.calls[0][2]).toMatchObject({ kind: 'MeasuredUsage', constantValue: null })
  })

  it('still refuses unreadable value text after the kind is switched away and back', async () => {
    const user = setupUser()
    renderDialog()

    await user.type(screen.getByRole('textbox', { name: /variable name/i }), 'energy_rate')
    const value = screen.getByRole('textbox', { name: 'Value' })
    await user.clear(value)
    await user.type(value, '1.2.3')
    await user.click(screen.getByRole('combobox', { name: 'Variable kind' }))
    await user.click(await screen.findByRole('option', { name: 'Measured usage' }))
    await user.click(screen.getByRole('combobox', { name: 'Variable kind' }))
    await user.click(await screen.findByRole('option', { name: 'Fixed value' }))

    expect(await screen.findByText('Enter a number, e.g. 1.5 or 1,5')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled())
    expect(upsert).not.toHaveBeenCalled()
  })
})

describe('TariffVariableDialog measured usage', () => {
  it('maps the variable to a meter picked from a list, with no JSON to write', async () => {
    const user = setupUser()
    renderDialog()

    await user.type(screen.getByRole('textbox', { name: /variable name/i }), 'usage_kwh')
    await user.click(screen.getByRole('combobox', { name: 'Variable kind' }))
    await user.click(await screen.findByRole('option', { name: 'Measured usage' }))

    await user.click(screen.getByRole('combobox', { name: 'Meter' }))
    const options = within(await screen.findByRole('listbox'))
    expect(options.queryByRole('option', { name: 'Garden tap' })).not.toBeInTheDocument()
    await user.click(await options.findByRole('option', { name: 'Main meter' }))
    expect(screen.queryByRole('textbox', { name: /json/i })).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(upsert).toHaveBeenCalledTimes(1))
    expect(JSON.parse(upsert.mock.calls[0][2].mappingConfigJson)).toEqual({ meterId: MAIN_METER_ID })
  })

  it('opens a saved variable with its meter selected', async () => {
    renderDialog(measuredVariable(JSON.stringify({ meterId: MAIN_METER_ID })))

    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Meter' })).toHaveTextContent('Main meter'))
  })

  it('opens a saved variable with no mapping showing every meter in the Meter field', async () => {
    renderDialog(measuredVariable(null))

    await waitFor(() =>
      expect(screen.getByRole('combobox', { name: 'Meter' })).toHaveTextContent('Every meter in the report'),
    )
  })

  it('saves "every meter" as no mapping', async () => {
    const user = setupUser()
    renderDialog(measuredVariable(JSON.stringify({ meterId: MAIN_METER_ID })))

    await user.click(await screen.findByRole('combobox', { name: 'Meter' }))
    await user.click(await screen.findByRole('option', { name: 'Every meter in the report' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(upsert).toHaveBeenCalledTimes(1))
    expect(upsert.mock.calls[0][2].mappingConfigJson).toBeNull()
  })

  it('keeps a deleted meter selected instead of switching to every meter', async () => {
    const goneId = 'dddddddd-dddd-dddd-dddd-dddddddddddd'
    renderDialog(measuredVariable(JSON.stringify({ meterId: goneId })))

    await waitFor(() =>
      expect(screen.getByRole('combobox', { name: 'Meter' })).toHaveTextContent('A deleted meter'),
    )
  })

  it('says a hand-written mapping that names no meter counts as 0, and does not claim every meter', async () => {
    renderDialog(measuredVariable('{"meter":"main"}'))

    expect(await screen.findByText(/names no meter, so this variable counts as 0/i)).toBeInTheDocument()
    expect(screen.getByRole('combobox', { name: 'Meter' })).toHaveTextContent('Unreadable mapping')
  })

  it('finds the mapped meter whatever the case of its id', async () => {
    renderDialog(measuredVariable(JSON.stringify({ MeterId: MAIN_METER_ID.toUpperCase() })))

    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Meter' })).toHaveTextContent('Main meter'))
  })
})

describe('TariffComponentDialog', () => {
  const plan: TariffPlanResponse = {
    id: PLAN_ID,
    name: 'G11',
    utilityType: 'Electricity',
    currency: 'PLN',
    validFrom: null,
    validTo: null,
    billingPeriodStartDay: 1,
    mode: 'SimpleComponents',
    variables: [],
    formula: null,
    components: [],
  }

  it('says a per-unit component needs a measured-usage variable first', async () => {
    render(<TariffComponentDialog open onClose={() => {}} plan={plan} />)

    expect(await screen.findByText(/add them under variables first/i)).toBeInTheDocument()
    expect(screen.getByRole('combobox', { name: 'Component type' })).toHaveTextContent('Per unit used')
  })

  it('still refuses unreadable fixed-value text after the type is switched away and back', async () => {
    const upsertComponent = vi.fn().mockResolvedValue({})
    vi.spyOn(apiClient.utility.tariffs, 'upsertComponent').mockImplementation(upsertComponent)
    const user = setupUser()
    render(<TariffComponentDialog open onClose={() => {}} plan={plan} />)

    await user.type(screen.getByRole('textbox', { name: /component name/i }), 'subscription')
    const chooseType = async (name: string) => {
      await user.click(screen.getByRole('combobox', { name: 'Component type' }))
      await user.click(await screen.findByRole('option', { name }))
    }
    await chooseType('Fixed per month')
    const value = screen.getByRole('textbox', { name: 'Fixed value' })
    await user.clear(value)
    await user.type(value, '1.2.3')
    await chooseType('Per unit used')
    await chooseType('Fixed per month')

    expect(await screen.findByText('Enter a number, e.g. 1.5 or 1,5')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled())
    expect(upsertComponent).not.toHaveBeenCalled()
  })

  it('does not repeat the hint once the plan has a measured-usage and a rate variable', async () => {
    const rate: TariffVariableResponse = {
      ...measuredVariable(null),
      id: '33333333-3333-3333-3333-333333333333',
      name: 'energy_rate',
      kind: 'Constant',
      constantValue: 1.1,
    }
    render(
      <TariffComponentDialog open onClose={() => {}} plan={{ ...plan, variables: [measuredVariable(null), rate] }} />,
    )

    await screen.findByRole('heading', { name: 'Add component' })
    expect(screen.queryByText(/add them under variables first/i)).not.toBeInTheDocument()
  })
})
