import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor, fireEvent, within } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { render } from '../../../../test/render'
import { NodeConfigPanel } from './NodeConfigPanel'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { queryClient } from '../../../../lib/queryClient'
import { queryKeys } from '../../../../lib/queryKeys'
import { apiClient } from '../../../../lib/api'
import type { NodeErrorPolicy } from '@reeve-iot/workflow-core'

const mockUpdateNodeConfig = vi.fn()
const mockPatchNodeConfig = vi.fn()
const mockUpdateNodePassthrough = vi.fn()
const mockUpdateNodeOutputPorts = vi.fn()
const mockUpdateEdgeMappings = vi.fn()
const mockUpdateNodeErrorPolicy = vi.fn()

interface MockStoreValue {
  selectedNodeId: string
  nodes: Array<{
    id: string
    blockTypeId: string
    configuration: Record<string, unknown>
    passthrough: unknown[]
    outputPorts?: unknown[]
    position: { x: number; y: number }
    errorPolicy?: NodeErrorPolicy | null
  }>
  edges: unknown[]
  blockTypes: Array<{
    blockTypeId: string
    displayName: string
    description: string
    category: string
    inputs: unknown[]
    outputs: unknown[]
    hasDynamicPorts: boolean
    configurationSchema: unknown[]
    subCanvasNames: string[]
    subCanvasInputs: Record<string, unknown>
    subCanvasOutputs: Record<string, unknown>
    supportsDeclaredOutputs?: boolean
  }>
  workflowInputParams: unknown[]
  updateNodeConfig: typeof mockUpdateNodeConfig
  patchNodeConfig: typeof mockPatchNodeConfig
  updateNodePassthrough: typeof mockUpdateNodePassthrough
  updateNodeOutputPorts: typeof mockUpdateNodeOutputPorts
  updateEdgeMappings: typeof mockUpdateEdgeMappings
  updateNodeErrorPolicy: typeof mockUpdateNodeErrorPolicy
  isPaletteDragActive: boolean
  canvasStack: unknown[]
}

const defaultStoreValue: MockStoreValue = {
  selectedNodeId: 'node1',
  nodes: [
    {
      id: 'node1',
      blockTypeId: 'test-block',
      configuration: {},
      passthrough: [],
      position: { x: 0, y: 0 },
    },
  ],
  edges: [],
  blockTypes: [
    {
      blockTypeId: 'test-block',
      displayName: 'Test Block',
      description: 'A test block',
      category: 'test',
      inputs: [],
      outputs: [],
      hasDynamicPorts: false,
      configurationSchema: [],
      subCanvasNames: [],
      subCanvasInputs: {},
      subCanvasOutputs: {},
    },
  ],
  workflowInputParams: [],
  updateNodeConfig: mockUpdateNodeConfig,
  patchNodeConfig: mockPatchNodeConfig,
  updateNodePassthrough: mockUpdateNodePassthrough,
  updateNodeOutputPorts: mockUpdateNodeOutputPorts,
  updateEdgeMappings: mockUpdateEdgeMappings,
  updateNodeErrorPolicy: mockUpdateNodeErrorPolicy,
  isPaletteDragActive: false,
  canvasStack: [],
}

async function expandErrorHandling(user: ReturnType<typeof setupUser>) {
  await user.click(screen.getByRole('button', { name: /Error Handling/ }))
}

