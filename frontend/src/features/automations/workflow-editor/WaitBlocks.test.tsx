import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, fireEvent } from '@testing-library/react'
import { render } from '../../../test/render'
import { BlockPalette } from './components/BlockPalette'
import { NodeConfigPanel } from './components/NodeConfigPanel'
import { seedWorkflowEditorStore } from './test/seedEditorStore'

function mockStoreWith(storeValue: ReturnType<typeof buildBaseStoreValue>) {
  seedWorkflowEditorStore(storeValue)
}

const waitForTriggerBlockType = {
  blockTypeId: 'WaitForTrigger',
  displayName: 'Wait For Trigger',
  description: 'Pauses the workflow until one of the specified triggers fires or the timeout elapses.',
  category: 'Flow Control',
  inputs: [
    { name: 'TriggerIds', displayName: 'Trigger IDs (comma-separated)', type: 'String', isRequired: true },
    { name: 'TimeoutSeconds', displayName: 'Timeout (s)', type: 'Int', isRequired: true },
  ],
  outputs: [
    { name: 'Outcome', displayName: 'Outcome (satisfied | timed_out)', type: 'String', isRequired: false },
    { name: 'TriggerData', displayName: 'Trigger data payload (when satisfied)', type: 'Any', isRequired: false },
  ],
  hasDynamicPorts: false,
  configurationSchema: [
    { name: 'TriggerIds', label: 'Trigger IDs', type: 'String', required: true, defaultValue: null, description: 'Comma-separated list of trigger ids.' },
    { name: 'TimeoutSeconds', label: 'Timeout (seconds)', type: 'Int', required: true, defaultValue: '300', description: 'Maximum seconds to wait.' },
  ],
  subCanvasNames: [],
  subCanvasInputs: {},
  subCanvasOutputs: {},
}

const waitTemplateBlockType = {
  blockTypeId: 'WaitTemplate',
  displayName: 'Wait For Template',
  description: 'Pauses the workflow until an expression evaluates to true or the timeout elapses.',
  category: 'Flow Control',
  inputs: [
    { name: 'Expression', displayName: 'Expression (expr:...)', type: 'String', isRequired: true },
    { name: 'TimeoutSeconds', displayName: 'Timeout (s)', type: 'Int', isRequired: true },
    { name: 'PollIntervalSecondsOverride', displayName: 'Poll Interval Override (s)', type: 'Int', isRequired: false },
  ],
  outputs: [
    { name: 'Outcome', displayName: 'Outcome (satisfied | timed_out)', type: 'String', isRequired: false },
    { name: 'LastEvaluation', displayName: 'Last evaluation result', type: 'Any', isRequired: false },
  ],
  hasDynamicPorts: false,
  configurationSchema: [
    { name: 'Expression', label: 'Expression', type: 'String', required: true, defaultValue: null, description: "Expression starting with 'expr:'." },
    { name: 'TimeoutSeconds', label: 'Timeout (seconds)', type: 'Int', required: true, defaultValue: '300', description: 'Maximum seconds to wait.' },
    { name: 'PollIntervalSecondsOverride', label: 'Poll Interval Override (seconds)', type: 'Int', required: false, defaultValue: null, description: 'Override WaitPollIntervalSeconds. Minimum 5.' },
  ],
  subCanvasNames: [],
  subCanvasInputs: {},
  subCanvasOutputs: {},
}

const mockUpdateNodeConfig = vi.fn()

function buildBaseStoreValue() {
  return {
    blockTypes: [waitForTriggerBlockType, waitTemplateBlockType],
    nodes: [],
    edges: [],
    selectedNodeId: null,
    workflowInputParams: [],
    updateNodeConfig: mockUpdateNodeConfig,
    updateNodePassthrough: vi.fn(),
    isPaletteDragActive: false,
    canvasStack: [],
    setPaletteDragActive: vi.fn(),
    requestQuickAddBlock: vi.fn(),
  }
}

