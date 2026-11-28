import { describe, expect, it } from 'vitest'
import { screen } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import type { WorkflowBlockTypeResponse } from '../../../../contracts/generated/automations'
import { render } from '../../../../test/render'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { NodeConfigPanel } from './NodeConfigPanel'

const block = (blockTypeId: string, rest: Partial<WorkflowBlockTypeResponse>): WorkflowBlockTypeResponse => ({
  blockTypeId, displayName: blockTypeId, description: '', category: 'Test', inputs: [], outputs: [], hasDynamicPorts: false,
  configurationSchema: [], subCanvasNames: [], subCanvasInputs: {}, subCanvasOutputs: {}, supportsDeclaredOutputs: false, ...rest,
})

const BLOCK_TYPES = [
  block('Source', { outputs: [{ name: 'Payload', displayName: 'Payload', type: 'Json?', isRequired: false }] }),
  block('Sink', {
    inputs: [{ name: 'Amount', displayName: 'Amount', type: 'Number', isRequired: false }],
    configurationSchema: [{ name: 'Amount', label: 'Amount', type: 'Number', required: false, defaultValue: null, description: null }],
  }),
]

const seed = (sinkConfiguration: Record<string, unknown>, withWire: boolean) =>
  seedWorkflowEditorStore({
    blockTypes: BLOCK_TYPES,
    selectedNodeId: 'sink',
    nodes: [
      { id: 'source', blockTypeId: 'Source', position: { x: 0, y: 0 }, configuration: {}, passthrough: [] },
      { id: 'sink', blockTypeId: 'Sink', position: { x: 200, y: 0 }, configuration: sinkConfiguration, passthrough: [] },
    ],
    edges: withWire ? [{ id: 'e1', sourceNodeId: 'source', targetNodeId: 'sink', mappings: {} }] : [],
  })

describe('the node panel draws the projection controls under an expression configuration value', () => {
  it('writes the jsonPath call over the Json output wired in as the field value', async () => {
    const user = setupUser()
    seed({ Amount: 'expr:' }, true)
    render(<NodeConfigPanel />)

    await user.type(screen.getByRole('textbox', { name: 'Projection path' }), '$.count')
    await user.click(screen.getByRole('button', { name: 'Write expression' }))

    expect(useWorkflowEditorStore.getState().nodes.find((n) => n.id === 'sink')?.configuration.Amount)
      .toBe('expr:jsonPath(${previous.source.Payload}, "$.count", "Number")')
  })

  it('draws none when no wire brings a Json output', () => {
    seed({ Amount: 'expr:' }, false)
    render(<NodeConfigPanel />)

    expect(screen.queryByTestId('projection-fields')).not.toBeInTheDocument()
  })

  it('draws none for a value that is not an expression', () => {
    seed({ Amount: 3 }, true)
    render(<NodeConfigPanel />)

    expect(screen.queryByTestId('projection-fields')).not.toBeInTheDocument()
  })
})