describe('NodeConfigPanel - Error Handling', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    seedWorkflowEditorStore(
      defaultStoreValue
    )
  })

  it('renders error handling section', () => {
    render(<NodeConfigPanel />)
    expect(screen.getByText('Error Handling')).toBeInTheDocument()
    expect(screen.getByText('Error Policy')).toBeInTheDocument()
  })

  it('displays policy dropdown with all options', async () => {
    const user = setupUser()
    render(<NodeConfigPanel />)
    await expandErrorHandling(user)

    const select = screen.getByRole('combobox', { name: 'Error Policy' })
    await user.click(select)

    const listbox = screen.getByRole('listbox')
    expect(within(listbox).getByText('Fail Workflow (Default)')).toBeInTheDocument()
    expect(within(listbox).getByText('Continue With Default Output')).toBeInTheDocument()
    expect(within(listbox).getByText('Emit Error to Virtual Port')).toBeInTheDocument()
    expect(within(listbox).getByText('Skip Node & Downstream')).toBeInTheDocument()
  })

  it('updates error policy when dropdown changes', async () => {
    const user = setupUser()
    render(<NodeConfigPanel />)
    await expandErrorHandling(user)

    const select = screen.getByRole('combobox', { name: 'Error Policy' })
    await user.click(select)

    const listbox = screen.getByRole('listbox')
    await user.click(within(listbox).getByText('Continue With Default Output'))

    await waitFor(() => {
      expect(mockUpdateNodeErrorPolicy).toHaveBeenCalledWith('node1', expect.objectContaining({ policy: 'ContinueWithDefault' }))
    })
    expect(mockPatchNodeConfig).not.toHaveBeenCalled()
    expect(mockUpdateNodeConfig).not.toHaveBeenCalled()
  })

  it('shows DefaultOutputJson textarea only for ContinueWithDefault policy', async () => {
    seedWorkflowEditorStore({
      ...defaultStoreValue,
      nodes: [
        {
          ...defaultStoreValue.nodes[0],
          errorPolicy: { policy: 'ContinueWithDefault', defaultOutputJson: '' },
        },
      ],
    })

    render(<NodeConfigPanel />)
    const user = setupUser()
    await expandErrorHandling(user)

    expect(screen.getByRole('textbox', { name: /Default Output/i })).toBeInTheDocument()
  })

  it('hides DefaultOutputJson textarea for other policies', async () => {
    seedWorkflowEditorStore({
      ...defaultStoreValue,
      nodes: [
        {
          ...defaultStoreValue.nodes[0],
          errorPolicy: { policy: 'EmitError' },
        },
      ],
    })

    render(<NodeConfigPanel />)
    const user = setupUser()
    await expandErrorHandling(user)
    expect(screen.getByText('Emit Error to Virtual Port')).toBeInTheDocument()
    expect(
      screen.queryByRole('textbox', { name: /Default Output/i })
    ).not.toBeInTheDocument()
  })

  it('updates DefaultOutputJson when textarea changes', async () => {
    seedWorkflowEditorStore({
      ...defaultStoreValue,
      nodes: [
        {
          ...defaultStoreValue.nodes[0],
          errorPolicy: { policy: 'ContinueWithDefault', defaultOutputJson: '{"Result": 42}' },
        },
      ],
    })

    render(<NodeConfigPanel />)
    const user = setupUser()
    await expandErrorHandling(user)

    const textarea = screen.getByRole('textbox', { name: /Default Output/i })
    fireEvent.change(textarea, { target: { value: '{"Result": 99}' } })

    await waitFor(() => {
      expect(mockUpdateNodeErrorPolicy).toHaveBeenCalledWith(
        'node1',
        expect.objectContaining({ policy: 'ContinueWithDefault', defaultOutputJson: '{"Result": 99}' }),
      )
    })
  })

  it('offers no route-to-error-port switch and never writes the flag no run reads', async () => {
    seedWorkflowEditorStore({
      ...defaultStoreValue,
      nodes: [{ ...defaultStoreValue.nodes[0], errorPolicy: { policy: 'FailWorkflow' } }],
    })

    render(<NodeConfigPanel />)
    const user = setupUser()
    await expandErrorHandling(user)
    expect(screen.queryByRole('switch', { name: /Route to Error Port/ })).not.toBeInTheDocument()

    await user.click(screen.getByRole('combobox', { name: 'Error Policy' }))
    await user.click(within(screen.getByRole('listbox')).getByText('Emit Error to Virtual Port'))

    await waitFor(() => {
      expect(mockUpdateNodeErrorPolicy).toHaveBeenCalledWith('node1', expect.objectContaining({ policy: 'EmitError' }))
    })
    for (const [, policy] of mockUpdateNodeErrorPolicy.mock.calls) {
      expect(policy).not.toHaveProperty('routeToErrorPort')
    }
  })

  it('preserves error policy config when updating other fields', async () => {
    const errorPolicy: NodeErrorPolicy = {
      policy: 'ContinueWithDefault',
      defaultOutputJson: '{"Result": 42}',
    }

    seedWorkflowEditorStore({
      ...defaultStoreValue,
      nodes: [
        {
          ...defaultStoreValue.nodes[0],
          errorPolicy,
        },
      ],
    })

    render(<NodeConfigPanel />)
    const user = setupUser()
    await expandErrorHandling(user)

    expect(screen.getByDisplayValue('{"Result": 42}')).toBeInTheDocument()
    expect(screen.getByText('Continue With Default Output')).toBeInTheDocument()
  })
})

