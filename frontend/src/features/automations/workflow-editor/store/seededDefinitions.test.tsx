import { describe, it, expect, beforeEach } from 'vitest'
import { screen } from '@testing-library/react'
import { render } from '../../../../test/render'
import { BlockNode } from '../components/BlockNode'
import { useWorkflowEditorStore, WORKFLOW_INPUT_NODE_ID } from './workflowEditorStore'
import { WORKFLOW_INPUT_BLOCK_TYPE_ID } from '../types/workflow'
import type { WorkflowParameter } from '../types/workflow'
import { readStoredDefinitionText } from '@reeve-iot/workflow-core'
import { SEEDED_BLOCK_TYPES } from '../../../../test/seededBlockTypes'
import {
  RADIATOR_THRESHOLD_DEFINITION_JSON,
  RADIATOR_THRESHOLD_INPUT_PARAMS_JSON,
  NIGHT_ESCAPE_DEFINITION_JSON,
  NIGHT_ESCAPE_INPUT_PARAMS_JSON,
  LEAK_RESPONSE_DEFINITION_JSON,
  LEAK_RESPONSE_INPUT_PARAMS_JSON,
  EVENING_ROUTINE_DEFINITION_JSON,
  EVENING_ROUTINE_INPUT_PARAMS_JSON,
} from './seededDefinitions.fixtures'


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

function blockingFindings(): string[] {
  const state = useWorkflowEditorStore.getState()
  return [...state.validateStructureFindings(), ...state.validateWorkflowFindings()].map((f) => {
    const canvas = (f.canvasPath ?? []).map((s) => `${s.nodeId}.${s.branchName}`).join('/')
    return `${f.ruleId ?? 'host-rule'} [${canvas}] ${f.nodeId ?? ''}: ${f.message}`
  })
}

function loadSeededWorkflow(definitionJson: string, inputParamsJson: string): void {
  const store = useWorkflowEditorStore.getState()
  const inputParams = JSON.parse(inputParamsJson) as WorkflowParameter[]
  store.setWorkflowParams(inputParams, [])
  store.loadStoredWorkflow(readStoredDefinitionText(definitionJson))
  store.setWorkflowParams(inputParams, [])
}

const baseBlockNodeProps = {
  isSelected: false,
  isConnecting: false,
  onDragStart: () => {},
  onConnectionStart: (() => {}) as (nodeId: string, x: number, y: number) => void,
  onConnectionEnd: (() => {}) as (nodeId: string) => void,
  onSelect: () => {},
}

