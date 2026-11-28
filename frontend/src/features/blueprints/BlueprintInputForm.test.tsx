import { screen, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { logicalDevicesFixture, roomsFixture } from '../../test/fixtures'
import type { ReactElement } from 'react'
import { render as renderApp } from '../../test/render'
import { DecimalGuardHost } from '../../test/decimalGuardHost'
import { CapabilityKind, CanonicalDeviceType } from '../../contracts/capabilityAvailability'
import type { BlueprintInputDefinition } from '../../contracts/blueprintContracts'
import { BlueprintInputForm } from './BlueprintInputForm'

const render = (ui: ReactElement) => renderApp(<DecimalGuardHost>{ui}</DecimalGuardHost>)

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

function renderForm(
  inputs: BlueprintInputDefinition[],
  values: Record<string, unknown> = {},
  errors?: Record<string, string>,
) {
  const onChange = vi.fn()
  render(
    <BlueprintInputForm
      inputs={inputs}
      values={values as Record<string, import('../../contracts/blueprintContracts').BlueprintInputValue>}
      onChange={onChange}
      errors={errors}
    />,
  )
  return { onChange }
}

describe('BlueprintInputForm – number selector', () => {
  const brightnessInput: BlueprintInputDefinition = {
    name: 'brightness',
    label: 'Brightness',
    required: false,
    default: 80,
    selector: { type: 'number', min: 1, max: 100, step: 1, unit: '%' },
  }

  it('renders a number text field with correct label', () => {
    renderForm([brightnessInput])
    expect(screen.getByLabelText(/brightness/i)).toBeInTheDocument()
  })

  it('shows unit adornment', () => {
    renderForm([brightnessInput])
    expect(screen.getByText('%')).toBeInTheDocument()
  })

  it('shows inline error when value below min', async () => {
    renderForm([brightnessInput], { brightness: 0 })
    expect(await screen.findByText(/must be ≥ 1/i)).toBeInTheDocument()
  })

  it('calls onChange with numeric value on input', async () => {
    const user = setupUser()
    const { onChange } = renderForm([brightnessInput], { brightness: 80 })
    const input = screen.getByLabelText(/brightness/i)
    await user.clear(input)
    await user.type(input, '60')
    expect(onChange).toHaveBeenCalled()
  })
})

describe('BlueprintInputForm – boolean selector', () => {
  const weekdayInput: BlueprintInputDefinition = {
    name: 'weekdaysOnly',
    label: 'Weekdays only',
    required: false,
    default: false,
    selector: { type: 'boolean' },
  }

  it('renders a checkbox with correct label', () => {
    renderForm([weekdayInput])
    expect(screen.getByRole('checkbox')).toBeInTheDocument()
    expect(screen.getByText(/weekdays only/i)).toBeInTheDocument()
  })

  it('calls onChange with toggled boolean on click', async () => {
    const user = setupUser()
    const { onChange } = renderForm([weekdayInput], { weekdaysOnly: false })
    await user.click(screen.getByRole('checkbox'))
    expect(onChange).toHaveBeenCalledWith(expect.objectContaining({ weekdaysOnly: true }))
  })
})

describe('BlueprintInputForm – time_range selector', () => {
  const windowInput: BlueprintInputDefinition = {
    name: 'window',
    label: 'Active window',
    required: true,
    selector: { type: 'time_range' },
  }

  it('renders start and end time fields', () => {
    renderForm([windowInput], { window: { start: '08:00', end: '22:00' } })
    expect(screen.getByLabelText(/start/i)).toBeInTheDocument()
    expect(screen.getByLabelText(/end/i)).toBeInTheDocument()
  })

  it('shows label from input definition', () => {
    renderForm([windowInput])
    expect(screen.getByText(/active window/i)).toBeInTheDocument()
  })
})

describe('BlueprintInputForm – device selector', () => {
  const deviceInput: BlueprintInputDefinition = {
    name: 'motionSensor',
    label: 'Motion sensor',
    required: true,
    selector: { type: 'device' },
  }

  it('renders a Select with devices from API', async () => {
    const mockList = { items: logicalDevicesFixture, totalCount: logicalDevicesFixture.length }
    vi.spyOn(apiClient.logicalDevices, 'list').mockResolvedValue(mockList)
    renderForm([deviceInput], { motionSensor: '' })
    expect(await screen.findByLabelText(/motion sensor/i)).toBeInTheDocument()
  })
})

const OUTLET_ID = '88888888-8888-4888-8888-888888888888'

const OUTLET_LOGICAL = {
  id: OUTLET_ID,
  deviceType: 'Outlet',
  friendlyName: 'Balcony Outlet',
  roomId: null,
  failoverPolicy: 'PreferPrimary',
  activeSourceId: 'src-1',
  sources: [
    {
      id: 'src-1',
      pluginInstanceId: '00000000-0000-4000-8000-000000000001',
      externalId: '0x00124b0022aa55bb',
      displayName: '0x00124b0022aa55bb',
      deviceType: 'Outlet',
      firmwareVersion: null,
      health: 'Online',
      lastSeenAtUtc: '2026-03-31T18:00:00Z',
      priority: 0,
      capabilities: [{ capabilityKey: 'outlet.channels', displayName: 'Channels', isControllable: true }],
    },
  ],
  updatedAtUtc: '2026-03-31T18:00:00Z',
} as unknown as (typeof logicalDevicesFixture)[number]

function makeDetail(partial: Record<string, unknown>) {
  return {
    sourceId: 'src-1',
    availability: 'Online',
    roomId: null,
    roomName: null,
    capturedAtUtc: null,
    lastSeenAtUtc: null,
    freshness: 'Fresh',
    isControllable: true,
    state: null,
    capabilities: [],
    recentCommands: [],
    unmappedProperties: [],
    effectiveAccess: {
      deviceId: partial.id,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    ...partial,
  } as unknown as Awaited<ReturnType<typeof apiClient.devices.getTypedDevice>>
}

const OUTLET_DETAIL = makeDetail({
  id: OUTLET_ID,
  friendlyName: 'Balcony Outlet',
  deviceType: 'Outlet',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Outlet,
    capabilities: [
      {
        key: 'outlet.channels',
        kind: CapabilityKind.Channel,
        controllable: true,
        label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }, { number: 2, sourceId: 'two', label: 'State', controllable: true }],
      },
    ],
  },
})

