import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { UtilityMeterDialog } from './UtilityMeterDialog'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import type { AvailableMeterPropertyResponse } from '../../../contracts/generated/dashboards'

const KITCHEN_ROOM_ID = '11111111-1111-1111-1111-111111111111'
const GARAGE_ROOM_ID = '22222222-2222-2222-2222-222222222222'
const PLUG_DEVICE_ID = '33333333-3333-3333-3333-333333333333'
const WATER_DEVICE_ID = '44444444-4444-4444-4444-444444444444'

function property(overrides: Partial<AvailableMeterPropertyResponse>): AvailableMeterPropertyResponse {
  return {
    deviceId: PLUG_DEVICE_ID,
    deviceFriendlyName: 'Kitchen Plug',
    propertyName: 'energy',
    displayName: 'Energy',
    unit: 'watt_hour',
    roomId: KITCHEN_ROOM_ID,
    roomName: 'Kitchen',
    matchingUtilityTypes: ['Electricity', 'Heat'],
    suggestedMeasurementKind: 'CumulativeCounter',
    ...overrides,
  }
}

const ENERGY = property({})
const POWER = property({
  propertyName: 'power',
  displayName: 'Power',
  unit: 'watt',
  suggestedMeasurementKind: 'InstantaneousPower',
})
const WATER = property({
  deviceId: WATER_DEVICE_ID,
  deviceFriendlyName: 'Water Meter',
  propertyName: 'water_consumed',
  displayName: 'Water consumed',
  unit: 'm³',
  roomId: GARAGE_ROOM_ID,
  roomName: 'Garage',
  matchingUtilityTypes: ['Water', 'Gas', 'Sewage'],
})
const BATTERY = property({
  propertyName: 'battery',
  displayName: 'Battery',
  unit: 'percent',
  matchingUtilityTypes: [],
  suggestedMeasurementKind: null,
})
const BARE_COUNTER = property({
  deviceId: '66666666-6666-6666-6666-666666666666',
  deviceFriendlyName: 'Pulse Counter',
  propertyName: 'meter_reading',
  displayName: 'Meter reading',
  unit: null,
  roomId: null,
  roomName: null,
  matchingUtilityTypes: ['Electricity', 'Gas', 'Water', 'Sewage', 'Heat'],
  suggestedMeasurementKind: null,
})

function renderDialog(props: Partial<Parameters<typeof UtilityMeterDialog>[0]> = {}) {
  const onSave = vi.fn()
  render(<UtilityMeterDialog open onClose={vi.fn()} onSave={onSave} {...props} />)
  return { onSave }
}

async function openPicker(user: ReturnType<typeof setupUser>, label: RegExp) {
  const input = await screen.findByLabelText(label)
  await user.click(input)
  return input
}

beforeEach(() => {
  queryClient.clear()
  vi.spyOn(apiClient.utility.meters, 'getAvailableProperties').mockResolvedValue([
    ENERGY,
    POWER,
    WATER,
    BATTERY,
    BARE_COUNTER,
  ])
  vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue([])
  vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([
    { id: KITCHEN_ROOM_ID, name: 'Kitchen', homeId: 'home-1', sortOrder: 0, icon: null },
    { id: GARAGE_ROOM_ID, name: 'Garage', homeId: 'home-1', sortOrder: 1, icon: null },
  ] as never)
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('source property filtering', () => {
  it('offers only properties that can meter the selected utility type', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)

    const options = await screen.findAllByRole('option')
    const labels = options.map((option) => option.textContent)
    expect(labels.some((label) => label?.includes('Energy'))).toBe(true)
    expect(labels.some((label) => label?.includes('Power'))).toBe(true)
    expect(labels.some((label) => label?.includes('Water consumed'))).toBe(false)
    expect(labels.some((label) => label?.includes('Battery'))).toBe(false)
  })

  it('swaps the offered properties when the utility type changes', async () => {
    const user = setupUser()
    renderDialog()

    await user.click(await screen.findByLabelText(/utility type/i))
    await user.click(await screen.findByRole('option', { name: 'Water' }))

    await openPicker(user, /source property/i)

    const labels = (await screen.findAllByRole('option')).map((option) => option.textContent)
    expect(labels.some((label) => label?.includes('Water consumed'))).toBe(true)
    expect(labels.some((label) => label?.includes('Energy'))).toBe(false)
  })

  it('clears a picked source that the new utility type cannot meter', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))
    expect(await screen.findByDisplayValue(/Kitchen Plug — Energy/)).toBeInTheDocument()

    await user.click(screen.getByLabelText(/utility type/i))
    await user.click(await screen.findByRole('option', { name: 'Water' }))

    await waitFor(() => {
      expect(screen.queryByDisplayValue(/Kitchen Plug — Energy/)).not.toBeInTheDocument()
    })
  })
})

