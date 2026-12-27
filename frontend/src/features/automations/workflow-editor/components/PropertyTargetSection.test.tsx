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
import { NodeConfigPanel } from './NodeConfigPanel'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'

const LIGHT_ID = '11111111-1111-4111-8111-111111111111'
const OUTLET_ID = '22222222-2222-4222-8222-222222222222'

function device(id: string, friendlyName: string, deviceType: string, capabilities: unknown[]) {
  return {
    id,
    sourceId: `src-${id}`,
    friendlyName,
    deviceType,
    availability: 'Online',
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions' },
    unmappedProperties: [],
    availabilityDescriptor: { deviceType, capabilities },
  }
}

const LIGHT = device(LIGHT_ID, 'Kitchen Light', 'Light', [
  { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'On' },
  { key: 'light.brightness', kind: CapabilityKind.Number, controllable: true, label: 'Brightness', unit: 'percent' },
  { key: 'light.color', kind: CapabilityKind.Color, controllable: true, label: 'Colour' },
  { key: 'light.effect', kind: CapabilityKind.OpenEnum, controllable: false, label: 'Effect', allowedTokens: ['none'] },
  { key: 'light.rooms', kind: CapabilityKind.Toggle, controllable: true, label: 'Rooms' },
])
const OUTLET = device(OUTLET_ID, 'Balcony Outlet', 'Outlet', [
  {
    key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
    channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }, { number: 2, sourceId: 'two', label: 'State', controllable: true }],
  },
])

function serveDevices() {
  server.use(http.get('/api/devices', () => HttpResponse.json([LIGHT, OUTLET])))
}

const ENTRY: WorkflowNode = { id: WORKFLOW_INPUT_NODE_ID, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} }

function seed(node: Partial<WorkflowNode> & { blockTypeId: string }, edges: WorkflowEdge[]) {
  seedWorkflowEditorStore({
    selectedNodeId: 'n1',
    nodes: [ENTRY, { id: 'n1', position: { x: 300, y: 0 }, configuration: {}, ...node }],
    edges,
    blockTypes: SEEDED_BLOCK_TYPES,
    workflowInputParams: [],
    workflowOutputParams: [],
    canvasStack: [],
  })
}

const entryEdge = (mappings: WorkflowEdge['mappings'] = {}): WorkflowEdge =>
  ({ id: 'e1', sourceNodeId: WORKFLOW_INPUT_NODE_ID, targetNodeId: 'n1', mappings })

const state = () => useWorkflowEditorStore.getState()
const nodeN1 = () => state().nodes.find((n) => n.id === 'n1')!
const edgeE1 = () => state().edges.find((e) => e.id === 'e1')!

async function pick(user: ReturnType<typeof setupUser>, combobox: RegExp, option: string) {
  await waitFor(() => expect(screen.getByRole('combobox', { name: combobox })).not.toHaveAttribute('aria-disabled', 'true'))
  await user.click(screen.getByRole('combobox', { name: combobox }))
  await user.click(within(await screen.findByRole('listbox')).getByRole('option', { name: option }))
}

async function openProperties(user: ReturnType<typeof setupUser>) {
  await waitFor(() => expect(screen.getByRole('combobox', { name: /Target \(property\)/ })).not.toHaveAttribute('aria-disabled', 'true'))
  await user.click(screen.getByRole('combobox', { name: /Target \(property\)/ }))
  return within(await screen.findByRole('listbox'))
}

