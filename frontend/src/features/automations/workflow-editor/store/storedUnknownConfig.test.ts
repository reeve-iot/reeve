import { describe, expect, it } from 'vitest'
import { readStoredDefinitionText } from '@reeve-iot/workflow-core'
import { SEEDED_BLOCK_TYPES } from '../../../../test/seededBlockTypes'
import { useWorkflowEditorStore } from './workflowEditorStore'

const DEFINITION_JSON = JSON.stringify({
  nodes: [
    { id: '__workflow_input__', blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
    {
      id: 'wait', blockTypeId: 'WaitTemplate', position: { x: 200, y: 0 },
      configuration: { Expression: 'expr:1 == 1', TimeoutSeconds: 30, PollIntervalSecondsOverride: 7 },
    },
  ],
  edges: [{ id: 'e', sourceNodeId: '__workflow_input__', targetNodeId: 'wait', mappings: {} }],
})

const waitTemplate = {
  blockTypeId: 'WaitTemplate',
  displayName: 'Wait For Template',
  description: '',
  category: 'Control Flow',
  inputs: [
    { name: 'Expression', displayName: 'Expression', type: 'Expression<Boolean>', isRequired: true },
    { name: 'TimeoutSeconds', displayName: 'Timeout (s)', type: 'Int', isRequired: true },
  ],
  outputs: [],
  hasDynamicPorts: false,
  configurationSchema: [],
  subCanvasNames: [],
  subCanvasInputs: {},
  subCanvasOutputs: {},
}

describe('a stored config key the block no longer declares', () => {
  it('raises no finding and stays in the definition', () => {
    const store = useWorkflowEditorStore.getState()
    store.setBlockTypes([...SEEDED_BLOCK_TYPES, waitTemplate])
    store.loadStoredWorkflow(readStoredDefinitionText(DEFINITION_JSON))

    const state = useWorkflowEditorStore.getState()

    expect([...state.validateStructureFindings(), ...state.validateWorkflowFindings()]).toEqual([])
    expect(state.nodes.find((node) => node.id === 'wait')?.configuration.PollIntervalSecondsOverride).toBe(7)
  })
})