describe('NodeConfigPanel - Run Sub-Workflow picker', () => {
  const fakeWorkflows = [
    { id: 'wf-cover', name: 'Set a cover' },
    { id: 'wf-alert', name: 'Send an alert' },
  ]

  const subWorkflowStore = (configuration: Record<string, unknown>): MockStoreValue => ({
    ...defaultStoreValue,
    selectedNodeId: 'sub1',
    nodes: [
      { id: 'sub1', blockTypeId: 'SubWorkflow', configuration, passthrough: [], position: { x: 0, y: 0 } },
    ],
    blockTypes: [
      {
        ...defaultStoreValue.blockTypes[0],
        blockTypeId: 'SubWorkflow',
        displayName: 'Run Sub-Workflow',
        category: 'Workflow',
        inputs: [{ name: 'WorkflowId', displayName: 'Workflow ID', type: 'String', isRequired: true }],
        configurationSchema: [
          { name: 'WorkflowId', label: 'Workflow', type: 'String', required: false, defaultValue: null, description: 'The workflow this block runs.' },
        ],
      },
    ],
  })

  beforeEach(() => {
    vi.clearAllMocks()
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(fakeWorkflows as never)
    queryClient.setQueryData(queryKeys.workflows, fakeWorkflows)
  })

  it('renders a workflow picker that resolves the stored WorkflowId to the workflow NAME (not the raw GUID)', () => {
    seedWorkflowEditorStore(
      subWorkflowStore({ WorkflowId: 'wf-alert' }),
    )

    render(<NodeConfigPanel />)

    expect(screen.getByTestId('subworkflow-select')).toBeInTheDocument()
    expect(screen.getByText('Send an alert')).toBeInTheDocument()
    expect(screen.queryByText('wf-alert')).not.toBeInTheDocument()
  })

  it('writes the chosen workflow id back to config when a different workflow is picked', async () => {
    seedWorkflowEditorStore(
      subWorkflowStore({ WorkflowId: 'wf-alert' }),
    )

    render(<NodeConfigPanel />)
    const user = setupUser()

    await user.click(within(screen.getByTestId('subworkflow-select')).getByRole('combobox'))
    await user.click(within(screen.getByRole('listbox')).getByText('Set a cover'))

    expect(mockPatchNodeConfig).toHaveBeenCalledWith('sub1', { WorkflowId: 'wf-cover' })
  })
})

