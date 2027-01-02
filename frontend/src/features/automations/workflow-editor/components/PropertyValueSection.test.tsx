import { describe, expect, it } from 'vitest'
import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import type { WorkflowEdge, WorkflowNode } from '@reeve-iot/workflow-core'
import { CapabilityKind } from '../../../../contracts/capabilityAvailability'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { SEEDED_BLOCK_TYPES } from '../../../../test/seededBlockTypes'
import { setupUser } from '../../../../test/userEvent'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { NodeConfigPanel } from './NodeConfigPanel'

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
      { key: 'light.brightness', kind: CapabilityKind.Number, controllable: true, label: 'Brightness', unit: 'percent' },
    ],
  },
}

const target = (key: string): WorkflowEdge['mappings'] => ({ Target: { type: 'literal', literalValue: { deviceId: LIGHT_ID, key } } })

function open(node: Partial<WorkflowNode>, mappings: WorkflowEdge['mappings']) {
  server.use(http.get('/api/devices', () => HttpResponse.json([LIGHT])))
  seedWorkflowEditorStore({
    selectedNodeId: 'n1',
    nodes: [
      { id: WORKFLOW_INPUT_NODE_ID, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
      { id: 'n1', blockTypeId: 'SetProperty', position: { x: 300, y: 0 }, configuration: {}, ...node },
    ],
    edges: [{ id: 'e1', sourceNodeId: WORKFLOW_INPUT_NODE_ID, targetNodeId: 'n1', mappings }],
    blockTypes: SEEDED_BLOCK_TYPES,
    workflowInputParams: [],
    workflowOutputParams: [],
    canvasStack: [],
  })
  render(<NodeConfigPanel />)
}

const configuration = () => useWorkflowEditorStore.getState().nodes.find((n) => n.id === 'n1')!.configuration
const mappings = () => useWorkflowEditorStore.getState().edges[0].mappings

async function choose(user: ReturnType<typeof setupUser>, combobox: RegExp, option: string) {
  await waitFor(() => expect(screen.getByRole('combobox', { name: combobox })).not.toHaveAttribute('aria-disabled', 'true'))
  await user.click(screen.getByRole('combobox', { name: combobox }))
  await user.click(within(await screen.findByRole('listbox')).getByRole('option', { name: option }))
}

describe('the value of a Set Property block', () => {
  it('asks for the property first, then takes a number for a number property', async () => {
    const user = setupUser()
    open({}, {})
    expect(await screen.findByTestId('property-value-needs-target')).toHaveTextContent('Choose the property first')

    await choose(user, /Target \(device\)/, 'Kitchen Light')
    await choose(user, /Target \(property\)/, 'Brightness')
    await user.type(await screen.findByTestId('port-value-input-Value'), '40')

    expect(configuration()).toEqual({ Value: 40 })
    expect(mappings()).toEqual(target('light.brightness'))
  })

  it('leaves an on/off value open until one is chosen, and takes off with one choice', async () => {
    const user = setupUser()
    open({ typeArguments: { T: 'Boolean' } }, target('light.isOn'))

    const value = await screen.findByRole('combobox', { name: 'Value' })
    expect(value).not.toHaveTextContent(/On|Off/)
    expect(configuration()).toEqual({})
    await choose(user, /^Value$/, 'Off')

    expect(configuration()).toEqual({ Value: false })
    expect(screen.getByRole('combobox', { name: 'Value' })).toHaveTextContent('Off')
  })

  it('takes an expression', async () => {
    const user = setupUser()
    open({ typeArguments: { T: 'Number' } }, target('light.brightness'))

    await user.click(await screen.findByTestId('mode-expression-Value'))

    expect(configuration()).toEqual({ Value: 'expr:' })
    expect(await screen.findByLabelText('Value expression')).toBeInTheDocument()
  })

  it('edits a value stored on the connection there, in one field', async () => {
    const user = setupUser()
    open({ typeArguments: { T: 'Number' } }, { ...target('light.brightness'), Value: { type: 'literal', literalValue: 40 } })

    const field = await screen.findByTestId('port-value-input-Value')
    await user.clear(field)
    await user.type(field, '55')

    expect(mappings().Value).toEqual({ type: 'literal', literalValue: 55 })
    expect(configuration()).toEqual({})
  })

  it('says that a connection gives the value', async () => {
    open({ typeArguments: { T: 'Number' } }, { ...target('light.brightness'), Value: { type: 'direct', sourceOutputName: 'Level' } })

    expect(await screen.findByTestId('port-value-editor-Value')).toHaveTextContent('Driven by an incoming connection')
  })

  it('names a stored value that does not fit the property', async () => {
    open({ typeArguments: { T: 'Boolean' }, configuration: { Value: 'warm' } }, target('light.isOn'))

    expect(await screen.findByTestId('port-value-refused-Value')).toHaveTextContent('"warm"')
  })
})