describe('seeded demo workflow definitions render clean in the editor', () => {
  beforeEach(() => {
    resetStore()
    useWorkflowEditorStore.getState().setBlockTypes(SEEDED_BLOCK_TYPES)
  })

  describe('"Climate guard (radiator)"', () => {
    const load = () => loadSeededWorkflow(RADIATOR_THRESHOLD_DEFINITION_JSON, RADIATOR_THRESHOLD_INPUT_PARAMS_JSON)

    it('has no blocking finding with the root canvas open', () => {
      load()
      expect(blockingFindings()).toEqual([])
    })

    it('has no blocking finding with the Then branch open', () => {
      load()
      useWorkflowEditorStore.getState().enterSubCanvas('ifn', 'Then')
      expect(blockingFindings()).toEqual([])
    })

    it('exposes the IfElse passthrough devices as branch WorkflowInput output ports', () => {
      load()
      useWorkflowEditorStore.getState().enterSubCanvas('ifn', 'Then')

      const inputNode = useWorkflowEditorStore.getState().nodes.find((n) => n.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID)
      expect(inputNode, 'the Then branch has a WorkflowInput entry node').toBeDefined()

      render(
        <svg>
          <BlockNode node={inputNode!} {...baseBlockNodeProps} />
        </svg>,
      )

      for (const forwarded of ['Radiator', 'Setpoint', 'ReadingValue']) {
        expect(
          screen.getByTestId(`workflow-port-${inputNode!.id}-output-${forwarded}`),
          `passthrough '${forwarded}' must be a sub-canvas input source`,
        ).toBeInTheDocument()
      }
    })
  })

  describe('"Emergency response (visual)"', () => {
    const load = () => loadSeededWorkflow(NIGHT_ESCAPE_DEFINITION_JSON, NIGHT_ESCAPE_INPUT_PARAMS_JSON)

    it('has no blocking finding with the root canvas open', () => {
      load()
      expect(blockingFindings()).toEqual([])
    })

    it.each(['Then', 'Else'])('has no blocking finding with the %s branch open', (branch) => {
      load()
      useWorkflowEditorStore.getState().enterSubCanvas('ifn', branch)
      expect(blockingFindings()).toEqual([])
    })

    it('exposes all five IfElse passthrough devices as branch WorkflowInput output ports', () => {
      load()
      useWorkflowEditorStore.getState().enterSubCanvas('ifn', 'Then')

      const inputNode = useWorkflowEditorStore.getState().nodes.find((n) => n.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID)
      expect(inputNode).toBeDefined()

      render(
        <svg>
          <BlockNode node={inputNode!} {...baseBlockNodeProps} />
        </svg>,
      )

      for (const forwarded of ['Scene', 'Siren', 'EscapeLight', 'Cover', 'Lock']) {
        expect(
          screen.getByTestId(`workflow-port-${inputNode!.id}-output-${forwarded}`),
          `passthrough '${forwarded}' must be a sub-canvas input source`,
        ).toBeInTheDocument()
      }
    })
  })

  describe('"Emergency response (water leak)"', () => {
    const load = () => loadSeededWorkflow(LEAK_RESPONSE_DEFINITION_JSON, LEAK_RESPONSE_INPUT_PARAMS_JSON)

    it('has no blocking finding with the root canvas open', () => {
      load()
      expect(blockingFindings()).toEqual([])
    })
  })

  describe('"Evening routine"', () => {
    const load = () => loadSeededWorkflow(EVENING_ROUTINE_DEFINITION_JSON, EVENING_ROUTINE_INPUT_PARAMS_JSON)

    it('has no blocking finding with the root canvas open', () => {
      load()
      expect(blockingFindings()).toEqual([])
    })
  })
})

const ITERATE_DEFINITION_JSON = JSON.stringify({
  nodes: [
    { id: '__workflow_input__', blockTypeId: 'WorkflowInput', position: { x: 50, y: 160 }, configuration: {} },
    {
      id: 'iter', blockTypeId: 'IterateOver', position: { x: 360, y: 160 }, configuration: {},
      subCanvases: {
        Body: {
          nodes: [
            { id: '__workflow_input__', blockTypeId: 'WorkflowInput', position: { x: 50, y: 160 }, configuration: {} },
            { id: 'b_set', blockTypeId: 'SetProperty', position: { x: 360, y: 160 }, configuration: {} },
          ],
          edges: [{
            id: 'e___workflow_input___b_set', sourceNodeId: '__workflow_input__', targetNodeId: 'b_set',
            mappings: { Target: { type: 'direct', sourceOutputName: 'Item' }, Value: { type: 'literal', literalValue: false } },
          }],
        },
      },
    },
  ],
  edges: [{
    id: 'e___workflow_input___iter', sourceNodeId: '__workflow_input__', targetNodeId: 'iter',
    mappings: { Collection: { type: 'direct', sourceOutputName: 'Lights' } },
  }],
})

const ITERATE_INPUT_PARAMS_JSON = JSON.stringify([
  { name: 'Lights', displayName: 'Lights', type: 'Collection<Property<Boolean>>', isRequired: true },
])

describe('an IterateOver body renders clean in the editor', () => {
  beforeEach(() => {
    resetStore()
    useWorkflowEditorStore.getState().setBlockTypes(SEEDED_BLOCK_TYPES)
  })

  const load = () => loadSeededWorkflow(ITERATE_DEFINITION_JSON, ITERATE_INPUT_PARAMS_JSON)

  it('has no blocking finding with the root canvas open', () => {
    load()
    expect(blockingFindings()).toEqual([])
  })

  it('has no blocking finding with the IterateOver Body sub-canvas open', () => {
    load()
    useWorkflowEditorStore.getState().enterSubCanvas('iter', 'Body')
    expect(blockingFindings()).toEqual([])
  })

  it('exposes the IterateOver Body sub-canvas Item/Index ports on its WorkflowInput node', () => {
    load()
    useWorkflowEditorStore.getState().enterSubCanvas('iter', 'Body')

    const inputNode = useWorkflowEditorStore.getState().nodes.find((n) => n.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID)
    expect(inputNode, 'the Body sub-canvas has a WorkflowInput entry node').toBeDefined()

    render(
      <svg>
        <BlockNode node={inputNode!} {...baseBlockNodeProps} />
      </svg>,
    )

    for (const port of ['Index', 'Item']) {
      expect(
        screen.getByTestId(`workflow-port-${inputNode!.id}-output-${port}`),
        `the loop's '${port}' must be a sub-canvas input source`,
      ).toBeInTheDocument()
    }
  })
})