describe('NodeConfigPanel - a literal mapping owns the input', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('edits the literal on the incoming wire in place of the configuration field, which a run would ignore', () => {
    seedWorkflowEditorStore({
      ...defaultStoreValue,
      selectedNodeId: 'node1',
      nodes: [
        { id: 'src', blockTypeId: 'test-block', configuration: {}, passthrough: [], position: { x: 0, y: 0 } },
        { id: 'node1', blockTypeId: 'test-block', configuration: {}, passthrough: [], position: { x: 0, y: 0 } },
      ],
      edges: [
        { id: 'e1', sourceNodeId: 'src', targetNodeId: 'node1', mappings: { Threshold: { type: 'literal', literalValue: 7 } } },
      ],
      blockTypes: [
        {
          ...defaultStoreValue.blockTypes[0],
          blockTypeId: 'test-block',
          inputs: [{ name: 'Threshold', displayName: 'Threshold', type: 'Number', isRequired: false }],
          configurationSchema: [
            { name: 'Threshold', label: 'Threshold', type: 'Number', required: false, defaultValue: null, description: null },
          ],
        },
      ],
    })

    render(<NodeConfigPanel />)

    const wireLiteral = screen.getByTestId('wire-literal-Threshold')
    expect(within(wireLiteral).getByDisplayValue('7')).toBeInTheDocument()
    expect(wireLiteral).toHaveTextContent('Set on the incoming connection.')
  })
})

describe('NodeConfigPanel - forwarding values into a sub-canvas', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  const withIncomingEdge = () => ({
    ...defaultStoreValue,
    selectedNodeId: 'ifelseNode',
    nodes: [
      { id: 'src', blockTypeId: 'src-block', configuration: {}, passthrough: [], position: { x: 0, y: 0 } },
      { id: 'ifelseNode', blockTypeId: 'IfElse', configuration: {}, passthrough: [], position: { x: 0, y: 0 } },
    ],
    edges: [{ id: 'e1', sourceNodeId: 'src', targetNodeId: 'ifelseNode', mappings: {} }],
    blockTypes: [
      {
        ...defaultStoreValue.blockTypes[0],
        blockTypeId: 'src-block',
        displayName: 'Source',
        outputs: [{ name: 'Temp', displayName: 'Temp', type: 'Number', isRequired: false }],
        subCanvasNames: [],
      },
      {
        ...defaultStoreValue.blockTypes[0],
        blockTypeId: 'IfElse',
        displayName: 'If/Else',
        subCanvasNames: ['Then', 'Else'],
      },
    ],
  })

  it('maps a forwarded variable on the wire that offers it, not just on the node', async () => {
    const user = setupUser()
    seedWorkflowEditorStore(
      withIncomingEdge(),
    )

    render(<NodeConfigPanel />)
    const row = screen.getByText('Temp').closest('li') as HTMLElement
    await user.click(within(row).getByRole('checkbox'))

    expect(mockUpdateNodePassthrough).toHaveBeenCalledWith('ifelseNode', ['Temp'])
    expect(mockUpdateEdgeMappings).toHaveBeenCalledWith('e1', {
      Temp: { type: 'direct', sourceOutputName: 'Temp' },
    })
  })

  it('takes the mapping back off the wire when the variable is un-ticked', async () => {
    const user = setupUser()
    const store = withIncomingEdge()
    store.nodes[1].passthrough = ['Temp']
    store.edges[0].mappings = { Temp: { type: 'direct', sourceOutputName: 'Temp' } }
    seedWorkflowEditorStore(
      store,
    )

    render(<NodeConfigPanel />)
    const row = screen.getAllByText('Temp').map(el => el.closest('li')).find(Boolean) as HTMLElement
    await user.click(within(row).getByRole('checkbox'))

    expect(mockUpdateEdgeMappings).toHaveBeenCalledWith('e1', {})
  })

  it('does not render a second value editor for a name the config schema already owns', () => {
    const store = withIncomingEdge()
    store.nodes[1].passthrough = ['Threshold']
    store.blockTypes[1].configurationSchema = [
      { name: 'Threshold', label: 'Threshold', type: 'Number', required: false, defaultValue: null, description: null },
    ]
    seedWorkflowEditorStore(
      store,
    )

    render(<NodeConfigPanel />)

    expect(screen.getAllByTestId('port-value-editor-Threshold')).toHaveLength(1)
  })

  it('offers no value editor for a resilience key, which the engine strips before the merge', () => {
    const store = withIncomingEdge()
    store.nodes[1].passthrough = ['timeoutSeconds']
    seedWorkflowEditorStore(
      store,
    )

    render(<NodeConfigPanel />)

    expect(screen.queryByTestId('port-value-editor-timeoutSeconds')).not.toBeInTheDocument()
  })

  it('lets a forwarded variable be given an expression when no wire feeds it', async () => {
    const user = setupUser()
    const store = withIncomingEdge()
    store.nodes[1].passthrough = ['Mode']
    seedWorkflowEditorStore(
      store,
    )

    render(<NodeConfigPanel />)
    await user.click(screen.getByTestId('mode-expression-Mode'))

    expect(mockPatchNodeConfig).toHaveBeenCalledWith('ifelseNode', { Mode: 'expr:' })
  })
})

