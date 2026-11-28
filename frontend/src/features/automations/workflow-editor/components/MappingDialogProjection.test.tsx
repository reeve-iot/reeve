import { describe, expect, it, vi } from 'vitest'
import { screen } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import type { WorkflowBlockTypeResponse } from '../../../../contracts/generated/automations'
import { render } from '../../../../test/render'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { MappingDialog } from './MappingDialog'

const block = (blockTypeId: string, rest: Partial<WorkflowBlockTypeResponse>): WorkflowBlockTypeResponse => ({
  blockTypeId, displayName: blockTypeId, description: '', category: 'Test', inputs: [], outputs: [], hasDynamicPorts: false,
  configurationSchema: [], subCanvasNames: [], subCanvasInputs: {}, subCanvasOutputs: {}, supportsDeclaredOutputs: false, ...rest,
})

const BLOCK_TYPES = [
  block('Source', { outputs: [{ name: 'Payload', displayName: 'Payload', type: 'Json?', isRequired: false }] }),
  block('Sink', {
    inputs: [
      { name: 'Amount', displayName: 'Amount', type: 'Number', isRequired: false },
      { name: 'Label', displayName: 'Label', type: 'String', isRequired: false },
    ],
  }),
]

const NODES = [
  { id: 'source', blockTypeId: 'Source', position: { x: 0, y: 0 }, configuration: {}, passthrough: [] },
  { id: 'sink', blockTypeId: 'Sink', position: { x: 200, y: 0 }, configuration: {}, passthrough: [] },
]

const edgeWith = (mappings: Record<string, unknown>) => [
  { id: 'e1', sourceNodeId: 'source', targetNodeId: 'sink', mappings },
]

const savedMappings = () => useWorkflowEditorStore.getState().edges[0].mappings

describe('the mapping dialog draws the projection controls', () => {
  it('on a wire from a Json output, and stores the projection the author writes when the mappings are saved', async () => {
    const user = setupUser()
    seedWorkflowEditorStore({
      blockTypes: BLOCK_TYPES, nodes: NODES,
      edges: edgeWith({ Amount: { type: 'direct', sourceOutputName: 'Payload' } }),
    })
    render(<MappingDialog edgeId="e1" onClose={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: 'Projection path' }), '$.count')
    await user.click(screen.getByRole('button', { name: 'Save Mappings' }))

    expect(savedMappings().Amount).toEqual({ type: 'direct', sourceOutputName: 'Payload', projection: { path: '$.count' } })
  })

  it('stores the jsonText mode with the path', async () => {
    const user = setupUser()
    seedWorkflowEditorStore({
      blockTypes: BLOCK_TYPES, nodes: NODES,
      edges: edgeWith({ Label: { type: 'direct', sourceOutputName: 'Payload', projection: { path: '$' } } }),
    })
    render(<MappingDialog edgeId="e1" onClose={vi.fn()} />)

    await user.click(screen.getByRole('switch', { name: 'Read as JSON text' }))
    await user.click(screen.getByRole('button', { name: 'Save Mappings' }))

    expect(savedMappings().Label).toEqual({
      type: 'direct', sourceOutputName: 'Payload', projection: { path: '$', mode: 'jsonText' },
    })
  })

  it('draws none on a wire whose source is not a Json output', () => {
    seedWorkflowEditorStore({
      blockTypes: [
        block('Source', { outputs: [{ name: 'Text', displayName: 'Text', type: 'String', isRequired: false }] }),
        BLOCK_TYPES[1],
      ],
      nodes: NODES,
      edges: edgeWith({ Label: { type: 'direct', sourceOutputName: 'Text' } }),
    })
    render(<MappingDialog edgeId="e1" onClose={vi.fn()} />)

    expect(screen.queryByTestId('projection-fields')).not.toBeInTheDocument()
  })

  it('in Expression mode, and stores the jsonPath call it writes as the literal', async () => {
    const user = setupUser()
    seedWorkflowEditorStore({
      blockTypes: BLOCK_TYPES, nodes: NODES,
      edges: edgeWith({ Amount: { type: 'literal', literalValue: 'expr:' } }),
    })
    render(<MappingDialog edgeId="e1" onClose={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: 'Projection path' }), '$.count')
    await user.click(screen.getByRole('button', { name: 'Write expression' }))
    await user.click(screen.getByRole('button', { name: 'Save Mappings' }))

    expect(savedMappings().Amount).toEqual({
      type: 'literal', literalValue: 'expr:jsonPath(${previous.source.Payload}, "$.count", "Number")',
    })
  })
})
