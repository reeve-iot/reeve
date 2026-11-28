import { beforeEach, describe, expect, it } from 'vitest'
import { screen } from '@testing-library/react'
import { render } from '../../../../test/render'
import { WorkflowCanvas } from './WorkflowCanvas'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { describeUnavailableScriptBlock } from '../../scriptingSwitch'

const scriptNode = { id: 's1', blockTypeId: 'CSharpScript', position: { x: 0, y: 0 }, configuration: { Code: 'return;' } }

beforeEach(() => {
  useWorkflowEditorStore.setState({
    nodes: [scriptNode],
    edges: [],
    canvasStack: [],
    selectedNodeId: null,
    selectedEdgeId: null,
    blockTypes: [],
    pan: { x: 0, y: 0 },
    zoom: 1,
    workflowInputParams: [],
    workflowOutputParams: [],
  })
})

describe('WorkflowCanvas — a stored block the host no longer offers', () => {
  it('draws the script block as a placeholder in the host wording', () => {
    render(<WorkflowCanvas onCanvasClick={() => {}} describeUnavailableBlock={describeUnavailableScriptBlock} />)

    expect(screen.getByTestId('workflow-node-CSharpScript')).toHaveAttribute('data-unavailable', 'true')
    expect(screen.getByText('⚠ C# script (scripting off)')).toBeInTheDocument()
    expect(screen.getByTestId('workflow-node-unavailable-s1')).toHaveTextContent(/Select the block and press Delete to save the workflow without it/)
  })

  it('keeps the library wording where the host gives none', () => {
    render(<WorkflowCanvas onCanvasClick={() => {}} readOnly />)

    expect(screen.getByText('⚠ Unavailable block')).toBeInTheDocument()
  })
})