describe('NodeConfigPanel - Declared Output Ports', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('renders the declared-output table for a block that supports declared outputs', () => {
    seedWorkflowEditorStore({
      ...defaultStoreValue,
      selectedNodeId: 'ifelseNode',
      nodes: [
        {
          id: 'ifelseNode',
          blockTypeId: 'IfElse',
          configuration: {},
          passthrough: [],
          outputPorts: [],
          position: { x: 0, y: 0 },
        },
      ],
      blockTypes: [
        {
          ...defaultStoreValue.blockTypes[0],
          blockTypeId: 'IfElse',
          displayName: 'If/Else',
          subCanvasNames: ['Then', 'Else'],
          supportsDeclaredOutputs: true,
        },
      ],
    })

    render(<NodeConfigPanel />)

    expect(screen.getByText('Declared Outputs (mapped per branch)')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Add Output Port/i })).toBeInTheDocument()
  })

  it('gives a second declared output port its own name, not a duplicate of the first', async () => {
    const user = setupUser()
    seedWorkflowEditorStore({
      ...defaultStoreValue,
      selectedNodeId: 'ifelseNode',
      nodes: [
        {
          id: 'ifelseNode',
          blockTypeId: 'IfElse',
          configuration: {},
          passthrough: [],
          outputPorts: [{ name: 'output', displayName: 'Output', type: 'Any', sources: { Then: 'output' } }],
          position: { x: 0, y: 0 },
        },
      ],
      blockTypes: [
        {
          ...defaultStoreValue.blockTypes[0],
          blockTypeId: 'IfElse',
          displayName: 'If/Else',
          subCanvasNames: ['Then'],
          supportsDeclaredOutputs: true,
        },
      ],
    })

    render(<NodeConfigPanel />)
    await user.click(screen.getByRole('button', { name: /Add Output Port/i }))

    expect(mockUpdateNodeOutputPorts).toHaveBeenCalledWith('ifelseNode', [
      expect.objectContaining({ name: 'output' }),
      expect.objectContaining({ name: 'output2', sources: { Then: 'output2' } }),
    ])
  })

  it('prefills every branch source key when a declared output port is added', async () => {
    const user = setupUser()
    seedWorkflowEditorStore({
      ...defaultStoreValue,
      selectedNodeId: 'ifelseNode',
      nodes: [
        {
          id: 'ifelseNode',
          blockTypeId: 'IfElse',
          configuration: {},
          passthrough: [],
          outputPorts: [],
          position: { x: 0, y: 0 },
        },
      ],
      blockTypes: [
        {
          ...defaultStoreValue.blockTypes[0],
          blockTypeId: 'IfElse',
          displayName: 'If/Else',
          subCanvasNames: ['Then', 'Else'],
          supportsDeclaredOutputs: true,
        },
      ],
    })

    render(<NodeConfigPanel />)
    await user.click(screen.getByRole('button', { name: /Add Output Port/i }))

    expect(mockUpdateNodeOutputPorts).toHaveBeenCalledWith('ifelseNode', [
      expect.objectContaining({ sources: { Then: 'output', Else: 'output' } }),
    ])
  })

  it('does NOT render the declared-output table when the block does not support declared outputs', () => {
    seedWorkflowEditorStore({
      ...defaultStoreValue,
      selectedNodeId: 'node1',
      nodes: [
        {
          id: 'node1',
          blockTypeId: 'test-block',
          configuration: {},
          passthrough: [],
          outputPorts: [],
          position: { x: 0, y: 0 },
        },
      ],
      blockTypes: [
        {
          ...defaultStoreValue.blockTypes[0],
          blockTypeId: 'test-block',
          displayName: 'Test Block',
          subCanvasNames: [],
          supportsDeclaredOutputs: false,
        },
      ],
    })

    render(<NodeConfigPanel />)

    expect(screen.queryByRole('button', { name: /Add Output Port/i })).not.toBeInTheDocument()
  })
})