describe('unit', () => {
  it('fills the unit from the picked property, folding it into a spelling the backend converts', async () => {
    const user = setupUser()
    renderDialog()

    await user.click(await screen.findByLabelText(/utility type/i))
    await user.click(await screen.findByRole('option', { name: 'Water' }))
    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Water consumed/ }))

    await waitFor(() => expect(screen.getByLabelText(/^unit$/i)).toHaveValue('m3'))
  })

  it('offers the units that fit the utility type', async () => {
    const user = setupUser()
    renderDialog()

    await user.click(await screen.findByLabelText(/^unit$/i))

    const listbox = within(await screen.findByRole('listbox'))
    expect(listbox.getByText('kWh')).toBeInTheDocument()
    expect(listbox.queryByText('m3')).not.toBeInTheDocument()
  })

  it('warns when a hand-typed unit cannot be converted', async () => {
    const user = setupUser()
    renderDialog()

    await user.type(await screen.findByLabelText(/^unit$/i), 'BTU')

    expect(await screen.findByText(/cannot convert "BTU"/i)).toBeInTheDocument()
  })

  it('warns that a non-watt instantaneous meter would report zero', async () => {
    const user = setupUser()
    renderDialog()

    await user.type(await screen.findByLabelText(/^unit$/i), 'kWh')
    await user.click(screen.getByLabelText('Measurement kind'))
    await user.click(await screen.findByRole('option', { name: /current power draw/i }))

    expect(await screen.findByText(/will report 0/i)).toBeInTheDocument()
  })

  it('says nothing about a unit the backend converts', async () => {
    const user = setupUser()
    renderDialog()

    await user.type(await screen.findByLabelText(/^unit$/i), 'kWh')

    expect(screen.queryByText(/cannot convert/i)).not.toBeInTheDocument()
  })

  it('warns when the chosen unit disagrees in scale with the sensor’s own unit', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))
    await waitFor(() => expect(screen.getByRole('combobox', { name: /^unit$/i })).toHaveValue('Wh'))

    await user.clear(screen.getByRole('combobox', { name: /^unit$/i }))
    await user.type(screen.getByRole('combobox', { name: /^unit$/i }), 'kWh')

    expect(await screen.findByText(/1000× too high/i)).toBeInTheDocument()
    expect(screen.getByText(/reports "watt_hour"/i)).toBeInTheDocument()
  })

  it('confirms a unit that agrees with the sensor instead of leaving the line blank', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))

    expect(await screen.findByText(/usage is reported in kWh/i)).toBeInTheDocument()
  })

  it('auto-fills a unit that is actually one of the offered options', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))
    await waitFor(() => expect(screen.getByRole('combobox', { name: /^unit$/i })).toHaveValue('Wh'))

    await user.click(screen.getByRole('combobox', { name: /^unit$/i }))
    const listbox = within(await screen.findByRole('listbox'))
    expect(listbox.getByText('Wh')).toBeInTheDocument()
  })

  it('auto-fills the offered watt spelling for a power sensor', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Power/ }))

    await waitFor(() => expect(screen.getByRole('combobox', { name: /^unit$/i })).toHaveValue('W'))
  })

  it('explains each offered unit in terms of the hardware that reports it', async () => {
    const user = setupUser()
    renderDialog()

    await user.click(await screen.findByLabelText(/^unit$/i))

    const listbox = within(await screen.findByRole('listbox'))
    expect(listbox.getByText(/what smart plugs and outlets normally report/i)).toBeInTheDocument()
    expect(listbox.getByText(/what a household electricity meter reads/i)).toBeInTheDocument()
  })

  it('folds a hand-typed superscript cubic metre into the convertible spelling', async () => {
    const user = setupUser()
    renderDialog()

    await user.click(await screen.findByLabelText(/utility type/i))
    await user.click(await screen.findByRole('option', { name: 'Water' }))
    await user.type(await screen.findByLabelText(/^unit$/i), 'm³')

    await waitFor(() => expect(screen.getByRole('combobox', { name: /^unit$/i })).toHaveValue('m3'))
    expect(screen.queryByText(/cannot convert/i)).not.toBeInTheDocument()
  })
})

