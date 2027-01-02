import { answerDevice } from '../../../../test/devices'
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { screen, within, waitFor } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { render } from '../../../../test/render'
import { queryClient } from '../../../../lib/queryClient'
import { apiClient } from '../../../../lib/api'
import { NodeConfigPanel } from './NodeConfigPanel'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { CapabilityKind, CanonicalDeviceType } from '../../../../contracts/capabilityAvailability'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'


const LOCK_ID = '11111111-1111-4111-8111-111111111111'

function makeDevice(partial: Pick<TypedDeviceSummary, 'id' | 'friendlyName'> & Partial<TypedDeviceSummary>): TypedDeviceSummary {
  return {
    sourceId: `src-${partial.id}`,
    deviceType: null,
    roomId: null,
    roomName: null,
    availability: 'Online',
    capturedAtUtc: null,
    lastSeenAtUtc: null,
    freshness: 'Fresh',
    isControllable: true,
    capabilities: [],
    effectiveAccess: { deviceId: partial.id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    unmappedProperties: [],
    ...partial,
  } as TypedDeviceSummary
}

const LOCK_DEVICE = makeDevice({
  id: LOCK_ID,
  friendlyName: 'Front Door Lock',
  deviceType: 'Lock',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Lock,
    capabilities: [
      { key: 'lock.lockState', kind: CapabilityKind.Enum, controllable: true, label: 'Lock state', allowedTokens: ['locked', 'unlocked'] },
    ],
  },
  unmappedProperties: [
    { key: 'vendor_quirk', displayName: 'Vendor Quirk', valueType: 'String', currentValue: 'idle', allowedValues: null, minValue: null, maxValue: null, isReadOnly: false, unit: null, description: null },
    { key: 'diag_only', displayName: 'Diagnostic', valueType: 'String', currentValue: 'x', allowedValues: null, minValue: null, maxValue: null, isReadOnly: true, unit: null, description: null },
  ],
})

const mockUpdateNodeConfig = vi.fn()

function mockStore(blockTypeId: string, configuration: Record<string, unknown>, configurationSchema: unknown[]) {
  const node = { id: 'node1', blockTypeId, configuration, passthrough: [], position: { x: 0, y: 0 } }
  const blockType = {
    blockTypeId,
    displayName: blockTypeId,
    description: '',
    category: 'Devices',
    inputs: [
      { name: 'Device', displayName: 'Device', type: 'Device', isRequired: true },
      { name: 'DeviceId', displayName: 'Device', type: 'Device', isRequired: true },
    ],
    outputs: [],
    hasDynamicPorts: false,
    configurationSchema,
    subCanvasNames: [],
    subCanvasInputs: {},
    subCanvasOutputs: {},
  }
  seedWorkflowEditorStore({
    selectedNodeId: 'node1',
    nodes: [node],
    edges: [],
    blockTypes: [blockType],
    workflowInputParams: [],
    updateNodeConfig: mockUpdateNodeConfig,
    updateNodePassthrough: vi.fn(),
    isPaletteDragActive: false,
    canvasStack: [],
  } as unknown)
}

const RAW_SET_SCHEMA = [
  { name: 'DeviceId', label: 'Device', type: 'String', required: true, defaultValue: null, description: null },
  { name: 'PropertyKey', label: 'Vendor Property Key', type: 'String', required: true, defaultValue: null, description: null },
  { name: 'Value', label: 'Value', type: 'String', required: false, defaultValue: null, description: null },
]

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

beforeEach(() => {
  mockUpdateNodeConfig.mockClear()
})

function serveLockAsListAndDetail() {
  vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([{ ...LOCK_DEVICE, unmappedProperties: [] }])
  answerDevice({ ...LOCK_DEVICE, state: null, capabilities: [], recentCommands: [] } as TypedDeviceDetail)
}

async function openRawPicker(user: ReturnType<typeof setupUser>) {
  await screen.findByText('A raw vendor property with no canonical capability.')
  await user.click(within(screen.getByTestId('raw-property-select')).getByRole('combobox'))
  return screen.findByRole('listbox')
}

