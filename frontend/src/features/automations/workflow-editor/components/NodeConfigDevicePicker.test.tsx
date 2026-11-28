import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { screen, within } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { render } from '../../../../test/render'
import { NodeConfigPanel } from './NodeConfigPanel'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { queryClient } from '../../../../lib/queryClient'
import { apiClient } from '../../../../lib/api'

const lamp = { id: 'd1', friendlyName: 'Hall Lamp', deviceType: 'Light' }
const wall = { id: 'd2', friendlyName: 'Wall Switch', deviceType: 'Switch' }

function seedDeviceBlock(portType: string, stored?: string) {
  seedWorkflowEditorStore({
    selectedNodeId: 'node1',
    nodes: [{
      id: 'node1', blockTypeId: 'device-block', configuration: stored === undefined ? {} : { Lamp: stored },
      passthrough: [], position: { x: 0, y: 0 },
    }],
    edges: [],
    blockTypes: [{
      blockTypeId: 'device-block', displayName: 'Device Block', description: 'Takes a device', category: 'test',
      inputs: [{ name: 'Lamp', displayName: 'Lamp', type: portType, isRequired: false }],
      outputs: [], hasDynamicPorts: false,
      configurationSchema: [{ name: 'Lamp', label: 'Lamp', type: 'String', required: false, defaultValue: null, description: null }],
      subCanvasNames: [], subCanvasInputs: {}, subCanvasOutputs: {},
    }] as never,
    workflowInputParams: [],
    canvasStack: [],
  })
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([lamp, wall] as never)
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('NodeConfigPanel — device picker for a device-typed input', () => {
  it('lists only the devices of the subtype', async () => {
    const user = setupUser()
    seedDeviceBlock('LightDevice')
    render(<NodeConfigPanel />)

    await user.click(within(await screen.findByTestId('device-select')).getByRole('combobox'))

    expect(await screen.findByRole('option', { name: 'Hall Lamp' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: 'Wall Switch' })).not.toBeInTheDocument()
  })

  it('lists every device for a plain Device input', async () => {
    const user = setupUser()
    seedDeviceBlock('Device')
    render(<NodeConfigPanel />)

    await user.click(within(await screen.findByTestId('device-select')).getByRole('combobox'))

    expect(await screen.findByRole('option', { name: 'Hall Lamp' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Wall Switch' })).toBeInTheDocument()
  })

  it('keeps a stored device of another type listed', async () => {
    const user = setupUser()
    seedDeviceBlock('LightDevice', 'd2')
    render(<NodeConfigPanel />)

    await user.click(within(await screen.findByTestId('device-select')).getByRole('combobox'))

    expect(await screen.findByRole('option', { name: 'Wall Switch' })).toBeInTheDocument()
  })
})