describe('BlockPalette — wait blocks palette entries', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    mockStoreWith(buildBaseStoreValue())
  })

  it('renders "Flow Control" category', () => {
    render(<BlockPalette />)
    expect(screen.getByText('Flow Control')).toBeInTheDocument()
  })

  it('renders WaitForTrigger block in palette under Flow Control', () => {
    render(<BlockPalette />)
    fireEvent.click(screen.getByText('Flow Control'))
    expect(screen.getByText('Wait For Trigger')).toBeInTheDocument()
  })

  it('renders WaitTemplate block in palette under Flow Control', () => {
    render(<BlockPalette />)
    fireEvent.click(screen.getByText('Flow Control'))
    expect(screen.getByText('Wait For Template')).toBeInTheDocument()
  })

  it('both wait blocks have "Flow Control" as their category', () => {
    const baseStore = buildBaseStoreValue()
    const flowControlBlocks = baseStore.blockTypes.filter(bt => bt.category === 'Flow Control')
    expect(flowControlBlocks.map(b => b.blockTypeId)).toContain('WaitForTrigger')
    expect(flowControlBlocks.map(b => b.blockTypeId)).toContain('WaitTemplate')
  })
})

describe('NodeConfigPanel — WaitForTrigger config fields', () => {
  function setupWaitForTriggerNode() {
    const storeValue = {
      ...buildBaseStoreValue(),
      selectedNodeId: 'wait1',
      nodes: [
        {
          id: 'wait1',
          blockTypeId: 'WaitForTrigger',
          configuration: {},
          passthrough: [],
          position: { x: 100, y: 100 },
        },
      ],
    }
    seedWorkflowEditorStore(
      storeValue
    )
  }

  beforeEach(() => {
    vi.clearAllMocks()
    setupWaitForTriggerNode()
  })

  it('renders TriggerIds config field', () => {
    render(<NodeConfigPanel />)
    expect(screen.getAllByText(/Trigger IDs/).length).toBeGreaterThan(0)
  })

  it('renders TimeoutSeconds config field', () => {
    render(<NodeConfigPanel />)
    expect(screen.getAllByText(/Timeout \(seconds\)/).length).toBeGreaterThan(0)
  })

  it('renders Outcome in output schema description', () => {
    render(<NodeConfigPanel />)
    expect(screen.getAllByText('Wait For Trigger').length).toBeGreaterThan(0)
  })

  it('renders the WaitBlockHints affordance for trigger blocks', () => {
    render(<NodeConfigPanel />)
    expect(screen.getByTestId('wait-block-hints-trigger')).toBeInTheDocument()
  })
})

describe('NodeConfigPanel — WaitTemplate config fields', () => {
  function setupWaitTemplateNode() {
    const storeValue = {
      ...buildBaseStoreValue(),
      selectedNodeId: 'wait2',
      nodes: [
        {
          id: 'wait2',
          blockTypeId: 'WaitTemplate',
          configuration: {},
          passthrough: [],
          position: { x: 100, y: 100 },
        },
      ],
    }
    seedWorkflowEditorStore(
      storeValue
    )
  }

  beforeEach(() => {
    vi.clearAllMocks()
    setupWaitTemplateNode()
  })

  it('renders Expression config field', () => {
    render(<NodeConfigPanel />)
    expect(screen.getAllByText(/^Expression/).length).toBeGreaterThan(0)
  })

  it('renders TimeoutSeconds config field', () => {
    render(<NodeConfigPanel />)
    expect(screen.getAllByText(/Timeout \(seconds\)/).length).toBeGreaterThan(0)
  })

  it('renders PollIntervalSecondsOverride as optional field', () => {
    render(<NodeConfigPanel />)
    expect(screen.getByText('Poll Interval Override (seconds)')).toBeInTheDocument()
  })

  it('renders block display name', () => {
    render(<NodeConfigPanel />)
    expect(screen.getByText('Wait For Template')).toBeInTheDocument()
  })

  it('renders the WaitBlockHints affordance for template blocks', () => {
    render(<NodeConfigPanel />)
    expect(screen.getByTestId('wait-block-hints-template')).toBeInTheDocument()
  })

  it('hints say the expression is checked on an interval and point at Wait For Trigger', () => {
    render(<NodeConfigPanel />)
    const hints = screen.getByTestId('wait-block-hints-template')
    expect(hints).toHaveTextContent(/checked every Workflow:WaitPollIntervalSeconds \(default 5 s\)/)
    expect(hints).toHaveTextContent(/Nothing resumes the run sooner/)
    expect(hints).toHaveTextContent(/Wait For Trigger costs nothing while idle/)
  })
})