function loadSeededWorkflowMountOrder(definitionJson: string, inputParamsJson: string): void {
  const store = useWorkflowEditorStore.getState()
  const inputParams = JSON.parse(inputParamsJson) as WorkflowParameter[]
  store.loadStoredWorkflow(readStoredDefinitionText(definitionJson))
  useWorkflowEditorStore.getState().setWorkflowParams(inputParams, [])
}

describe('seeded demo workflows survive the real first-mount load order', () => {
  beforeEach(() => {
    resetStore()
    useWorkflowEditorStore.getState().setBlockTypes(SEEDED_BLOCK_TYPES)
  })

  describe.each([
    ['"Climate guard (radiator)"', RADIATOR_THRESHOLD_DEFINITION_JSON, RADIATOR_THRESHOLD_INPUT_PARAMS_JSON],
    ['"Emergency response (visual)"', NIGHT_ESCAPE_DEFINITION_JSON, NIGHT_ESCAPE_INPUT_PARAMS_JSON],
    ['"Emergency response (water leak)"', LEAK_RESPONSE_DEFINITION_JSON, LEAK_RESPONSE_INPUT_PARAMS_JSON],
    ['"Evening routine"', EVENING_ROUTINE_DEFINITION_JSON, EVENING_ROUTINE_INPUT_PARAMS_JSON],
  ])('%s', (_name, definitionJson, inputParamsJson) => {
    it('keeps the WorkflowInput node and its outgoing edges after a load-then-set-params mount', () => {
      loadSeededWorkflowMountOrder(definitionJson, inputParamsJson)

      const state = useWorkflowEditorStore.getState()
      expect(
        state.nodes.some((n) => n.id === WORKFLOW_INPUT_NODE_ID),
        'the WorkflowInput entry node must survive the first-mount load order',
      ).toBe(true)
      expect(
        state.edges.some((e) => e.sourceNodeId === WORKFLOW_INPUT_NODE_ID),
        'the edges wired FROM the WorkflowInput node must NOT be stripped on first mount',
      ).toBe(true)
    })

    it('has no blocking finding after a load-then-set-params mount', () => {
      loadSeededWorkflowMountOrder(definitionJson, inputParamsJson)
      expect(blockingFindings()).toEqual([])
    })
  })
})

describe('special-node lifecycle — WorkflowInput always present on root canvas', () => {
  beforeEach(() => {
    resetStore()
    useWorkflowEditorStore.getState().setBlockTypes(SEEDED_BLOCK_TYPES)
  })

  it('adds a WorkflowInput node on the root canvas even when none is loaded and no params are declared', () => {
    const store = useWorkflowEditorStore.getState()
    store.loadWorkflow({
      nodes: [{ id: 'read', blockTypeId: 'GetDeviceNumberProperty', position: { x: 0, y: 0 }, configuration: { CanonicalCapabilityKey: 'sensor.temperature', Device: 'dev-1' } }],
      edges: [],
    })
    useWorkflowEditorStore.getState().setWorkflowParams([], [])

    const state = useWorkflowEditorStore.getState()
    expect(state.nodes.some((n) => n.id === WORKFLOW_INPUT_NODE_ID)).toBe(true)
  })

  it('keeps the WorkflowInput node on the root canvas when all params are removed after a load', () => {
    loadSeededWorkflowMountOrder(RADIATOR_THRESHOLD_DEFINITION_JSON, RADIATOR_THRESHOLD_INPUT_PARAMS_JSON)
    expect(useWorkflowEditorStore.getState().nodes.some((n) => n.id === WORKFLOW_INPUT_NODE_ID)).toBe(true)

    useWorkflowEditorStore.getState().setWorkflowParams([], [])

    expect(useWorkflowEditorStore.getState().nodes.some((n) => n.id === WORKFLOW_INPUT_NODE_ID)).toBe(true)
  })
})
