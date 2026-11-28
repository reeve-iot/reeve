import { describe, it, expect, beforeEach } from 'vitest'
import { screen } from '@testing-library/react'
import { render } from '../../../test/render'
import { WorkflowCanvas } from './components/WorkflowCanvas'
import { useWorkflowEditorStore } from './store/workflowEditorStore'
import type { WorkflowBlockTypeResponse } from '../../../contracts/generated/automations'

const tryCatchBlockType: WorkflowBlockTypeResponse = {
  blockTypeId: 'TryCatch',
  displayName: 'Try / Catch',
  description: 'Try Catch block',
  category: 'Control Flow',
  inputs: [],
  outputs: [
    { name: 'CaughtError', displayName: 'Caught Error', type: 'Boolean', isRequired: false },
    { name: 'ErrorMessage', displayName: 'Error Message', type: 'String', isRequired: false },
  ],
  configurationSchema: [],
  subCanvasNames: ['Try', 'Catch', 'Finally'],
  subCanvasInputs: {
    Catch: [{ name: 'Message', displayName: 'Error Message', type: 'String', isRequired: false }],
  },
  subCanvasOutputs: {},
  hasDynamicPorts: false,
}

function resetStore() {
  useWorkflowEditorStore.setState({
    nodes: [],
    edges: [],
    canvasStack: [],
    selectedNodeId: null,
    selectedEdgeId: null,
    blockTypes: [],
    pan: { x: 0, y: 0 },
    zoom: 1,
    workflowInputParams: [],
    workflowOutputParams: [],
    isPaletteDragActive: false,
    quickAddBlockTypeId: null,
    isDirty: false,
  })
}

beforeEach(() => {
  resetStore()
})

describe('WorkflowCanvas — TryCatch node', () => {
  it('renders a sub-canvas entry button for each TryCatch branch (Try / Catch / Finally)', () => {
    useWorkflowEditorStore.setState({
      blockTypes: [tryCatchBlockType],
      nodes: [
        {
          id: 'node1',
          blockTypeId: 'TryCatch',
          position: { x: 100, y: 100 },
          configuration: {},
        },
      ],
      edges: [],
    })

    render(<WorkflowCanvas onCanvasClick={() => {}} />)

    expect(screen.getByText(/Enter: Try/)).toBeInTheDocument()
    expect(screen.getByText(/Enter: Catch/)).toBeInTheDocument()
    expect(screen.getByText(/Enter: Finally/)).toBeInTheDocument()
  })
})