describe('RawDevicePropertyBlockConfig — raw escape hatch (separate, distinct control)', () => {
  it('renders a visibly-separate raw control and offers only writable unmapped properties for SET', async () => {
    serveLockAsListAndDetail()
    mockStore('SetRawDeviceProperty', { DeviceId: LOCK_ID }, RAW_SET_SCHEMA)
    render(<NodeConfigPanel />)
    const user = setupUser()

    expect(await screen.findByTestId('raw-device-property-config')).toBeInTheDocument()

    const listbox = await openRawPicker(user)
    expect(within(listbox).getByRole('option', { name: 'Vendor Quirk' })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Diagnostic' })).not.toBeInTheDocument()
  })

  it('writes the vendor PropertyKey when a raw property is chosen', async () => {
    serveLockAsListAndDetail()
    mockStore('SetRawDeviceProperty', { DeviceId: LOCK_ID }, RAW_SET_SCHEMA)
    render(<NodeConfigPanel />)
    const user = setupUser()

    const listbox = await openRawPicker(user)
    await within(listbox).getByRole('option', { name: 'Vendor Quirk' }).click()
    await waitFor(() => expect(screen.queryByRole('listbox')).not.toBeInTheDocument())

    await waitFor(() =>
      expect(mockUpdateNodeConfig).toHaveBeenCalledWith('node1', expect.objectContaining({ PropertyKey: 'vendor_quirk' })),
    )
  })

  it('writes the raw Value (pass-through) when the raw value input is filled', async () => {
    serveLockAsListAndDetail()
    mockStore('SetRawDeviceProperty', { DeviceId: LOCK_ID, PropertyKey: 'vendor_quirk' }, RAW_SET_SCHEMA)
    render(<NodeConfigPanel />)
    const user = setupUser()

    const valueInput = await screen.findByTestId('raw-value-text')
    await waitFor(() => expect(within(valueInput).getByRole('textbox')).toBeEnabled())
    await user.type(within(valueInput).getByRole('textbox'), 'x')

    await waitFor(() =>
      expect(mockUpdateNodeConfig).toHaveBeenCalledWith('node1', expect.objectContaining({ Value: 'x' })),
    )
  })
})

describe('RawDevicePropertyBlockConfig — while the device detail loads or fails', () => {
  function renderSavedRawBlock(detail: () => Promise<TypedDeviceDetail>) {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([{ ...LOCK_DEVICE, unmappedProperties: [] }])
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockImplementation(async () => [await detail()])
    mockStore('SetRawDeviceProperty', { DeviceId: LOCK_ID, PropertyKey: 'vendor_quirk', Value: 'busy' }, RAW_SET_SCHEMA)
    render(<NodeConfigPanel />)
  }

  it('disables the picker and keeps the saved property visible while loading', async () => {
    renderSavedRawBlock(() => new Promise<TypedDeviceDetail>(() => {}))

    expect(await screen.findByText("Loading this device's raw vendor properties…")).toBeInTheDocument()
    const rawSelect = screen.getByTestId('raw-property-select')
    expect(within(rawSelect).getByRole('combobox')).toHaveAttribute('aria-disabled', 'true')
    expect(within(rawSelect).getByRole('combobox')).toHaveTextContent('vendor_quirk')
    expect(screen.queryByText(/exposes no writable raw vendor properties/)).not.toBeInTheDocument()
    expect(within(screen.getByTestId('raw-value-text')).getByRole('textbox')).toHaveValue('busy')
  })

  it('disables the picker, says the load failed and keeps the saved property visible on error', async () => {
    renderSavedRawBlock(() => Promise.reject(new Error('unreachable')))

    expect(await screen.findByText("Could not load this device's raw vendor properties.", {}, { timeout: 5000 })).toBeInTheDocument()
    const rawSelect = screen.getByTestId('raw-property-select')
    expect(within(rawSelect).getByRole('combobox')).toHaveAttribute('aria-disabled', 'true')
    expect(within(rawSelect).getByRole('combobox')).toHaveTextContent('vendor_quirk')
    expect(within(screen.getByTestId('raw-value-text')).getByRole('textbox')).toBeDisabled()
  })
})
