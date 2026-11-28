import { describe, expect, it } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import type { WorkflowEdge, WorkflowNode } from '@reeve-iot/workflow-core'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { SEEDED_BLOCK_TYPES } from '../../../../test/seededBlockTypes'
import { CapabilityKind } from '../../../../contracts/capabilityAvailability'
import { testIds } from '../../../../test/fixtures'
import { NodeConfigPanel } from './NodeConfigPanel'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'

const CHILD_ID = '0b6f7d3e-9f0c-4a55-8d5a-6f3f7c0d1e21'
const LIGHT_ID = '11111111-1111-4111-8111-111111111111'

const LIGHT = {
  id: LIGHT_ID,
  sourceId: 'src-light',
  friendlyName: 'Kitchen Light',
  deviceType: 'Light',
  availability: 'Online',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: { deviceId: LIGHT_ID, canView: true, canControl: true, resolutionSource: 'RolePermissions' },
  unmappedProperties: [],
  availabilityDescriptor: {
    deviceType: 'Light',
    capabilities: [
      { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'On' },
      { key: 'light.brightness', kind: CapabilityKind.Number, controllable: true, label: 'Brightness' },
    ],
  },
}

const OUTLET_ID = '22222222-2222-4222-8222-222222222222'

const OUTLET = {
  ...LIGHT,
  id: OUTLET_ID,
  sourceId: 'src-outlet',
  friendlyName: 'Balcony Outlet',
  deviceType: 'Outlet',
  effectiveAccess: { deviceId: OUTLET_ID, canView: true, canControl: true, resolutionSource: 'RolePermissions' },
  availabilityDescriptor: {
    deviceType: 'Outlet',
    capabilities: [
      {
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'Left', controllable: true }, { number: 2, sourceId: 'two', label: 'Right', controllable: true }],
      },
      { key: 'outlet.backlight', kind: CapabilityKind.Toggle, controllable: true, label: 'Backlight' },
    ],
  },
}

function serve() {
  const child = {
    id: CHILD_ID,
    name: 'Switch a light',
    description: null,
    hostMetadata: null,
    definitionJson: '{}',
    inputParametersJson: JSON.stringify([
      { name: 'Light', displayName: 'Light', type: 'Property<Boolean>', isRequired: true },
      { name: 'Level', displayName: 'Level', type: 'Property<Number>?', isRequired: false },
      { name: 'Note', displayName: 'Note', type: 'String', isRequired: false },
      { name: 'Plug', displayName: 'Plug', type: 'OutletChannel', isRequired: true },
    ]),
    outputParametersJson: null,
    isEnabled: true,
    hasImportWarnings: false,
    revision: 3,
    importWarningsJson: null,
    createdByUserId: testIds.adminUser,
    createdAtUtc: '2026-03-31T18:00:00Z',
    updatedAtUtc: '2026-03-31T18:00:00Z',
  }
  server.use(
    http.get('/api/devices', () => HttpResponse.json([LIGHT, OUTLET])),
    http.get(`/api/workflows/${CHILD_ID}`, () => HttpResponse.json(child)),
    http.get('/api/workflows/enabled', () => HttpResponse.json([])),
  )
}

const ENTRY: WorkflowNode = { id: WORKFLOW_INPUT_NODE_ID, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} }

function seed(edges: WorkflowEdge[]) {
  seedWorkflowEditorStore({
    selectedNodeId: 'call',
    nodes: [ENTRY, { id: 'call', blockTypeId: 'SubWorkflow', position: { x: 300, y: 0 }, configuration: { WorkflowId: CHILD_ID } }],
    edges,
    blockTypes: SEEDED_BLOCK_TYPES,
    workflowInputParams: [],
    workflowOutputParams: [],
    canvasStack: [],
  })
}

const entryEdge = (mappings: WorkflowEdge['mappings'] = {}): WorkflowEdge =>
  ({ id: 'e1', sourceNodeId: WORKFLOW_INPUT_NODE_ID, targetNodeId: 'call', mappings })

const state = () => useWorkflowEditorStore.getState()
const call = () => state().nodes.find((n) => n.id === 'call')!
const edgeE1 = () => state().edges.find((e) => e.id === 'e1')!