describe('measurement kind', () => {
  it('describes each kind in plain language instead of the enum name', async () => {
    const user = setupUser()
    renderDialog()

    expect(await screen.findByLabelText(/what do the measurement kinds mean/i)).toBeInTheDocument()
    await user.click(await screen.findByLabelText('Measurement kind'))

    const listbox = within(await screen.findByRole('listbox'))
    expect(listbox.getByText(/total counter/i)).toBeInTheDocument()
    expect(listbox.getByText(/usage per report/i)).toBeInTheDocument()
    expect(listbox.getByText(/current power draw/i)).toBeInTheDocument()
    expect(listbox.queryByText('CumulativeCounter')).not.toBeInTheDocument()
    expect(listbox.getByText(/difference between the first and last reading/i)).toBeInTheDocument()
  })

  it('follows the picked property, so a power sensor is not metered as a counter', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Power/ }))

    expect(await screen.findByText(/integrating power over time/i)).toBeInTheDocument()
  })

  it('does not offer current power draw for a volume utility', async () => {
    const user = setupUser()
    renderDialog()

    await user.click(await screen.findByLabelText(/utility type/i))
    await user.click(await screen.findByRole('option', { name: 'Water' }))
    await user.click(await screen.findByLabelText('Measurement kind'))

    const listbox = within(await screen.findByRole('listbox'))
    expect(listbox.getByText(/total counter/i)).toBeInTheDocument()
    expect(listbox.queryByText(/current power draw/i)).not.toBeInTheDocument()
  })

  it('drops a selected current-power-draw kind when the utility becomes a volume one', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Power/ }))
    expect(await screen.findByText(/integrating power over time/i)).toBeInTheDocument()

    await user.click(await screen.findByLabelText(/utility type/i))
    await user.click(await screen.findByRole('option', { name: 'Water' }))

    await waitFor(() => expect(screen.queryByText(/integrating power over time/i)).not.toBeInTheDocument())
    expect(screen.getByText(/difference between the first and last reading/i)).toBeInTheDocument()
  })
})

describe('location', () => {
  it('fills in the source device room, and says where the value came from', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))

    expect(await screen.findByText(/from the source device's room/i)).toBeInTheDocument()
    expect(within(screen.getByLabelText(/location \(room\)/i).parentElement!).getByText('Kitchen')).toBeInTheDocument()
  })

  it('keeps a location the user chose, even when a later property suggests another room', async () => {
    const user = setupUser()
    renderDialog()

    await user.click(await screen.findByLabelText(/location \(room\)/i))
    await user.click(await screen.findByRole('option', { name: 'Garage' }))

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))

    expect(
      within(screen.getByLabelText(/location \(room\)/i).parentElement!).getByText('Garage'),
    ).toBeInTheDocument()
  })
})

describe('the submitted payload', () => {
  async function fillNameAndSave(user: ReturnType<typeof setupUser>) {
    await user.type(screen.getByLabelText(/meter name/i), 'My Meter')
    await user.click(screen.getByRole('button', { name: /^save$/i }))
  }

  it('sends the picked property, its unit and its room', async () => {
    const user = setupUser()
    const { onSave } = renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))
    await fillNameAndSave(user)

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    expect(onSave.mock.calls[0][0]).toMatchObject({
      name: 'My Meter',
      utilityType: 'Electricity',
      sourceDeviceId: PLUG_DEVICE_ID,
      sourceProperty: 'energy',
      unit: 'Wh',
      measurementKind: 'CumulativeCounter',
      locationId: KITCHEN_ROOM_ID,
    })
  })

  it('leaves the unit empty for a property that reports none, rather than inventing one', async () => {
    const user = setupUser()
    const { onSave } = renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Meter reading/ }))

    expect(screen.getByLabelText(/^unit$/i)).toHaveValue('')
    await fillNameAndSave(user)
    expect(onSave).not.toHaveBeenCalled()

    await user.type(screen.getByLabelText(/^unit$/i), 'kWh')
    await user.click(screen.getByRole('button', { name: /^save$/i }))

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    expect(onSave.mock.calls[0][0]).toMatchObject({ sourceProperty: 'meter_reading', unit: 'kWh' })
  })

  it('clears the auto-filled room when the next property has no room', async () => {
    const user = setupUser()
    const { onSave } = renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))
    await waitFor(() =>
      expect(within(screen.getByLabelText(/location \(room\)/i).parentElement!).getByText('Kitchen')).toBeInTheDocument(),
    )

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Meter reading/ }))
    await fillNameAndSave(user)

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    expect(onSave.mock.calls[0][0].locationId).toBeNull()
  })

  it('keeps a room the user chose, whatever the next property says', async () => {
    const user = setupUser()
    const { onSave } = renderDialog()

    await user.click(await screen.findByLabelText(/location \(room\)/i))
    await user.click(await screen.findByRole('option', { name: 'Garage' }))
    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))
    await fillNameAndSave(user)

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    expect(onSave.mock.calls[0][0].locationId).toBe(GARAGE_ROOM_ID)
  })
})