describe('PropertyTargetSection', () => {
  it('writes the picked target as a literal on the incoming wire and binds T from the key kind', async () => {
    serveDevices()
    seed({ blockTypeId: 'SetProperty' }, [entryEdge({ Value: { type: 'literal', literalValue: 40 } })])
    const user = setupUser()
    render(<NodeConfigPanel />)

    await pick(user, /Target \(device\)/, 'Kitchen Light')
    expect(edgeE1().mappings.Target).toBeUndefined()
    await pick(user, /Target \(property\)/, 'Brightness')

    expect(edgeE1().mappings).toEqual({
      Value: { type: 'literal', literalValue: 40 },
      Target: { type: 'literal', literalValue: { deviceId: LIGHT_ID, key: 'light.brightness' } },
    })
    expect(nodeN1().typeArguments).toEqual({ T: 'Number' })
  })

  it('offers a write only the keys that give a T and that a command can set', async () => {
    serveDevices()
    seed({ blockTypeId: 'SetProperty' }, [entryEdge({ Target: { type: 'literal', literalValue: { deviceId: LIGHT_ID, key: '' } } })])
    const user = setupUser()
    render(<NodeConfigPanel />)

    const listbox = await openProperties(user)
    expect(listbox.getAllByRole('option').map((o) => o.textContent)).toEqual(['On', 'Brightness'])
  })

  it('offers an adjustment only the writable numbers and binds no type', async () => {
    serveDevices()
    seed({ blockTypeId: 'AdjustProperty' }, [entryEdge()])
    const user = setupUser()
    render(<NodeConfigPanel />)

    await pick(user, /Target \(device\)/, 'Kitchen Light')
    const listbox = await openProperties(user)
    expect(listbox.getAllByRole('option').map((o) => o.textContent)).toEqual(['Brightness'])
    await user.click(listbox.getByRole('option', { name: 'Brightness' }))

    expect(edgeE1().mappings.Target).toEqual({ type: 'literal', literalValue: { deviceId: LIGHT_ID, key: 'light.brightness' } })
    expect(nodeN1().typeArguments).toBeUndefined()
  })

  it('offers a read the keys a command cannot set, and channel members by channel', async () => {
    serveDevices()
    seed({ blockTypeId: 'GetProperty' }, [entryEdge()])
    const user = setupUser()
    render(<NodeConfigPanel />)

    await pick(user, /Target \(device\)/, 'Kitchen Light')
    let listbox = await openProperties(user)
    expect(listbox.getAllByRole('option').map((o) => o.textContent)).toEqual(['On', 'Brightness', 'Effect'])
    await user.click(listbox.getByRole('option', { name: 'Effect' }))
    expect(nodeN1().typeArguments).toEqual({ T: 'String' })

    await user.click(screen.getByTestId('property-target-clear'))
    await pick(user, /Target \(device\)/, 'Balcony Outlet')
    listbox = await openProperties(user)
    expect(listbox.getAllByRole('option').map((o) => o.textContent)).toEqual(['Channel 1', 'Channel 2'])
    await user.click(listbox.getByRole('option', { name: 'Channel 2' }))
    expect(edgeE1().mappings.Target).toEqual({ type: 'literal', literalValue: { deviceId: OUTLET_ID, key: 'outlet.channels[2].isOn' } })
    expect(nodeN1().typeArguments).toEqual({ T: 'Boolean' })
  })

  it('draws the target only in its own section and the value literal on the wire as an editor of T', async () => {
    serveDevices()
    seed(
      { blockTypeId: 'SetProperty', typeArguments: { T: 'Boolean' } },
      [entryEdge({
        Target: { type: 'literal', literalValue: { deviceId: LIGHT_ID, key: 'light.isOn' } },
        Value: { type: 'literal', literalValue: 'true' },
      })],
    )
    render(<NodeConfigPanel />)

    await waitFor(() => expect(screen.getByRole('combobox', { name: /Target \(device\)/ })).toHaveTextContent('Kitchen Light'))
    expect(screen.queryByTestId('wire-literal-Target')).not.toBeInTheDocument()
    expect(screen.getByTestId('wire-literal-Value')).toHaveTextContent('The stored value "true" cannot be read as Boolean.')
  })

  it('shows the stored target and, with T bound, offers only keys giving that T', async () => {
    serveDevices()
    seed(
      { blockTypeId: 'WaitForProperty', typeArguments: { T: 'Boolean' } },
      [entryEdge({ Target: { type: 'literal', literalValue: { deviceId: LIGHT_ID, key: 'light.isOn' } } })],
    )
    const user = setupUser()
    render(<NodeConfigPanel />)

    await waitFor(() => expect(screen.getByRole('combobox', { name: /Target \(device\)/ })).toHaveTextContent('Kitchen Light'))
    expect(screen.getByRole('combobox', { name: /Target \(property\)/ })).toHaveTextContent('On')
    expect(screen.getByTestId('property-target-type')).toHaveTextContent(
      'Only properties that hold an on/off value are listed. To pick another kind, clear the target first.')

    const listbox = await openProperties(user)
    expect(listbox.getAllByRole('option').map((o) => o.textContent)).toEqual(['On'])
  })

  it('clears the target literal and T, keeping the other mappings', async () => {
    serveDevices()
    seed(
      { blockTypeId: 'SetProperty', typeArguments: { T: 'Boolean' } },
      [entryEdge({
        Target: { type: 'literal', literalValue: { deviceId: LIGHT_ID, key: 'light.isOn' } },
        Value: { type: 'literal', literalValue: true },
      })],
    )
    const user = setupUser()
    render(<NodeConfigPanel />)

    await user.click(await screen.findByTestId('property-target-clear'))

    expect(edgeE1().mappings).toEqual({ Value: { type: 'literal', literalValue: true } })
    expect(nodeN1().typeArguments).toBeUndefined()
  })

  it('asks for a wire on a node nothing feeds, rather than inventing one', async () => {
    serveDevices()
    seed({ blockTypeId: 'GetProperty' }, [])
    render(<NodeConfigPanel />)

    expect(await screen.findByTestId('property-target-needs-wire')).toHaveTextContent(/connect this block/i)
    expect(screen.queryByRole('combobox', { name: /Target \(device\)/ })).not.toBeInTheDocument()
    expect(state().edges).toEqual([])
  })

  it('shows a wired target as its source and offers no picker over it', async () => {
    serveDevices()
    seed({ blockTypeId: 'GetProperty' }, [entryEdge({ Target: { type: 'direct', sourceOutputName: 'Lamp' } })])
    render(<NodeConfigPanel />)

    expect(await screen.findByTestId('property-target-bound')).toHaveValue('↳ Lamp')
    expect(screen.queryByRole('combobox', { name: /Target \(device\)/ })).not.toBeInTheDocument()
  })

  it('clears a leftover T once the target is wired, keeping the wire', async () => {
    serveDevices()
    seed(
      { blockTypeId: 'GetProperty', typeArguments: { T: 'Boolean' } },
      [entryEdge({ Target: { type: 'direct', sourceOutputName: 'Level' } })],
    )
    const user = setupUser()
    render(<NodeConfigPanel />)

    expect(await screen.findByTestId('property-target-type')).toHaveTextContent(
      /still expects an on\/off value from the property chosen here before/)
    await user.click(screen.getByTestId('property-target-clear'))

    expect(nodeN1().typeArguments).toBeUndefined()
    expect(edgeE1().mappings).toEqual({ Target: { type: 'direct', sourceOutputName: 'Level' } })
    expect(screen.queryByTestId('property-target-clear')).not.toBeInTheDocument()
  })

  it('offers no clear on a wired target with no T', async () => {
    serveDevices()
    seed({ blockTypeId: 'GetProperty' }, [entryEdge({ Target: { type: 'direct', sourceOutputName: 'Lamp' } })])
    render(<NodeConfigPanel />)

    await screen.findByTestId('property-target-bound')
    expect(screen.queryByTestId('property-target-clear')).not.toBeInTheDocument()
  })
})