async function pick(user: ReturnType<typeof setupUser>, combobox: RegExp, option: string) {
  await waitFor(() => expect(screen.getByRole('combobox', { name: combobox })).not.toHaveAttribute('aria-disabled', 'true'))
  await user.click(screen.getByRole('combobox', { name: combobox }))
  await user.click(within(await screen.findByRole('listbox')).getByRole('option', { name: option }))
}

describe('SubWorkflowPropertyArguments', () => {
  it('offers a picker for each Property input of the child, narrowed to its T, and none for other inputs', async () => {
    serve()
    seed([entryEdge()])
    const user = setupUser()
    render(<NodeConfigPanel />)

    expect(await screen.findByTestId('subworkflow-argument-Light-section')).toBeInTheDocument()
    expect(await screen.findByTestId('subworkflow-argument-Level-section')).toBeInTheDocument()
    expect(screen.queryByTestId('subworkflow-argument-Note-section')).not.toBeInTheDocument()

    await pick(user, /Light \(device\)/, 'Kitchen Light')
    await waitFor(() => expect(screen.getByRole('combobox', { name: /Light \(property\)/ })).not.toHaveAttribute('aria-disabled', 'true'))
    await user.click(screen.getByRole('combobox', { name: /Light \(property\)/ }))
    expect(within(await screen.findByRole('listbox')).getAllByRole('option').map((o) => o.textContent)).toEqual(['On'])
  })

  it('writes the picked target as a literal on the incoming wire and binds no type argument', async () => {
    serve()
    seed([entryEdge({ Note: { type: 'literal', literalValue: 'hi' } })])
    const user = setupUser()
    render(<NodeConfigPanel />)

    await pick(user, /Level \(device\)/, 'Kitchen Light')
    expect(edgeE1().mappings.Level).toBeUndefined()
    await pick(user, /Level \(property\)/, 'Brightness')

    expect(edgeE1().mappings).toEqual({
      Note: { type: 'literal', literalValue: 'hi' },
      Level: { type: 'literal', literalValue: { deviceId: LIGHT_ID, key: 'light.brightness' } },
    })
    expect(call().typeArguments).toBeUndefined()
  })

  it('clears an argument literal and keeps the others', async () => {
    serve()
    seed([entryEdge({
      Light: { type: 'literal', literalValue: { deviceId: LIGHT_ID, key: 'light.isOn' } },
      Note: { type: 'literal', literalValue: 'hi' },
    })])
    const user = setupUser()
    render(<NodeConfigPanel />)

    await user.click(await screen.findByTestId('subworkflow-argument-Light-clear'))

    expect(edgeE1().mappings).toEqual({ Note: { type: 'literal', literalValue: 'hi' } })
  })

  it('narrows a channel atom input to devices of its type and the members of its channel list', async () => {
    serve()
    seed([entryEdge()])
    const user = setupUser()
    render(<NodeConfigPanel />)

    await waitFor(() => expect(screen.getByRole('combobox', { name: /Plug \(device\)/ })).not.toHaveAttribute('aria-disabled', 'true'))
    await user.click(screen.getByRole('combobox', { name: /Plug \(device\)/ }))
    const devices = within(await screen.findByRole('listbox'))
    expect(devices.getAllByRole('option').map((o) => o.textContent)).toEqual(['Balcony Outlet'])
    await user.click(devices.getByRole('option', { name: 'Balcony Outlet' }))

    await waitFor(() => expect(screen.getByRole('combobox', { name: /Plug \(property\)/ })).not.toHaveAttribute('aria-disabled', 'true'))
    await user.click(screen.getByRole('combobox', { name: /Plug \(property\)/ }))
    const keys = within(await screen.findByRole('listbox'))
    expect(keys.getAllByRole('option').map((o) => o.textContent)).toEqual(['Channel: Left', 'Channel: Right'])
    await user.click(keys.getByRole('option', { name: 'Channel: Right' }))

    expect(edgeE1().mappings.Plug).toEqual({ type: 'literal', literalValue: { deviceId: OUTLET_ID, key: 'outlet.channels[2].isOn' } })
    expect(call().typeArguments).toBeUndefined()
  })
})