describe('NodeConfigPanel — the expression scope names the WORKFLOW', () => {
  const expressionStore = (): MockStoreValue => ({
    ...defaultStoreValue,
    selectedNodeId: 'node1',
    nodes: [
      {
        id: 'node1',
        blockTypeId: 'test-block',
        configuration: { Message: 'expr:${trigger.' },
        passthrough: [],
        position: { x: 0, y: 0 },
      },
    ],
    blockTypes: [
      {
        ...defaultStoreValue.blockTypes[0],
        configurationSchema: [
          { name: 'Message', label: 'Message', type: 'String', required: false, defaultValue: null, description: null },
        ],
      },
    ],
  })

  beforeEach(() => {
    vi.clearAllMocks()
    queryClient.clear()
    seedWorkflowEditorStore(
      expressionStore(),
    )
    vi.spyOn(apiClient.expressions, 'preview').mockResolvedValue(
      { ok: true, value: null, type: 'Null' } as never,
    )
  })

  it('asks for the schema of the workflow it is editing, not of the selected graph node', async () => {
    const getContextSchema = vi
      .spyOn(apiClient.expressions, 'getContextSchema')
      .mockResolvedValue({ namespaces: [] } as never)

    render(<NodeConfigPanel workflowId="0b3f0a5c-1f2f-4a2e-9d0c-2f2b7e0a11aa" />)

    await waitFor(() => {
      expect(getContextSchema).toHaveBeenCalledWith(
        'workflow:0b3f0a5c-1f2f-4a2e-9d0c-2f2b7e0a11aa',
        expect.anything(),
      )
    })

    expect(getContextSchema).not.toHaveBeenCalledWith('workflow:node1', expect.anything())
  })

  it('falls back to the global scope for an unsaved workflow that has no id yet', async () => {
    const getContextSchema = vi
      .spyOn(apiClient.expressions, 'getContextSchema')
      .mockResolvedValue({ namespaces: [] } as never)

    render(<NodeConfigPanel />)

    await waitFor(() => {
      expect(getContextSchema).toHaveBeenCalledWith('global', expect.anything())
    })
  })

  it('offers the trigger leaves the scoped schema declares, with the description beside each', async () => {
    vi.spyOn(apiClient.expressions, 'getContextSchema').mockResolvedValue({
      namespaces: [
        { name: 'device', type: 'namespace', children: null },
        {
          name: 'trigger',
          type: 'namespace',
          children: [
            { name: 'objectClass', type: 'String', children: null, description: 'What the camera saw.' },
            { name: 'zone', type: 'String', children: null, description: 'Zone the object was seen in.' },
            { name: 'id', type: 'String', children: null },
          ],
        },
      ],
    } as never)

    render(<NodeConfigPanel workflowId="0b3f0a5c-1f2f-4a2e-9d0c-2f2b7e0a11aa" />)

    expect(await screen.findByTestId('expression-autocomplete-item-zone')).toBeInTheDocument()
    expect(screen.getByTestId('expression-autocomplete-item-objectClass')).toBeInTheDocument()

    expect(screen.getByTestId('expression-autocomplete-item-zone')).toHaveTextContent(
      'String — Zone the object was seen in.',
    )
    expect(screen.getByTestId('expression-autocomplete-item-id')).toHaveTextContent('String')
    expect(screen.getByTestId('expression-autocomplete-item-id')).not.toHaveTextContent('—')
  })
})
