import { act, fireEvent, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { ApiError } from '../../lib/apiErrors'
import { findingEditorRoute } from '../alerts/findingLinks'
import { renderApp, warmUpRoute } from '../../test/render'

afterEach(() => {
  vi.restoreAllMocks()
})

describe('UtilityMetersPage', () => {
  const mockMeters = [
    {
      id: 'meter-1',
      name: 'Main Electricity',
      utilityType: 'Electricity',
      unit: 'kWh',
      measurementKind: 'CumulativeCounter',
      locationId: null,
      locationName: null,
      includeInCalculations: true,
      description: 'Main meter',
      sourceDeviceId: 'dev-1',
      sourceProperty: 'energy',
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      sourceDeviceAvailable: true,
      measuresWholeSupply: false,
    },
  ]

  beforeAll(async () => {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue(mockMeters)
    await warmUpRoute({ path: '/app/utility/meters' }, (wait) => screen.findByText('Main Electricity', {}, wait))
    vi.restoreAllMocks()
  })

  it('renders a list of meters', async () => {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue(mockMeters)

    await renderApp({ path: '/app/utility/meters' })

    expect(await screen.findByText('Main Electricity')).toBeInTheDocument()
    expect(screen.getByText('kWh')).toBeInTheDocument()
  })

  it('shows a sub-meter under its parent meter', async () => {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue([
      { ...mockMeters[0], id: 'meter-child', name: 'Coffee plug', parentMeterId: mockMeters[0].id },
      ...mockMeters,
    ])

    await renderApp({ path: '/app/utility/meters' })

    await screen.findByText('Coffee plug')
    const rows = screen.getAllByTestId('utility-meter-row')
    expect(rows.map((row) => row.textContent?.includes('Coffee plug'))).toEqual([false, true])
    expect(within(rows[1]).getByText(`Sub-meter of ${mockMeters[0].name}`)).toBeInTheDocument()
  })

  it('marks a meter whose source device is unavailable, and only that meter', async () => {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue([
      ...mockMeters,
      { ...mockMeters[0], id: 'meter-2', name: 'Garage', sourceDeviceId: 'dev-2', sourceDeviceAvailable: false },
    ])

    await renderApp({ path: '/app/utility/meters' })

    const garage = (await screen.findByText('Garage')).closest('tr')
    const main = screen.getByText('Main Electricity').closest('tr')
    expect(garage).not.toBeNull()
    expect(main).not.toBeNull()
    expect(within(garage as HTMLElement).getByText('Source unavailable')).toBeInTheDocument()
    expect(within(main as HTMLElement).queryByText('Source unavailable')).not.toBeInTheDocument()
  })

  it('opens add meter dialog', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.utility.meters, 'getAvailableProperties').mockResolvedValue([])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/utility/meters' })

    const addButton = await screen.findByRole('button', { name: /add meter/i })
    await user.click(addButton)

    expect(screen.getByText('Add utility meter')).toBeInTheDocument()
  })

  it('shows the clicked meter after the add dialog has already been opened', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue(mockMeters)
    vi.spyOn(apiClient.utility.meters, 'getAvailableProperties').mockResolvedValue([])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/utility/meters' })

    await user.click(await screen.findByRole('button', { name: /add meter/i }))
    expect(await screen.findByText('Add utility meter')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /cancel/i }))

    await user.click(screen.getByLabelText(/edit meter/i))

    expect(await screen.findByText('Edit utility meter')).toBeInTheDocument()
    expect(await screen.findByDisplayValue('Main Electricity')).toBeInTheDocument()
  })

  it('opens the editor of the meter a finding links to and drops ?edit when it is closed', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue(mockMeters)
    vi.spyOn(apiClient.utility.meters, 'getAvailableProperties').mockResolvedValue([])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([])

    const { router } = await renderApp({ path: findingEditorRoute({ objectType: 'utility-meter', objectId: 'meter-1' }) })

    expect(await screen.findByText('Edit utility meter')).toBeInTheDocument()
    expect(await screen.findByDisplayValue('Main Electricity')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /cancel/i }))
    await waitFor(() => expect(router.state.location.search).toBe(''))
    expect(screen.queryByText('Edit utility meter')).not.toBeInTheDocument()
  })

  it('drops ?edit and closes the editor once the meter linked to is saved, so the refetched list does not reopen it', async () => {
    const user = setupUser()
    const deviceId = '11111111-1111-4111-8111-111111111111'
    const saved = { ...mockMeters[0], sourceDeviceId: deviceId, parentMeterId: null }
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue([saved])
    vi.spyOn(apiClient.utility.meters, 'getAvailableProperties').mockResolvedValue([{
      deviceId, deviceFriendlyName: 'Plug', propertyName: 'energy', displayName: 'Energy', unit: 'kWh', roomId: null, roomName: null,
      matchingUtilityTypes: ['Electricity'], suggestedMeasurementKind: null,
    }])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([])
    const update = vi.spyOn(apiClient.utility.meters, 'update').mockResolvedValue(saved)

    const { router } = await renderApp({ path: findingEditorRoute({ objectType: 'utility-meter', objectId: 'meter-1' }) })
    await screen.findByDisplayValue('Main Electricity')
    await user.click(screen.getByRole('button', { name: /^save$/i }))

    await waitFor(() => expect(update).toHaveBeenCalledWith('meter-1', expect.anything()))
    await waitFor(() => expect(router.state.location.search).toBe(''))
    await waitFor(() => expect(screen.queryByText('Edit utility meter')).not.toBeInTheDocument())
  })

  it('marks in the list the meters that measure the whole supply, and only those', async () => {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue([
      { ...mockMeters[0], id: 'meter-2', name: 'Garage', measuresWholeSupply: true },
      ...mockMeters,
    ])

    await renderApp({ path: '/app/utility/meters' })

    const garage = (await screen.findByText('Garage')).closest('tr') as HTMLElement
    const main = screen.getByText('Main Electricity').closest('tr') as HTMLElement
    expect(within(garage).getByText('Whole supply')).toBeInTheDocument()
    expect(within(main).queryByText('Whole supply')).not.toBeInTheDocument()
  })

  async function openEditor(utilityType: string, measuresWholeSupply: boolean) {
    const deviceId = '11111111-1111-4111-8111-111111111111'
    const meter = { ...mockMeters[0], utilityType, sourceDeviceId: deviceId, parentMeterId: null, measuresWholeSupply }
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue([meter])
    vi.spyOn(apiClient.utility.meters, 'getAvailableProperties').mockResolvedValue([{
      deviceId, deviceFriendlyName: 'Plug', propertyName: 'energy', displayName: 'Energy', unit: 'kWh', roomId: null, roomName: null,
      matchingUtilityTypes: [utilityType], suggestedMeasurementKind: null,
    }])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([])
    await renderApp({ path: findingEditorRoute({ objectType: 'utility-meter', objectId: 'meter-1' }) })
    await screen.findByDisplayValue('Main Electricity')
    return meter
  }

  const WHOLE_SUPPLY = 'Measures the whole supply'

  it.each([
    [false, true],
    [true, false],
  ])('saves the mark changed from %s to %s', async (before, after) => {
    const user = setupUser()
    const meter = await openEditor('Electricity', before)
    const update = vi.spyOn(apiClient.utility.meters, 'update').mockResolvedValue(meter)
    const checkbox = screen.getByRole('checkbox', { name: WHOLE_SUPPLY })
    expect((checkbox as HTMLInputElement).checked).toBe(before)

    await user.click(checkbox)
    await user.click(screen.getByRole('button', { name: /^save$/i }))

    await waitFor(() =>
      expect(update).toHaveBeenCalledWith('meter-1', expect.objectContaining({ measuresWholeSupply: after })),
    )
  })

  it('shows the refusal of the server in the form and keeps what was entered', async () => {
    const user = setupUser()
    const refusal =
      'A meter behind another meter cannot measure the whole supply. Set its parent meter to None, or clear "Measures the whole supply".'
    await openEditor('Electricity', false)
    vi.spyOn(apiClient.utility.meters, 'update').mockRejectedValue(new ApiError(refusal, 400))

    await user.click(screen.getByRole('checkbox', { name: WHOLE_SUPPLY }))
    await user.click(screen.getByRole('button', { name: /^save$/i }))

    const dialog = screen.getByRole('dialog')
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(refusal)
    expect(within(dialog).getByRole('checkbox', { name: WHOLE_SUPPLY })).toBeChecked()

    await user.click(within(dialog).getByRole('button', { name: /cancel/i }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    await user.click(screen.getByLabelText(/edit meter/i))
    expect(within(await screen.findByRole('dialog')).queryByRole('alert')).not.toBeInTheDocument()
  })

  it('saves an edited meter once when Save is pressed twice', async () => {
    const user = setupUser()
    const meter = await openEditor('Electricity', false)
    const update = vi.spyOn(apiClient.utility.meters, 'update').mockReturnValue(new Promise(() => {}))

    await user.click(screen.getByRole('button', { name: /^save$/i }))
    await waitFor(() => expect(screen.getByRole('button', { name: /^save$/i })).toBeDisabled())
    fireEvent.click(screen.getByRole('button', { name: /^save$/i }))

    expect(update).toHaveBeenCalledExactlyOnceWith(meter.id, expect.anything())
  })

  async function fillNewMeter(user: ReturnType<typeof setupUser>) {
    await user.click(screen.getByRole('button', { name: /add meter/i }))
    await user.type(await screen.findByRole('textbox', { name: 'Meter name' }), 'Cellar')
    await user.click(screen.getByRole('combobox', { name: 'Source property' }))
    await user.click(await screen.findByRole('option', { name: /energy/i }))
  }

  async function openList() {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue(mockMeters)
    vi.spyOn(apiClient.utility.meters, 'getAvailableProperties').mockResolvedValue([{
      deviceId: '11111111-1111-4111-8111-111111111111', deviceFriendlyName: 'Plug', propertyName: 'energy', displayName: 'Energy',
      unit: 'kWh', roomId: null, roomName: null, matchingUtilityTypes: ['Electricity'], suggestedMeasurementKind: null,
    }])
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([])
    await renderApp({ path: '/app/utility/meters' })
    await screen.findByText('Main Electricity')
  }

  it('creates one meter when Save is pressed again while the saved dialog is closing', async () => {
    const user = setupUser()
    await openList()
    const create = vi.spyOn(apiClient.utility.meters, 'create').mockResolvedValue(mockMeters[0])
    await fillNewMeter(user)
    const save = screen.getByRole('button', { name: /^save$/i })
    const container = save.closest('.MuiDialog-container') as HTMLElement

    await user.click(save)
    await waitFor(() => expect(container).toHaveStyle({ opacity: '0' }))
    expect(container.isConnected).toBe(true)
    fireEvent.click(save)

    await waitFor(() => expect(container.isConnected).toBe(false))
    expect(create).toHaveBeenCalledTimes(1)
  })

  it('creates one meter when Save is pressed twice', async () => {
    const user = setupUser()
    await openList()
    const create = vi.spyOn(apiClient.utility.meters, 'create').mockReturnValue(new Promise(() => {}))
    await fillNewMeter(user)

    await user.click(screen.getByRole('button', { name: /^save$/i }))
    await waitFor(() => expect(screen.getByRole('button', { name: /^save$/i })).toBeDisabled())
    fireEvent.click(screen.getByRole('button', { name: /^save$/i }))

    expect(create).toHaveBeenCalledTimes(1)
  })

  it.each([
    ['Add', /add meter/i],
    ['Edit', /edit meter/i],
  ])('opens %s without the refusal of a save that failed after the dialog was closed', async (_name, button) => {
    const user = setupUser()
    await openList()
    let refuse: (failure: Error) => void = () => {}
    vi.spyOn(apiClient.utility.meters, 'create').mockReturnValue(new Promise((_resolve, reject) => {
      refuse = reject
    }))
    await fillNewMeter(user)
    await user.click(screen.getByRole('button', { name: /^save$/i }))
    await user.click(screen.getByRole('button', { name: /cancel/i }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    await act(async () => refuse(new ApiError('A refusal that came late', 400)))

    await user.click(screen.getByRole('button', { name: button }))

    expect(within(await screen.findByRole('dialog')).queryByRole('alert')).not.toBeInTheDocument()
  })

  it.each(['create', 'update', 'delete'] as const)('asks for the utility figures again after a meter %s', async (action) => {
    const user = setupUser()
    const key = ['utility', 'aggregation', 'widget-1', 'current']
    queryClient.setQueryData(key, {})
    if (action === 'update') await openEditor('Electricity', false)
    else await openList()
    vi.spyOn(apiClient.utility.meters, 'create').mockResolvedValue(mockMeters[0])
    vi.spyOn(apiClient.utility.meters, 'update').mockResolvedValue(mockMeters[0])
    vi.spyOn(apiClient.utility.meters, 'delete').mockResolvedValue(undefined)

    if (action === 'delete') {
      await user.click(screen.getByLabelText(/delete meter/i))
      await user.click(await screen.findByRole('button', { name: /^delete$/i }))
    } else if (action === 'create') {
      await fillNewMeter(user)
      await user.click(screen.getByRole('button', { name: /^save$/i }))
    } else {
      await user.type(await screen.findByRole('textbox', { name: 'Meter name' }), ' 2')
      await user.click(screen.getByRole('button', { name: /^save$/i }))
    }

    await waitFor(() => expect(queryClient.getQueryState(key)?.isInvalidated).toBe(true))
  })

  it.each([
    ['Gas', false, false],
    ['Gas', true, true],
  ])('offers the mark on a %s meter marked %s: %s', async (utilityType, marked, offered) => {
    await openEditor(utilityType, marked)

    expect(screen.queryByRole('checkbox', { name: WHOLE_SUPPLY }) !== null).toBe(offered)
  })

  it('opens nothing for a finding link to a meter that is gone', async () => {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue(mockMeters)

    await renderApp({ path: findingEditorRoute({ objectType: 'utility-meter', objectId: 'removed-meter' }) })

    expect(await screen.findByText('Main Electricity')).toBeInTheDocument()
    expect(screen.queryByText('Edit utility meter')).not.toBeInTheDocument()
  })

  it('flags a saved meter whose unit the backend cannot convert', async () => {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue([
      { ...mockMeters[0], id: 'meter-2', name: 'Odd Meter', unit: 'bananas' },
    ])

    await renderApp({ path: '/app/utility/meters' })

    expect(await screen.findByText('Odd Meter')).toBeInTheDocument()
    expect(await screen.findByLabelText(/cannot convert "bananas"/i)).toBeInTheDocument()
  })

  it('flags a saved meter whose unit measures the wrong quantity for its utility', async () => {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue([
      { ...mockMeters[0], id: 'meter-3', name: 'Water Meter', utilityType: 'Water', unit: 'kWh' },
    ])

    await renderApp({ path: '/app/utility/meters' })

    expect(await screen.findByText('Water Meter')).toBeInTheDocument()
    expect(await screen.findByLabelText(/measures energy, not volume/i)).toBeInTheDocument()
  })

  it('leaves a convertible meter unflagged', async () => {
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue(mockMeters)

    await renderApp({ path: '/app/utility/meters' })

    await screen.findByText('Main Electricity')
    expect(screen.queryByLabelText(/cannot convert/i)).not.toBeInTheDocument()
  })

  it('deletes a meter after confirmation', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.utility.meters, 'list').mockResolvedValue(mockMeters)
    const deleteSpy = vi.spyOn(apiClient.utility.meters, 'delete').mockResolvedValue(undefined)

    await renderApp({ path: '/app/utility/meters' })

    await screen.findByText('Main Electricity')
    const deleteButton = screen.getByLabelText(/delete meter/i)
    await user.click(deleteButton)

    const confirmButton = await screen.findByRole('button', { name: /^delete$/i })
    await user.click(confirmButton)

    expect(deleteSpy).toHaveBeenCalledWith('meter-1')
  })
})
