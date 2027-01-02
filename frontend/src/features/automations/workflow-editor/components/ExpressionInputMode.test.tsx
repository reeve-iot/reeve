import { describe, expect, it } from 'vitest'
import { screen } from '@testing-library/react'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import { render } from '../../../../test/render'
import { SEEDED_BLOCK_TYPES } from '../../../../test/seededBlockTypes'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { NodeConfigPanel } from './NodeConfigPanel'

function open(configuration: Record<string, string | boolean>) {
  seedWorkflowEditorStore({
    selectedNodeId: 'n1',
    blockTypes: SEEDED_BLOCK_TYPES,
    nodes: [
      { id: WORKFLOW_INPUT_NODE_ID, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
      { id: 'n1', blockTypeId: 'WaitForProperty', position: { x: 300, y: 0 }, configuration },
    ],
  })
  render(<NodeConfigPanel />)
}

const stored = () => useWorkflowEditorStore.getState().nodes.find((n) => n.id === 'n1')!.configuration

describe('the mode an input that takes only an expression opens in', () => {
  it('is Expression on a new block, which stores nothing until something is written', async () => {
    open({})

    expect(screen.getByTestId('mode-expression-Predicate')).toHaveAttribute('aria-pressed', 'true')
    expect(await screen.findByLabelText('Predicate expression')).toBeInTheDocument()
    expect(stored()).toEqual({})
  })

  it('is Expression for a stored expression', () => {
    open({ Predicate: 'expr:${value} < 5' })

    expect(screen.getByTestId('mode-expression-Predicate')).toHaveAttribute('aria-pressed', 'true')
    expect(stored()).toEqual({ Predicate: 'expr:${value} < 5' })
  })

  it('stays Value for a stored text, which is kept as it was saved', () => {
    open({ Predicate: 'warm' })

    expect(screen.getByTestId('mode-value-Predicate')).toHaveAttribute('aria-pressed', 'true')
    expect(stored()).toEqual({ Predicate: 'warm' })
  })

  it('stays Value for an input that takes a plain value', () => {
    open({})

    expect(screen.getByTestId('mode-value-TimeoutSeconds')).toHaveAttribute('aria-pressed', 'true')
  })
})