describe('BlueprintInputForm – capability selector (DDM #71)', () => {
  const capabilityInput: BlueprintInputDefinition = {
    name: 'cap',
    label: 'Socket capability',
    required: true,
    selector: { type: 'capability', deviceInputName: 'socket' },
  }

  async function openCapabilityPicker() {
    const user = setupUser()
    await user.click(await screen.findByLabelText(/socket capability/i))
    return { user, listbox: within(await screen.findByRole('listbox')) }
  }

  it('offers one option per gang instead of the raw channels group entry', async () => {
    vi.spyOn(apiClient.logicalDevices, 'list').mockResolvedValue({ items: [OUTLET_LOGICAL], totalCount: 1 })
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(OUTLET_DETAIL)

    renderForm([capabilityInput], { socket: OUTLET_ID, cap: '' })
    const { listbox } = await openCapabilityPicker()

    expect(listbox.getByRole('option', { name: 'Channel 1' })).toBeInTheDocument()
    expect(listbox.getByRole('option', { name: 'Channel 2' })).toBeInTheDocument()
    expect(listbox.queryByRole('option', { name: 'Channels' })).not.toBeInTheDocument()
  })

  it('emits the per-gang canonical key the binding validator accepts', async () => {
    vi.spyOn(apiClient.logicalDevices, 'list').mockResolvedValue({ items: [OUTLET_LOGICAL], totalCount: 1 })
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(OUTLET_DETAIL)

    const { onChange } = renderForm([capabilityInput], { socket: OUTLET_ID, cap: '' })
    const { user, listbox } = await openCapabilityPicker()
    await user.click(listbox.getByRole('option', { name: 'Channel 2' }))

    expect(onChange).toHaveBeenCalledWith(expect.objectContaining({ cap: 'outlet.channels[2].isOn' }))
  })

  it('keeps a saved vendor key selected beside the canonical keys, with the same note as the automation form', async () => {
    vi.spyOn(apiClient.logicalDevices, 'list').mockResolvedValue({ items: [OUTLET_LOGICAL], totalCount: 1 })
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(OUTLET_DETAIL)

    renderForm([capabilityInput], { socket: OUTLET_ID, cap: 'state_l1' })
    expect(await screen.findByText(/not one of this device's current capabilities/i)).toBeInTheDocument()
    const { listbox } = await openCapabilityPicker()

    expect(listbox.getByRole('option', { name: 'state_l1' })).toBeInTheDocument()
    expect(listbox.getByRole('option', { name: 'Channel 1' })).toBeInTheDocument()
  })

  it('shows the note over the input description, and not for a saved channel group key', async () => {
    vi.spyOn(apiClient.logicalDevices, 'list').mockResolvedValue({ items: [OUTLET_LOGICAL], totalCount: 1 })
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(OUTLET_DETAIL)
    const described = { ...capabilityInput, description: 'Which socket gang to switch' }

    const { unmount } = render(<BlueprintInputForm inputs={[described]} values={{ socket: OUTLET_ID, cap: 'state_l1' }} onChange={vi.fn()} />)
    expect(await screen.findByText(/not one of this device's current capabilities/i)).toBeInTheDocument()
    unmount()

    render(<BlueprintInputForm inputs={[described]} values={{ socket: OUTLET_ID, cap: 'outlet.channels' }} onChange={vi.fn()} />)
    expect(await screen.findByText('Which socket gang to switch')).toBeInTheDocument()
    expect(screen.queryByText(/not one of this device's current capabilities/i)).not.toBeInTheDocument()
  })

  it('shows the canonical key a selection binds', async () => {
    vi.spyOn(apiClient.logicalDevices, 'list').mockResolvedValue({ items: [OUTLET_LOGICAL], totalCount: 1 })
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(OUTLET_DETAIL)

    renderForm([capabilityInput], { socket: OUTLET_ID, cap: 'outlet.channels[2].isOn' })

    expect(await screen.findByText('outlet.channels[2].isOn')).toBeInTheDocument()
  })

  it('does not offer stateless scene-controller buttons', async () => {
    const remoteId = '99999999-9999-4999-8999-999999999999'
    vi.spyOn(apiClient.logicalDevices, 'list').mockResolvedValue({ items: [], totalCount: 0 })
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(makeDetail({
      id: remoteId,
      friendlyName: 'Bedroom Remote',
      deviceType: 'SceneController',
      availabilityDescriptor: {
        deviceType: CanonicalDeviceType.SceneController,
        capabilities: [
          {
            key: 'scenecontroller.channels',
            kind: CapabilityKind.Channel,
            controllable: false,
            label: 'Buttons',
            channels: [
              { number: 0, sourceId: null, label: 'Button 1', controllable: false },
              { number: 1, sourceId: null, label: 'Button 2', controllable: false },
            ],
          },
          { key: 'scenecontroller.batteryLow', kind: CapabilityKind.Toggle, controllable: false, label: 'Battery low' },
        ],
      },
      canonicalState: { 'scenecontroller.batteryLow': { kind: CapabilityKind.Toggle, toggle: false } },
    }))

    renderForm([capabilityInput], { socket: remoteId, cap: '' })
    const { listbox } = await openCapabilityPicker()

    expect(listbox.getByRole('option', { name: 'Battery low' })).toBeInTheDocument()
    expect(listbox.queryByRole('option', { name: /button/i })).not.toBeInTheDocument()
  })

  const METERED_OUTLET_ID = '44444444-4444-4444-8444-444444444444'
  const METERED_OUTLET_DETAIL = makeDetail({
    id: METERED_OUTLET_ID,
    friendlyName: 'Metered Outlet',
    deviceType: 'Outlet',
    availabilityDescriptor: {
      deviceType: CanonicalDeviceType.Outlet,
      capabilities: [
        {
          key: 'outlet.channels',
          kind: CapabilityKind.Channel,
          controllable: true,
          label: 'Channels',
          channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }, { number: 2, sourceId: 'two', label: 'State', controllable: true }],
        },
        { key: 'outlet.voltage', kind: CapabilityKind.Number, controllable: false, label: 'Voltage', unit: 'volt' },
      ],
    },
    canonicalState: {
      'outlet.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'outlet.channels[2].isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'outlet.voltage': { kind: CapabilityKind.Number, number: 230 },
    },
  })

  const toggleConstrainedInput: BlueprintInputDefinition = {
    name: 'cap',
    label: 'Socket capability',
    required: true,
    selector: { type: 'capability', deviceInputName: 'socket', capabilityKinds: [CapabilityKind.Toggle] },
  }

  it('offers only kind-matching capabilities when the input constrains the kind', async () => {
    vi.spyOn(apiClient.logicalDevices, 'list').mockResolvedValue({ items: [], totalCount: 0 })
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(METERED_OUTLET_DETAIL)

    renderForm([toggleConstrainedInput], { socket: METERED_OUTLET_ID, cap: '' })
    const { listbox } = await openCapabilityPicker()

    expect(listbox.getByRole('option', { name: 'Channel 1' })).toBeInTheDocument()
    expect(listbox.getByRole('option', { name: 'Channel 2' })).toBeInTheDocument()
    expect(listbox.queryByRole('option', { name: /voltage/i })).not.toBeInTheDocument()
  })

  it('offers every kind when the input does not constrain the kind (read case unchanged)', async () => {
    vi.spyOn(apiClient.logicalDevices, 'list').mockResolvedValue({ items: [], totalCount: 0 })
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(METERED_OUTLET_DETAIL)

    renderForm([capabilityInput], { socket: METERED_OUTLET_ID, cap: '' })
    const { listbox } = await openCapabilityPicker()

    expect(listbox.getByRole('option', { name: /voltage/i })).toBeInTheDocument()
    expect(listbox.getByRole('option', { name: 'Channel 1' })).toBeInTheDocument()
  })
})

describe('BlueprintInputForm – room selector', () => {
  const roomInput: BlueprintInputDefinition = {
    name: 'targetRoom',
    label: 'Target room',
    required: true,
    selector: { type: 'room' },
  }

  it('renders a Select with rooms from API', async () => {
    vi.spyOn(apiClient.rooms, 'list').mockResolvedValue(roomsFixture)
    renderForm([roomInput], { targetRoom: '' })
    expect(await screen.findByLabelText(/target room/i)).toBeInTheDocument()
  })
})

describe('BlueprintInputForm – error highlighting', () => {
  const inputs: BlueprintInputDefinition[] = [
    {
      name: 'brightness',
      label: 'Brightness',
      required: false,
      selector: { type: 'number', min: 1, max: 100 },
    },
  ]

  it('renders field-level error message when errors prop provided', () => {
    renderForm(inputs, { brightness: 50 }, { brightness: 'number.above_max' })
    expect(screen.getByText('number.above_max')).toBeInTheDocument()
  })

  it('highlights the input box when in highlightInputs set', () => {
    const onChange = vi.fn()
    render(
      <BlueprintInputForm
        inputs={inputs}
        values={{ brightness: 50 } as Record<string, import('../../contracts/blueprintContracts').BlueprintInputValue>}
        onChange={onChange}
        highlightInputs={new Set(['brightness'])}
      />,
    )
    expect(screen.getByLabelText(/brightness/i)).toBeInTheDocument()
  })
})

describe('BlueprintInputForm – unknown selector', () => {
  it('renders a disabled placeholder for unsupported selector type', () => {
    const unknownInput = {
      name: 'exotic',
      label: 'Exotic Input',
      required: false,
      selector: { type: 'exotic_future_type' },
    } as unknown as BlueprintInputDefinition

    renderForm([unknownInput])
    const field = screen.getByRole('textbox', { name: /exotic input/i })
    expect(field).toBeDisabled()
    expect(screen.getByText(/unsupported selector type/i)).toBeInTheDocument()
  })
})
