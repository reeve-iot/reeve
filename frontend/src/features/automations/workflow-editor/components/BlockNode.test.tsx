import { describe, it, expect, beforeEach } from 'vitest'
import { screen } from '@testing-library/react'
import { render } from '../../../../test/render'
import { BlockNode } from './BlockNode'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import type { WorkflowBlockTypeResponse } from '../../../../contracts/generated/automations'
import { queryClient } from '../../../../lib/queryClient'
import { queryKeys } from '../../../../lib/queryKeys'

const makeBlockType = (
  o: Partial<WorkflowBlockTypeResponse> & { blockTypeId: string },
): WorkflowBlockTypeResponse => ({
  blockTypeId: o.blockTypeId,
  displayName: o.displayName ?? o.blockTypeId,
  description: '',
  category: 'ControlFlow',
  inputs: o.inputs ?? [],
  outputs: o.outputs ?? [],
  hasDynamicPorts: false,
  supportsDeclaredOutputs: o.supportsDeclaredOutputs ?? false,
  configurationSchema: [],
  subCanvasNames: o.subCanvasNames ?? ['Then', 'Else'],
  subCanvasInputs: o.subCanvasInputs ?? {},
  subCanvasOutputs: o.subCanvasOutputs ?? {},
})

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

const noop = () => {}
const baseProps = {
  isSelected: false,
  isConnecting: false,
  onDragStart: noop,
  onConnectionStart: noop as (nodeId: string, x: number, y: number) => void,
  onConnectionEnd: noop as (nodeId: string) => void,
  onSelect: noop,
}

describe('BlockNode — ports the side panel owns', () => {
  beforeEach(() => {
    resetStore()
  })

  it('does not draw a WorkflowId input port on a Run Sub-Workflow node (it is the side-panel picker)', () => {
    const subWorkflowBlockType = makeBlockType({
      blockTypeId: 'SubWorkflow',
      displayName: 'Run Sub-Workflow',
      category: 'Workflow',
      subCanvasNames: [],
      inputs: [{ name: 'WorkflowId', displayName: 'Workflow ID', type: 'String', isRequired: true }],
    })
    const subNode = {
      id: 'sub1',
      blockTypeId: 'SubWorkflow',
      position: { x: 360, y: 160 },
      configuration: { WorkflowId: '776de767-a79c-4bc1-aeb5-fa08bc2c3b8f' },
    }
    useWorkflowEditorStore.setState({ blockTypes: [subWorkflowBlockType], nodes: [subNode], edges: [] })

    render(
      <svg>
        <BlockNode node={subNode} {...baseProps} />
      </svg>,
    )

    expect(screen.queryByTestId('workflow-port-sub1-input-WorkflowId')).not.toBeInTheDocument()
  })

})

describe('BlockNode — Run Sub-Workflow output port dedup', () => {
  beforeEach(() => {
    resetStore()
  })

  it('does not duplicate an output port that is both a child output param and a passthrough name', () => {
    const subWorkflowBlockType = makeBlockType({
      blockTypeId: 'SubWorkflow',
      displayName: 'Run Sub-Workflow',
      category: 'Workflow',
      subCanvasNames: [],
      inputs: [{ name: 'WorkflowId', displayName: 'Workflow ID', type: 'String', isRequired: true }],
    })
    const childId = 'child-wf-dedup-test'
    queryClient.setQueryData(queryKeys.workflow(childId), {
      id: childId,
      name: 'Child Workflow',
      inputParametersJson: '[]',
      outputParametersJson: JSON.stringify([
        { name: 'result', displayName: 'Result', type: 'Number', isRequired: false },
      ]),
    })
    const subNode = {
      id: 'sub-dedup-1',
      blockTypeId: 'SubWorkflow',
      position: { x: 0, y: 0 },
      configuration: { WorkflowId: childId },
      passthrough: ['result'],
    }
    useWorkflowEditorStore.setState({ blockTypes: [subWorkflowBlockType], nodes: [subNode], edges: [] })

    render(
      <svg>
        <BlockNode node={subNode} {...baseProps} />
      </svg>,
    )

    const handles = screen.getAllByTestId('workflow-port-sub-dedup-1-output-result')
    expect(handles).toHaveLength(1)
  })
})

describe('BlockNode — Run Sub-Workflow exposes the child workflow inputs as ports', () => {
  beforeEach(() => {
    resetStore()
  })

  it('exposes the selected child workflow declared inputs as input ports (live-resolved)', () => {
    const subWorkflowBlockType = makeBlockType({
      blockTypeId: 'SubWorkflow',
      displayName: 'Run Sub-Workflow',
      category: 'Workflow',
      subCanvasNames: [],
      inputs: [{ name: 'WorkflowId', displayName: 'Workflow ID', type: 'String', isRequired: true }],
    })
    const childId = '776de767-a79c-4bc1-aeb5-fa08bc2c3b8f'
    queryClient.setQueryData(queryKeys.workflow(childId), {
      id: childId,
      name: 'Set a cover',
      inputParametersJson: JSON.stringify([
        { name: 'Cover', displayName: 'Cover', type: 'Device', isRequired: true },
        { name: 'Position', displayName: 'Position', type: 'number', isRequired: true },
      ]),
    })
    const subNode = {
      id: 'sub1',
      blockTypeId: 'SubWorkflow',
      position: { x: 0, y: 0 },
      configuration: { WorkflowId: childId },
    }
    useWorkflowEditorStore.setState({ blockTypes: [subWorkflowBlockType], nodes: [subNode], edges: [] })

    render(
      <svg>
        <BlockNode node={subNode} {...baseProps} />
      </svg>,
    )

    expect(screen.getByTestId('workflow-port-sub1-input-Cover')).toBeInTheDocument()
    expect(screen.getByTestId('workflow-port-sub1-input-Position')).toBeInTheDocument()
    expect(screen.queryByTestId('workflow-port-sub1-input-WorkflowId')).not.toBeInTheDocument()
  })
})