describe('validation feedback', () => {
  it('clears a stale required-field error once a property is picked', async () => {
    const user = setupUser()
    renderDialog()

    await user.type(await screen.findByLabelText(/meter name/i), 'My Meter')
    await user.click(screen.getByRole('button', { name: /^save$/i }))
    expect((await screen.findAllByText(/invalid|required/i)).length).toBeGreaterThan(0)

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))

    await waitFor(() => {
      expect(screen.getByLabelText('Source property')).toHaveAttribute('aria-invalid', 'false')
    })
  })

  it('warns about a wrong-quantity unit left behind by a utility-type switch', async () => {
    const user = setupUser()
    renderDialog()

    await openPicker(user, /source property/i)
    await user.click(await screen.findByRole('option', { name: /Energy/ }))
    await waitFor(() => expect(screen.getByRole('combobox', { name: /^unit$/i })).toHaveValue('Wh'))

    await user.click(screen.getByLabelText(/utility type/i))
    await user.click(await screen.findByRole('option', { name: 'Water' }))

    expect(await screen.findByText(/measures energy, not volume/i)).toBeInTheDocument()
  })

  it('describes the unit helper text to assistive tech', async () => {
    const user = setupUser()
    renderDialog()

    const unit = await screen.findByLabelText(/^unit$/i)
    await user.type(unit, 'BTU')

    const describedBy = unit.getAttribute('aria-describedby')
    expect(describedBy).toBeTruthy()
    expect(document.getElementById(describedBy!)).toHaveTextContent(/cannot convert "BTU"/i)
  })
})

describe('editing an existing meter', () => {
  const existing = {
    id: '55555555-5555-5555-5555-555555555555',
    name: 'Main Electricity',
    utilityType: 'Electricity' as const,
    sourceDeviceId: PLUG_DEVICE_ID,
    sourceProperty: 'energy',
    unit: 'kWh',
    measurementKind: 'DeltaUsage' as const,
    locationId: GARAGE_ROOM_ID,
    locationName: 'Garage',
    parentMeterId: null,
    includeInCalculations: true,
    description: null,
    createdAtUtc: new Date().toISOString(),
    updatedAtUtc: new Date().toISOString(),
  }

  it('does not rewrite a saved kind the current utility no longer offers', async () => {
    const onSave = vi.fn()
    render(
      <UtilityMeterDialog
        open
        onClose={vi.fn()}
        onSave={onSave}
        initialData={{ ...existing, utilityType: 'Water' as const, measurementKind: 'InstantaneousPower' as const }}
      />,
    )

    expect(await screen.findByText(/integrating power over time/i)).toBeInTheDocument()
    await waitFor(() => expect(screen.getByText(/integrating power over time/i)).toBeInTheDocument())
  })

  it('keeps a saved alias unit in the dropdown when editing an older meter', async () => {
    const user = setupUser()
    renderDialog({ initialData: { ...existing, unit: 'watt_hour' } })

    await waitFor(() => expect(screen.getByRole('combobox', { name: /^unit$/i })).toHaveValue('watt_hour'))
    await user.click(screen.getByRole('combobox', { name: /^unit$/i }))

    const listbox = within(await screen.findByRole('listbox'))
    expect(listbox.getByText('watt_hour')).toBeInTheDocument()
    expect(listbox.getByText('Wh')).toBeInTheDocument()
  })

  it('loads the meter that was opened for editing', async () => {
    renderDialog({ initialData: existing })

    expect(await screen.findByDisplayValue('Main Electricity')).toBeInTheDocument()
    expect(screen.getByLabelText(/^unit$/i)).toHaveValue('kWh')
    expect(await screen.findByDisplayValue(/Kitchen Plug — Energy/)).toBeInTheDocument()
  })

  it('does not overwrite the saved location with the source device room', async () => {
    renderDialog({ initialData: existing })

    await screen.findByDisplayValue('Main Electricity')

    await waitFor(() =>
      expect(
        within(screen.getByLabelText(/location \(room\)/i).parentElement!).getByText('Garage'),
      ).toBeInTheDocument(),
    )
    expect(screen.queryByText(/from the source device's room/i)).not.toBeInTheDocument()
  })
})
