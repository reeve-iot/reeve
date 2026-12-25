import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { screen, waitFor, act, within, fireEvent } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../../test/userEvent'
import { useState } from 'react'
import type { ComponentProps } from 'react'
import { useQuery } from '@tanstack/react-query'
import { useSearchParams } from 'react-router-dom'
import { renderWithDataRouter } from '../../../test/render'
import { WorkflowEditor } from './WorkflowEditor'
import {
  currentWorkflowEditorSession,
  resetWorkflowEditorStore,
  useWorkflowEditorStore,
} from './store/workflowEditorStore'
import { portTypeVocabularyQuery } from './library/portTypes'
import { server } from '../../../test/server'
import { SERVED_PORT_TYPE_VOCABULARY } from '../../../test/portTypeVocabulary'
import { http, HttpResponse } from 'msw'
import { api } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { relayDeviceModelFindingsChanged } from '../../../lib/deviceFindingsEvents'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import type { UpdateWorkflowResponse, WorkflowResponse } from '../../../contracts/automationContracts'
import type {
  CompilationDiagnosticResponse,
  WorkflowBlockTypeResponse,
  WorkflowSaveOutcome,
} from '../../../contracts/generated/automations'
import type { ValidationFinding } from './types/workflow'

vi.mock('./components/WorkflowCanvas', () => import('../../../test/workflowCanvasStub'))
vi.mock('./components/BlockPalette', () => ({
  BlockPalette: () => <div data-testid="block-palette" />,
}))
const { nodeConfigPanelProps } = vi.hoisted(() => ({
  nodeConfigPanelProps: [] as Array<Record<string, unknown>>,
}))
vi.mock('./components/NodeConfigPanel', () => ({
  NodeConfigPanel: (props: Record<string, unknown>) => {
    nodeConfigPanelProps.push(props)
    return <div data-testid="node-config-panel" />
  },
}))
vi.mock('./components/SubCanvasBreadcrumb', () => ({
  SubCanvasBreadcrumb: () => <div data-testid="sub-canvas-breadcrumb" />,
}))
vi.mock('./components/WorkflowVersionHistoryDrawer', () => ({
  WorkflowVersionHistoryDrawer: ({ onRollback, onPublish }: { onRollback: (v: number) => void; onPublish: () => void }) => (
    <div data-testid="version-history-drawer">
      <button data-testid="drawer-rollback-to-1" onClick={() => onRollback(1)} />
      <button data-testid="drawer-publish" onClick={onPublish} />
    </div>
  ),
}))
vi.mock('./components/WorkflowDiffView', () => ({
  WorkflowDiffView: () => <div data-testid="workflow-diff-view" />,
}))
const { debugPanelProps } = vi.hoisted(() => ({ debugPanelProps: [] as Array<Record<string, unknown>> }))
vi.mock('./components/DebugPanel', () => ({
  DebugPanel: (props: Record<string, unknown>) => {
    debugPanelProps.push(props)
    return <div data-testid="debug-panel" />
  },
}))
const { parameterDialogProps } = vi.hoisted(() => ({
  parameterDialogProps: [] as Array<{
    name: string
    executionTimeoutSeconds: number | null
    setName: (name: string) => void
    setExecutionTimeoutSeconds: (seconds: number | null) => void
  }>,
}))
vi.mock('./components/ParameterDeclarationDialog', () => ({
  ParameterDeclarationDialog: (props: (typeof parameterDialogProps)[number]) => {
    parameterDialogProps.push(props)
    return <div data-testid="parameter-declaration-dialog" />
  },
}))
vi.mock('./components/MappingDialog', () => ({
  MappingDialog: () => <div data-testid="mapping-dialog" />,
}))
const { debugSessionCalls } = vi.hoisted(() => ({
  debugSessionCalls: {
    createSession: vi.fn(),
    startExecution: vi.fn(),
    setBreakpoints: vi.fn(),
    kill: vi.fn(),
    deleteSession: vi.fn(),
    session: null as { status: string } | null,
  },
}))
vi.mock('./hooks/useWorkflowDebugSession', () => ({
  useWorkflowDebugSession: () => ({
    session: debugSessionCalls.session,
    snapshots: [],
    latestSnapshot: null,
    isPaused: false,
    currentPauseNodeId: null,
    isConnected: false,
    createSession: debugSessionCalls.createSession,
    startExecution: debugSessionCalls.startExecution,
    step: vi.fn(),
    stepInto: vi.fn(),
    stepOver: vi.fn(),
    resume: vi.fn(),
    kill: debugSessionCalls.kill,
    deleteSession: debugSessionCalls.deleteSession,
    setBreakpoints: debugSessionCalls.setBreakpoints,
  }),
}))

const WORKFLOW_ID = 'wf-0001-0000-0000-000000000000'
const DRAFT_VERSION_ID = 'dv-0001-0000-0000-000000000000'

const makeWorkflow = (overrides: Partial<WorkflowResponse> = {}): WorkflowResponse => ({
  id: WORKFLOW_ID,
  name: 'Test Workflow',
  description: null,
  hostMetadata: null,
  hasImportWarnings: false,
  importWarningsJson: null,
  mode: 'Single',
  maxConcurrentRuns: 1,
  maxQueuedRuns: 10,
  overflowBehavior: 'Drop',
  currentVersionNumber: 1,
  definitionJson: JSON.stringify({ nodes: [], edges: [] }),
  inputParametersJson: '[]',
  outputParametersJson: '[]',
  draftVersionId: null,
  draftVersionNumber: null,
  revision: 3,
  ...overrides,
})

const blockTypes: WorkflowBlockTypeResponse[] = []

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
    flashNodeId: null,
    flashSeq: 0,
  })
}

beforeEach(() => {
  vi.clearAllMocks()
  nodeConfigPanelProps.length = 0
  resetStore()
})

describe('the node config panel is scoped to the workflow being edited', () => {
  it('hands the panel the workflow id, which is what makes expression autocomplete per-workflow', async () => {
    renderWithDataRouter(
      <WorkflowEditor
        workflow={makeWorkflow()}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => {
      expect(screen.getByTestId('node-config-panel')).toBeInTheDocument()
    })
    expect(nodeConfigPanelProps.at(-1)?.workflowId).toBe(WORKFLOW_ID)
  })

  it('hands it nothing when there is no workflow yet, so the panel can fall back honestly', async () => {
    renderWithDataRouter(
      <WorkflowEditor blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />,
    )

    await waitFor(() => {
      expect(screen.getByTestId('node-config-panel')).toBeInTheDocument()
    })
    expect(nodeConfigPanelProps.at(-1)?.workflowId).toBeUndefined()
  })
})

describe('the workflow-parameters dialog belongs to the root canvas', () => {
  it('disables the gear inside a sub-canvas, where it would silently add the parameter to the MAIN workflow', async () => {
    renderWithDataRouter(
      <WorkflowEditor
        workflow={makeWorkflow()}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => {
      expect(screen.getByTestId('workflow-editor-params-button')).toBeEnabled()
    })

    act(() => {
      useWorkflowEditorStore.setState({
        canvasStack: [{ parentNodeId: 'ifelse-1', subCanvasName: 'Then', nodes: [], edges: [] }],
      })
    })

    expect(screen.getByTestId('workflow-editor-params-button')).toBeDisabled()
  })
})

describe('dragging a block on the canvas', () => {
  beforeEach(() => stubValidation({ structure: [] }))
  afterEach(() => {
    resetStore()
  })

  it('re-renders the editor around the canvas only when the block changes, not on each move', async () => {
    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />)
    await screen.findByTestId('workflow-canvas')
    act(() => useWorkflowEditorStore.setState({
      nodes: [{ id: 'dragged', blockTypeId: 'Log', position: { x: 0, y: 0 }, configuration: {} }],
      isDirty: true,
    }))
    const renders = nodeConfigPanelProps.length

    for (let x = 1; x <= 5; x++) {
      act(() => useWorkflowEditorStore.getState().updateNodePosition('dragged', { x, y: x }))
    }
    expect(nodeConfigPanelProps).toHaveLength(renders)

    act(() => useWorkflowEditorStore.getState().updateNodeConfig('dragged', { message: 'changed' }))
    expect(nodeConfigPanelProps.length).toBeGreaterThan(renders)
  })
})

describe('draft version loading', () => {
  it('loads published definitionJson when there is no draft', async () => {
    const publishedNodes = [
      { id: 'pub-node-1', blockTypeId: 'SomeBlock', position: { x: 10, y: 10 }, configuration: {} },
    ]
    const workflow = makeWorkflow({
      definitionJson: JSON.stringify({ nodes: publishedNodes, edges: [] }),
      draftVersionId: null,
      draftVersionNumber: null,
    })

    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => {
      expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument()
    })

    const storeNodes = useWorkflowEditorStore.getState().nodes
    expect(storeNodes.some((n) => n.id === 'pub-node-1')).toBe(true)
  })

  it('fetches and loads the draft version when draftVersionId is present', async () => {
    const draftNodes = [
      { id: 'draft-node-1', blockTypeId: 'DraftBlock', position: { x: 50, y: 50 }, configuration: {} },
    ]
    const draftDefinitionJson = JSON.stringify({ nodes: draftNodes, edges: [] })
    const draftInputParametersJson = JSON.stringify([{ name: 'draftParam', type: 'String', required: false }])

    const getVersionSpy = vi.spyOn(api.workflows, 'getVersion').mockResolvedValue({
      id: DRAFT_VERSION_ID,
      workflowId: WORKFLOW_ID,
      versionNumber: 2,
      definitionJson: draftDefinitionJson,
      inputParametersJson: draftInputParametersJson,
      outputParametersJson: '[]',
      createdByUserId: '11111111-0000-0000-0000-000000000001',
      createdAtUtc: '2026-05-30T10:00:00Z',
      changeMessage: null,
      isPublished: false,
      publishedAtUtc: null,
    })

    const workflow = makeWorkflow({
      definitionJson: JSON.stringify({ nodes: [], edges: [] }),
      draftVersionId: DRAFT_VERSION_ID,
      draftVersionNumber: 2,
    })

    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => {
      expect(getVersionSpy).toHaveBeenCalledWith(WORKFLOW_ID, 2, expect.anything())
    }, { timeout: 3000 })

    await waitFor(() => {
      const storeNodes = useWorkflowEditorStore.getState().nodes
      expect(storeNodes.some((n) => n.id === 'draft-node-1')).toBe(true)
    })

    const storeNodes = useWorkflowEditorStore.getState().nodes
    expect(storeNodes.some((n) => n.id === 'pub-node-1')).toBe(false)

    getVersionSpy.mockRestore()
  })

  it('canvas is not dirty after loading the draft version', async () => {
    const getVersionSpy = vi.spyOn(api.workflows, 'getVersion').mockResolvedValue({
      id: 'dv-0002-0000-0000-000000000000',
      workflowId: WORKFLOW_ID,
      versionNumber: 3,
      definitionJson: JSON.stringify({ nodes: [{ id: 'draft-node-3', blockTypeId: 'Block', position: { x: 0, y: 0 }, configuration: {} }], edges: [] }),
      inputParametersJson: '[]',
      outputParametersJson: '[]',
      createdByUserId: '11111111-0000-0000-0000-000000000001',
      createdAtUtc: '2026-05-30T11:00:00Z',
      changeMessage: null,
      isPublished: false,
      publishedAtUtc: null,
    })

    const workflow = makeWorkflow({
      draftVersionId: 'dv-0002-0000-0000-000000000000',
      draftVersionNumber: 3,
    })

    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => {
      expect(getVersionSpy).toHaveBeenCalledWith(WORKFLOW_ID, 3, expect.anything())
    }, { timeout: 3000 })

    await waitFor(() => {
      expect(useWorkflowEditorStore.getState().isDirty).toBe(false)
    })

    getVersionSpy.mockRestore()
  })
})

describe('Close button guard', () => {
  it('calls onClose immediately when canvas is NOT dirty', async () => {
    const user = setupUser()
    const onClose = vi.fn()

    const workflow = makeWorkflow()
    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={onClose}
      />,
    )

    expect(useWorkflowEditorStore.getState().isDirty).toBe(false)

    await user.click(screen.getByTestId('workflow-editor-close-button'))

    expect(onClose).toHaveBeenCalledOnce()
    expect(screen.queryByTestId('close-unsaved-changes-dialog')).not.toBeInTheDocument()
  })

  it('does NOT call onClose immediately when canvas IS dirty — shows confirm dialog', async () => {
    const user = setupUser()
    const onClose = vi.fn()

    const workflow = makeWorkflow()
    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={onClose}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    act(() => {
      useWorkflowEditorStore.setState({ isDirty: true })
    })

    await user.click(screen.getByTestId('workflow-editor-close-button'))

    expect(onClose).not.toHaveBeenCalled()

    await waitFor(() => {
      expect(screen.getByTestId('close-unsaved-changes-dialog')).toBeVisible()
    })
  })

  it('calls onClose when user confirms "Leave anyway" in the dirty-close dialog', async () => {
    const user = setupUser()
    const onClose = vi.fn()

    const workflow = makeWorkflow()
    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={onClose}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    act(() => {
      useWorkflowEditorStore.setState({ isDirty: true })
    })

    await user.click(screen.getByTestId('workflow-editor-close-button'))
    await waitFor(() => {
      expect(screen.getByTestId('close-unsaved-changes-dialog')).toBeVisible()
    })

    await user.click(screen.getByTestId('close-unsaved-changes-confirm'))

    expect(onClose).toHaveBeenCalledOnce()
  })

  it('does NOT call onClose when user clicks Stay in the dirty-close dialog', async () => {
    const user = setupUser()
    const onClose = vi.fn()

    const workflow = makeWorkflow()
    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={onClose}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    act(() => {
      useWorkflowEditorStore.setState({ isDirty: true })
    })

    await user.click(screen.getByTestId('workflow-editor-close-button'))
    await waitFor(() => {
      expect(screen.getByTestId('close-unsaved-changes-dialog')).toBeVisible()
    })

    await user.click(screen.getByRole('button', { name: /stay/i }))

    expect(onClose).not.toHaveBeenCalled()
  })
})

describe('declared-output warnings overlay', () => {
  it('renders warning alerts when validateWorkflowWarningFindings returns warnings', async () => {
    useWorkflowEditorStore.setState({
      validateWorkflowWarningFindings: () => [
        { nodeId: 'n1', message: "Branch 'Else' of 'If / Else' does not set output 'setpoint' (returns null)" }
      ],
    } as Parameters<typeof useWorkflowEditorStore.setState>[0])

    const workflow = makeWorkflow()
    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    expect(await screen.findByRole('status')).toHaveTextContent(/^1 warning$/)
    await openFindings()
    expect(screen.getByTestId('workflow-warnings')).toHaveTextContent("does not set output 'setpoint'")
    expect(screen.queryByTestId('workflow-live-problems')).not.toBeInTheDocument()
  })

  it('does NOT disable the save button when warnings are present but no errors exist', async () => {
    useWorkflowEditorStore.setState({
      validateWorkflowWarningFindings: () => [
        { nodeId: 'n1', message: "Branch 'Then' of 'If / Else' does not set output 'result' (returns null)" }
      ],
      validateWorkflowFindings: () => [],
    } as Parameters<typeof useWorkflowEditorStore.setState>[0])

    const workflow = makeWorkflow()
    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    const saveButton = screen.getByTestId('workflow-editor-save-button')
    expect(saveButton).not.toBeDisabled()
  })

  it('shows the full error message text in the validation overlay, not only a count', async () => {
    useWorkflowEditorStore.setState({
      validateWorkflowFindings: () => [
        { nodeId: 'n1', message: "Node 'Run Sub-Workflow' is missing required mapping for 'Setpoint'" }
      ],
      validateWorkflowWarningFindings: () => [],
    } as Parameters<typeof useWorkflowEditorStore.setState>[0])

    const workflow = makeWorkflow()
    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    await openFindings()
    await waitFor(() => {
      expect(screen.getByText(/missing required mapping for 'Setpoint'/)).toBeInTheDocument()
    })
  })

  it('shows the full warning message text in the validation overlay, not only a count', async () => {
    useWorkflowEditorStore.setState({
      validateWorkflowFindings: () => [],
      validateWorkflowWarningFindings: () => [
        { nodeId: 'n1', message: "Branch 'Else' of 'If / Else' does not set output 'setpoint' (returns null)" }
      ],
    } as Parameters<typeof useWorkflowEditorStore.setState>[0])

    const workflow = makeWorkflow()
    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    await openFindings()
    await waitFor(() => {
      expect(screen.getByText(/does not set output 'setpoint'/)).toBeInTheDocument()
    })
  })

  const setDeviceBlockTypes: WorkflowBlockTypeResponse[] = [
    {
      blockTypeId: 'SetDeviceState',
      displayName: 'Set Device State',
      description: '',
      category: 'Device',
      inputs: [{ name: 'DeviceId', displayName: 'Device', type: 'String', isRequired: true }],
      outputs: [],
      hasDynamicPorts: false,
      configurationSchema: [],
      subCanvasNames: [],
      subCanvasInputs: {},
      subCanvasOutputs: {},
    },
  ]

  const twoSameTypeWorkflow = () => makeWorkflow({
    definitionJson: JSON.stringify({
      nodes: [
        { id: 'a', blockTypeId: 'SetDeviceState', position: { x: 0, y: 0 }, configuration: {} },
        { id: 'b', blockTypeId: 'SetDeviceState', position: { x: 0, y: 0 }, configuration: {} },
      ],
      edges: [],
    }),
  })

  it('disambiguates two blocks of the same type with an ordinal in the group header', async () => {
    useWorkflowEditorStore.setState({
      validateWorkflowFindings: () => [
        { nodeId: 'a', message: "Node 'Set Device State' is missing required mapping for 'Device'" },
        { nodeId: 'b', message: "Node 'Set Device State' is missing required mapping for 'Device'" },
      ],
      validateWorkflowWarningFindings: () => [],
    } as Parameters<typeof useWorkflowEditorStore.setState>[0])

    renderWithDataRouter(
      <WorkflowEditor
        workflow={twoSameTypeWorkflow()}
        blockTypes={setDeviceBlockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    await openFindings()
    await waitFor(() => {
      expect(screen.getByText(/Set Device State \(1 of 2\)/)).toBeInTheDocument()
    })
    expect(screen.getByText(/Set Device State \(2 of 2\)/)).toBeInTheDocument()
  })

  it('clicking a finding focuses and flashes the exact node it belongs to', async () => {
    useWorkflowEditorStore.setState({
      validateWorkflowFindings: () => [
        { nodeId: 'a', message: "Node 'Set Device State' is missing required mapping for 'Device'" },
        { nodeId: 'b', message: "Node 'Set Device State' is missing required mapping for 'Device'" },
      ],
      validateWorkflowWarningFindings: () => [],
    } as Parameters<typeof useWorkflowEditorStore.setState>[0])

    renderWithDataRouter(
      <WorkflowEditor
        workflow={twoSameTypeWorkflow()}
        blockTypes={setDeviceBlockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await openFindings()
    await waitFor(() => expect(screen.getByText(/Set Device State \(2 of 2\)/)).toBeInTheDocument())

    const seqBefore = useWorkflowEditorStore.getState().flashSeq
    await userEvent.click(screen.getByText(/Set Device State \(2 of 2\)/))

    const state = useWorkflowEditorStore.getState()
    expect(state.selectedNodeId).toBe('b')
    expect(state.flashNodeId).toBe('b')
    expect(state.flashSeq).toBe(seqBefore + 1)
  })
})

describe('Save publishes', () => {
  const noBlockingValidation = () =>
    useWorkflowEditorStore.setState({
      validateWorkflowFindings: () => [],
      validateWorkflowWarningFindings: () => [],
    } as Parameters<typeof useWorkflowEditorStore.setState>[0])

  it('primary Save calls onSave with autoPublish === true (publishes)', async () => {
    noBlockingValidation()
    const user = setupUser()
    const onSave = vi.fn()

    renderWithDataRouter(
      <WorkflowEditor
        workflow={makeWorkflow()}
        blockTypes={blockTypes}
        onSave={onSave}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    await user.click(screen.getByTestId('workflow-editor-save-button'))

    expect(onSave).toHaveBeenCalledTimes(1)
    expect(onSave.mock.calls[0][0].autoPublish).toBe(true)
  })

  it('saves a workflow in a folder with that folder', async () => {
    noBlockingValidation()
    const user = setupUser()
    const onSave = vi.fn()
    const folderId = '22222222-2222-2222-2222-222222222222'

    renderWithDataRouter(
      <WorkflowEditor
        workflow={makeWorkflow({ hostMetadata: { folderId } })}
        blockTypes={blockTypes}
        onSave={onSave}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())
    await user.click(screen.getByTestId('workflow-editor-save-button'))

    expect(onSave).toHaveBeenCalledTimes(1)
    expect(onSave.mock.calls[0][0].folderId).toBe(folderId)
  })

  it('"Save as draft" calls onSave with autoPublish === false', async () => {
    noBlockingValidation()
    const user = setupUser()
    const onSave = vi.fn()

    renderWithDataRouter(
      <WorkflowEditor
        workflow={makeWorkflow()}
        blockTypes={blockTypes}
        onSave={onSave}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    await user.click(screen.getByTestId('workflow-editor-save-draft-button'))

    expect(onSave).toHaveBeenCalledTimes(1)
    expect(onSave.mock.calls[0][0].autoPublish).toBe(false)
  })

  it('renders an unpublished-changes banner naming the published version automations run', async () => {
    const getVersionSpy = vi.spyOn(api.workflows, 'getVersion').mockResolvedValue({
      id: DRAFT_VERSION_ID,
      workflowId: WORKFLOW_ID,
      versionNumber: 6,
      definitionJson: JSON.stringify({ nodes: [], edges: [] }),
      inputParametersJson: '[]',
      outputParametersJson: '[]',
      createdByUserId: '11111111-0000-0000-0000-000000000001',
      createdAtUtc: '2026-05-30T10:00:00Z',
      changeMessage: null,
      isPublished: false,
      publishedAtUtc: null,
    })

    const workflow = makeWorkflow({
      currentVersionNumber: 5,
      draftVersionId: DRAFT_VERSION_ID,
      draftVersionNumber: 6,
    })

    renderWithDataRouter(
      <WorkflowEditor
        workflow={workflow}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    const banner = await screen.findByTestId('workflow-unpublished-banner')
    expect(banner).toBeVisible()
    expect(banner).toHaveTextContent(/5/)

    getVersionSpy.mockRestore()
  })

  it('does not render the unpublished-changes banner when there is no draft', async () => {
    renderWithDataRouter(
      <WorkflowEditor
        workflow={makeWorkflow({ draftVersionId: null, draftVersionNumber: null })}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument())

    expect(screen.queryByTestId('workflow-unpublished-banner')).not.toBeInTheDocument()
  })
})

describe('history actions with an undrawable workflow', () => {
  const undrawable = makeWorkflow({
    definitionJson: JSON.stringify({ nodes: [{ id: 'missing-position', blockTypeId: 'Log', configuration: {} }], edges: [] }),
  })

  function renderFaultedEditor(onSave = vi.fn()) {
    stubValidation()
    renderWithDataRouter(<WorkflowEditor workflow={undrawable} blockTypes={blockTypes} onSave={onSave} onClose={vi.fn()} />)
    return onSave
  }

  it('rolls back, closes confirmation, and loads the drawable version', async () => {
    const user = setupUser()
    const drawable = makeWorkflow({
      currentVersionNumber: 2,
      definitionJson: JSON.stringify({ nodes: [{ id: 'restored', blockTypeId: 'Log', position: { x: 4, y: 8 }, configuration: {} }], edges: [] }),
    })
    const rollback = vi.spyOn(api.workflows, 'rollback').mockResolvedValue(drawable)
    const onSave = vi.fn()
    function QueryBackedEditor() {
      const { data = undrawable } = useQuery({
        queryKey: queryKeys.workflow(WORKFLOW_ID),
        queryFn: () => Promise.resolve(undrawable),
        initialData: undrawable,
        staleTime: Infinity,
      })
      return <WorkflowEditor workflow={data} blockTypes={blockTypes} onSave={onSave} onClose={vi.fn()} />
    }
    stubValidation()
    renderWithDataRouter(<QueryBackedEditor />)

    expect(await screen.findByTestId('loaded-document-fault')).toBeInTheDocument()
    act(() => useWorkflowEditorStore.setState((s) => ({
      nodes: [...s.nodes, { id: 'poked', blockTypeId: 'Log', position: { x: 1, y: 1 }, configuration: {} }],
      isDirty: true,
    })))
    await user.click(await screen.findByTestId('drawer-rollback-to-1'))
    await user.click(await screen.findByRole('button', { name: 'Rollback' }))

    await waitFor(() => expect(rollback).toHaveBeenCalledTimes(1))
    expect(rollback).toHaveBeenCalledWith(WORKFLOW_ID, 1)
    await waitFor(() => expect(useWorkflowEditorStore.getState().nodes.map((node) => node.id)).toContain('restored'))
    expect(useWorkflowEditorStore.getState().nodes.map((node) => node.id)).not.toContain('poked')
    expect(useWorkflowEditorStore.getState().isDirty).toBe(false)
    expect(screen.queryByTestId('loaded-document-fault')).not.toBeInTheDocument()
    const outcome = screen.getByTestId('workflow-save-outcome')
    expect(outcome).toHaveAttribute('data-outcome', 'Published')
    expect(outcome).not.toHaveTextContent(/Edits made after it was sent/)
    expect(outcome).toHaveTextContent(/Published as v2/)
    expect(onSave).not.toHaveBeenCalled()
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Rollback' })).not.toBeInTheDocument())
  })

  it('publishes from history while the faulted document keeps the save guards', async () => {
    const user = setupUser()
    const publish = vi.spyOn(api.workflows, 'publish').mockResolvedValue(makeWorkflow())
    const onSave = renderFaultedEditor()

    expect(await screen.findByTestId('loaded-document-fault')).toBeInTheDocument()
    await user.click(await screen.findByTestId('drawer-publish'))

    await waitFor(() => expect(publish).toHaveBeenCalledTimes(1))
    expect(publish).toHaveBeenCalledWith(WORKFLOW_ID)
    expect(onSave).not.toHaveBeenCalled()
    expect(screen.getByTestId('loaded-document-fault')).toBeInTheDocument()
    const outcome = screen.getByTestId('workflow-save-outcome')
    expect(outcome).toHaveAttribute('data-outcome', 'Published')
    expect(outcome).not.toHaveTextContent(/Edits made after it was sent/)
  })

  it('keeps a faulted editor safe when a refetch faults it during publish', async () => {
    const user = setupUser()
    const undrawableAfterRefetch = makeWorkflow({
      definitionJson: JSON.stringify({ nodes: [{ id: 'missing-position', blockTypeId: 'Log', configuration: {} }], edges: [] }),
    })
    let resolvePublish!: (workflow: WorkflowResponse) => void
    const publish = vi.spyOn(api.workflows, 'publish').mockImplementation(() => new Promise((resolve) => { resolvePublish = resolve }))
    function QueryBackedEditor() {
      const { data = makeWorkflow() } = useQuery({
        queryKey: queryKeys.workflow(WORKFLOW_ID),
        queryFn: () => Promise.resolve(makeWorkflow()),
        initialData: makeWorkflow(),
        staleTime: Infinity,
      })
      return <WorkflowEditor workflow={data} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />
    }
    stubValidation()
    renderWithDataRouter(<QueryBackedEditor />)
    await screen.findByTestId('workflow-canvas')
    await user.click(await screen.findByTestId('drawer-publish'))
    await waitFor(() => expect(publish).toHaveBeenCalledTimes(1))

    act(() => queryClient.setQueryData(queryKeys.workflow(WORKFLOW_ID), undrawableAfterRefetch))
    expect(await screen.findByTestId('loaded-document-fault')).toBeInTheDocument()
    await act(async () => resolvePublish(makeWorkflow({ currentVersionNumber: 2 })))

    const outcome = await screen.findByTestId('workflow-save-outcome')
    expect(outcome).toHaveAttribute('data-outcome', 'Published')
    expect(outcome).not.toHaveTextContent(/Edits made after it was sent/)
  })

  it('blocks banner Publish when the draft version is undrawable', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    const onSave = vi.fn().mockResolvedValue(answer('Published'))
    vi.spyOn(api.workflows, 'getVersion').mockResolvedValue({
      id: DRAFT_VERSION_ID,
      workflowId: WORKFLOW_ID,
      versionNumber: 2,
      definitionJson: JSON.stringify({ nodes: [{ id: 'missing-position', blockTypeId: 'Log', configuration: {} }], edges: [] }),
      inputParametersJson: '[]',
      outputParametersJson: '[]',
      createdByUserId: '11111111-0000-0000-0000-000000000001',
      createdAtUtc: '2026-05-30T10:00:00Z',
      changeMessage: null,
      isPublished: false,
      publishedAtUtc: null,
    })
    stubValidation()
    renderWithDataRouter(<WorkflowEditor
      workflow={makeWorkflow({ draftVersionId: DRAFT_VERSION_ID, draftVersionNumber: 2 })}
      blockTypes={blockTypes}
      onSave={onSave}
      onClose={vi.fn()}
    />)

    expect(await screen.findByTestId('loaded-document-fault')).toBeInTheDocument()
    const publish = screen.getByRole('button', { name: 'Publish', exact: true })
    expect(publish).toBeDisabled()
    await user.click(publish)
    expect(onSave).not.toHaveBeenCalled()
  })
})

const SAVED_VERSION_ID = 'cccccccc-0000-4000-8000-000000000001'

function answer(outcome: WorkflowSaveOutcome, diagnostics: CompilationDiagnosticResponse[] = []): UpdateWorkflowResponse {
  const wroteNoText = outcome === 'Unchanged' || outcome === 'DraftUnchanged'
  return {
    workflow: makeWorkflow(),
    cascade: null,
    outcome,
    versionId: wroteNoText ? null : SAVED_VERSION_ID,
    versionNumber: wroteNoText ? null : 4,
    diagnostics,
    versionPublished: outcome === 'Published',
    publishDeferred: outcome === 'PublishDeferred',
  }
}

const cycleDiagnostic: CompilationDiagnosticResponse = {
  ruleId: 'cycle',
  message: "Nodes 'a' and 'b' form a cycle.",
  nodeId: 'a',
  portName: null,
  canvasPath: [],
  blockSource: null,
}

function stubValidation(findings: {
  errors?: ValidationFinding[]
  warnings?: ValidationFinding[]
  structure?: ValidationFinding[]
} = {}) {
  useWorkflowEditorStore.setState({
    validateWorkflowFindings: () => findings.errors ?? [],
    validateWorkflowWarningFindings: () => findings.warnings ?? [],
    ...(findings.structure ? { validateStructureFindings: () => findings.structure } : {}),
  } as Parameters<typeof useWorkflowEditorStore.setState>[0])
}

async function openFindings() {
  const toggle = await screen.findByTestId('workflow-findings-toggle')
  if (toggle.getAttribute('aria-expanded') !== 'true') await userEvent.click(toggle)
}

function awaitLiveAnswer() {
  return waitFor(() => {
    const state = useWorkflowEditorStore.getState()
    expect(state.analysis?.revision).toBe(state.revision)
  })
}

describe('the save answer', () => {
  beforeEach(() => {
    server.use(http.post('/api/workflows/analysis', () => HttpResponse.json({ title: 'down' }, { status: 503 })))
  })
  afterEach(() => { vi.useRealTimers() })

  function renderEditor(onSave: ComponentProps<typeof WorkflowEditor>['onSave']) {
    stubValidation()
    renderWithDataRouter(
      <WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={onSave} onClose={vi.fn()} />,
    )
  }

  it('a draft that does not compile says it did not publish, lists the diagnostics and offers no Publish', async () => {
    const user = setupUser()
    const onSave = vi.fn().mockResolvedValue(answer('DraftDoesNotCompile', [cycleDiagnostic]))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('workflow-editor-save-button'))

    const outcome = await screen.findByTestId('workflow-save-outcome')
    expect(outcome).toHaveAttribute('data-outcome', 'DraftDoesNotCompile')
    expect(outcome).toHaveTextContent(/draft v4, not published: it does not compile/)
    expect(within(screen.getByTestId('workflow-compile-markers')).getByText(cycleDiagnostic.message)).toBeInTheDocument()
    expect(screen.queryByTestId('workflow-save-outcome-publish')).not.toBeInTheDocument()
  })

  it.each(['Published', 'Unchanged', 'DraftCompiles'] as const)(
    'a %s answer that carries findings lists them and keeps saying what the save did',
    async (saved) => {
      const user = setupUser()
      const onSave = vi.fn().mockResolvedValue(answer(saved, [cycleDiagnostic]))
      renderEditor(onSave)

      await user.click(await screen.findByTestId('workflow-editor-save-button'))

      expect(await screen.findByTestId('workflow-save-outcome')).toHaveAttribute('data-outcome', saved)
      expect(within(await screen.findByTestId('workflow-compile-markers')).getByText(cycleDiagnostic.message)).toBeInTheDocument()
    },
  )

  const policyDiagnostic: CompilationDiagnosticResponse = {
    ...cycleDiagnostic, ruleId: 'subworkflow-callee-run-policy', message: 'The called workflow has a timeout.', nodeId: 'b',
  }
  const deviceDiagnostic: CompilationDiagnosticResponse = {
    ...cycleDiagnostic, ruleId: 'device-type-mismatch', message: 'The device is of another type.', nodeId: 'c',
  }

  it('an Unchanged answer without findings drops the policy finding a save left', async () => {
    const user = setupUser()
    const onSave = vi.fn()
      .mockResolvedValueOnce(answer('DraftCompiles', [policyDiagnostic]))
      .mockResolvedValueOnce(answer('Unchanged'))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('workflow-editor-save-draft-button'))
    await screen.findByText(policyDiagnostic.message)
    await user.click(screen.getByTestId('workflow-editor-save-button'))

    await waitFor(() => expect(screen.getByTestId('workflow-save-outcome')).toHaveAttribute('data-outcome', 'Unchanged'))
    expect(screen.queryByText(policyDiagnostic.message)).not.toBeInTheDocument()
  })

  it('a DraftUnchanged answer keeps the device finding beside the policy finding it carries', async () => {
    const user = setupUser()
    const onSave = vi.fn()
      .mockResolvedValueOnce(answer('DraftDoesNotCompile', [deviceDiagnostic]))
      .mockResolvedValueOnce(answer('DraftUnchanged', [policyDiagnostic]))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('workflow-editor-save-draft-button'))
    await screen.findByText(deviceDiagnostic.message)
    await user.click(screen.getByTestId('workflow-editor-save-draft-button'))

    await screen.findByText(policyDiagnostic.message)
    expect(screen.getByText(deviceDiagnostic.message)).toBeInTheDocument()
  })

  it.each([
    ['stored the version as a draft', 'bbbbbbbb-0000-4000-8000-000000000009', true],
    ['stored nothing', null, false],
  ] as const)('a refused rollback that %s says so', async (_case, draftVersionId, stored) => {
    const user = setupUser()
    const detail = 'The workflow does not compile: 1 problem(s).'
    vi.spyOn(api.workflows, 'rollback').mockRejectedValue(new ApiError(detail, 400, undefined, {
      title: 'Bad Request', status: 400, detail, diagnostics: [policyDiagnostic],
    }))
    vi.spyOn(api.workflows, 'get').mockResolvedValue(makeWorkflow({ draftVersionId }))
    queryClient.setQueryData(queryKeys.workflow(WORKFLOW_ID), makeWorkflow())
    queryClient.setQueryData(queryKeys.workflowVersions(WORKFLOW_ID), [])
    renderEditor(vi.fn())

    await user.click(await screen.findByTestId('drawer-rollback-to-1'))
    await user.click(await screen.findByRole('button', { name: 'Rollback' }))

    const refusal = await screen.findByTestId('workflow-save-refusal')
    expect(refusal).toHaveTextContent(detail)
    expect(refusal.textContent?.includes('A copy of version 1 was stored as a draft and is not published.')).toBe(stored)
    expect(queryClient.getQueryState(queryKeys.workflow(WORKFLOW_ID))?.isInvalidated).toBe(true)
    expect(queryClient.getQueryState(queryKeys.workflowVersions(WORKFLOW_ID))?.isInvalidated).toBe(true)
  })

  it('a published answer without findings clears the markers a failed save left', async () => {
    const user = setupUser()
    const onSave = vi.fn()
      .mockResolvedValueOnce(answer('DraftDoesNotCompile', [cycleDiagnostic]))
      .mockResolvedValueOnce(answer('Published'))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('workflow-editor-save-button'))
    await screen.findByTestId('workflow-compile-markers')
    await user.click(screen.getByTestId('workflow-editor-save-button'))

    await waitFor(() => expect(screen.getByTestId('workflow-save-outcome')).toHaveAttribute('data-outcome', 'Published'))
    expect(screen.queryByText(cycleDiagnostic.message)).not.toBeInTheDocument()
  })

  it('a compiling draft clears the markers a failed one left and offers Publish', async () => {
    const user = setupUser()
    const onSave = vi.fn()
      .mockResolvedValueOnce(answer('DraftDoesNotCompile', [cycleDiagnostic]))
      .mockResolvedValueOnce(answer('DraftCompiles'))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('workflow-editor-save-draft-button'))
    await screen.findByTestId('workflow-compile-markers')
    await user.click(screen.getByTestId('workflow-editor-save-draft-button'))

    await waitFor(() => expect(screen.getByTestId('workflow-save-outcome')).toHaveAttribute('data-outcome', 'DraftCompiles'))
    expect(screen.queryByTestId('workflow-compile-markers')).not.toBeInTheDocument()
    expect(screen.getByTestId('workflow-save-outcome-publish')).toBeInTheDocument()
  })

  it.each(['DraftNotJudged', 'DraftUnchanged'] as const)('%s keeps the markers: no verdict was reached on the draft', async (second) => {
    const user = setupUser()
    const onSave = vi.fn()
      .mockResolvedValueOnce(answer('DraftDoesNotCompile', [cycleDiagnostic]))
      .mockResolvedValueOnce(answer(second))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('workflow-editor-save-draft-button'))
    await screen.findByTestId('workflow-compile-markers')
    await user.click(screen.getByTestId('workflow-editor-save-draft-button'))

    await waitFor(() => expect(screen.getByTestId('workflow-save-outcome')).toHaveAttribute('data-outcome', second))
    expect(screen.getByTestId('workflow-save-outcome')).toHaveTextContent(/not published/)
    expect(screen.getByTestId('workflow-compile-markers')).toHaveTextContent(cycleDiagnostic.message)
  })

  it('an unchanged save is not "did not publish" and offers no Publish', async () => {
    const user = setupUser()
    renderEditor(vi.fn().mockResolvedValue(answer('Unchanged')))

    await user.click(await screen.findByTestId('workflow-editor-save-button'))

    const outcome = await screen.findByTestId('workflow-save-outcome')
    expect(outcome).toHaveAttribute('data-outcome', 'Unchanged')
    expect(outcome).not.toHaveTextContent(/not published/)
    expect(screen.queryByTestId('workflow-save-outcome-publish')).not.toBeInTheDocument()
  })

  it('409: says another write changed it and reloads the workflow on request, leaving the canvas unsaved until then', async () => {
    const user = setupUser()
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries')
    const detail = `Workflow '${WORKFLOW_ID}' was changed by another write after this one read it; nothing was published. Read it again and retry.`
    renderEditor(vi.fn().mockRejectedValue(new ApiError(detail, 409, undefined, { status: 409, detail })))
    act(() => useWorkflowEditorStore.setState({ isDirty: true }))

    await user.click(await screen.findByTestId('workflow-editor-save-button'))

    const refusal = await screen.findByTestId('workflow-save-refusal')
    expect(refusal).toHaveAttribute('data-refusal', 'changedByAnotherWrite')
    expect(refusal).toHaveTextContent(detail)
    expect(useWorkflowEditorStore.getState().isDirty).toBe(true)

    await user.click(screen.getByTestId('workflow-save-reload'))
    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['workflows', WORKFLOW_ID] })
    invalidate.mockRestore()
  })

  it('503 with Retry-After: sends the same save again once the delay has passed, and not before', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'], shouldAdvanceTime: true })
    const user = setupUser()
    const storedWorkflow = {
      ...makeWorkflow(),
      id: '6b1a0000-0000-4000-8000-000000000001',
      createdByUserId: '11111111-0000-4000-8000-000000000001',
      createdAtUtc: '2026-09-28T10:00:00Z',
      updatedAtUtc: '2026-09-28T10:00:00Z',
    }
    const { cascade: _cascade, ...deferred } = answer('PublishDeferred')
    void _cascade
    const stored = {
      title: 'Service Unavailable', status: 503,
      detail: 'The save is stored as the draft of the workflow, and publishing it could not be finished. Publish the draft again later.',
      ...deferred,
      droppedSecrets: [],
      workflow: storedWorkflow,
    }
    let sentAt = 0
    const onSave = vi.fn()
      .mockImplementationOnce(() => {
        sentAt = Date.now()
        return Promise.reject(new ApiError(stored.detail, 503, undefined, stored, 1))
      })
      .mockResolvedValueOnce(answer('Published'))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('workflow-editor-save-button'))

    const refusal = await screen.findByTestId('workflow-save-refusal')
    expect(refusal).toHaveAttribute('data-refusal', 'publishOwed')
    expect(refusal).toHaveTextContent(/Trying again in 1 s/)
    vi.advanceTimersByTime(Math.max(0, sentAt + 999 - Date.now()))
    expect(onSave).toHaveBeenCalledTimes(1)

    act(() => { vi.advanceTimersByTime(1000) })
    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(2), { timeout: 3000 })
    expect(onSave.mock.calls[1]).toEqual(onSave.mock.calls[0])
    await waitFor(() => expect(screen.getByTestId('workflow-save-outcome')).toHaveAttribute('data-outcome', 'Published'))
  })

  it('400 of an unreadable draft: shows the detail and sends nothing else, never a silent draft-only save', async () => {
    const user = setupUser()
    const detail = 'The workflow is invalid: the definition has no nodes array.'
    const onSave = vi.fn().mockRejectedValue(new ApiError(detail, 400, undefined, { status: 400, detail }))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('workflow-editor-save-button'))

    expect(await screen.findByTestId('workflow-save-refusal')).toHaveTextContent(detail)
    expect(onSave).toHaveBeenCalledTimes(1)
    expect(onSave.mock.calls[0]![0].autoPublish).toBe(true)
  })
})

describe('a retry repeats the refused request', () => {
  afterEach(() => { vi.useRealTimers() })
  const fakeClock = () => vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'], shouldAdvanceTime: true })

  const storedWorkflow: WorkflowResponse = {
    ...makeWorkflow(),
    id: '6b1a0000-0000-4000-8000-000000000001',
    createdByUserId: '11111111-0000-4000-8000-000000000001',
    createdAtUtc: '2026-09-28T10:00:00Z',
    updatedAtUtc: '2026-09-28T10:00:00Z',
  }
  const publishOwed = (retryAfter: number) => {
    const { cascade: _cascade, ...deferred } = answer('PublishDeferred')
    void _cascade
    const detail = 'The save is stored as the draft of the workflow, and publishing it could not be finished. Publish the draft again later.'
    return new ApiError(detail, 503, undefined, { title: 'Service Unavailable', status: 503, detail, ...deferred, droppedSecrets: [], workflow: storedWorkflow }, retryAfter)
  }
  const unanswered = (retryAfter: number) => {
    const detail = "Whether version 'x' of workflow 'y' compiles could not be answered, so it was not made current. Nothing was published; asking again may succeed."
    return new ApiError(detail, 503, undefined, { status: 503, detail }, retryAfter)
  }
  const editLater = () => act(() => useWorkflowEditorStore.setState((state) => ({
    nodes: [...state.nodes, { id: 'edited-while-waiting', blockTypeId: 'Log', position: { x: 1, y: 1 }, configuration: {} }],
    isDirty: true,
  })))
  const canvasHoldsLaterEdit = () =>
    JSON.stringify(useWorkflowEditorStore.getState().getWorkflowDefinition()).includes('edited-while-waiting')

  function renderEditor(onSave: ComponentProps<typeof WorkflowEditor>['onSave'], onClose = vi.fn()) {
    stubValidation()
    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={onSave} onClose={onClose} />)
    return onClose
  }

  type Door = {
    name: string
    arrange: () => { calls: () => unknown[][] }
    act: (user: ReturnType<typeof setupUser>) => Promise<void>
  }
  const doors: Door[] = [
    {
      name: 'update',
      arrange: () => {
        const onSave = vi.fn().mockRejectedValueOnce(publishOwed(1)).mockResolvedValueOnce(answer('Published'))
        doorSave = onSave
        return { calls: () => onSave.mock.calls }
      },
      act: async (user) => user.click(await screen.findByTestId('workflow-editor-save-button')),
    },
    {
      name: 'publish',
      arrange: () => {
        const publish = vi.spyOn(api.workflows, 'publish').mockRejectedValueOnce(unanswered(1)).mockResolvedValueOnce(makeWorkflow())
        return { calls: () => publish.mock.calls }
      },
      act: async (user) => user.click(await screen.findByTestId('drawer-publish')),
    },
    {
      name: 'rollback',
      arrange: () => {
        const rollback = vi.spyOn(api.workflows, 'rollback').mockRejectedValueOnce(unanswered(1)).mockResolvedValueOnce(makeWorkflow())
        return { calls: () => rollback.mock.calls }
      },
      act: async (user) => {
        await user.click(await screen.findByTestId('drawer-rollback-to-1'))
        await user.click(await screen.findByRole('button', { name: 'Rollback' }))
      },
    },
  ]
  let doorSave: ReturnType<typeof vi.fn> | null = null

  it.each(doors)('$name: the automatic retry sends the same request, and an edit made while it waited stays unsaved', async (door) => {
    fakeClock()
    const user = setupUser()
    doorSave = null
    const { calls } = door.arrange()
    const onSave = doorSave ?? vi.fn().mockResolvedValue(answer('Published'))
    const onClose = renderEditor(onSave)

    await door.act(user)
    expect(await screen.findByTestId('workflow-save-refusal')).toHaveTextContent(/Trying again in 1 s/)
    editLater()

    await vi.advanceTimersByTimeAsync(1000)
    await waitFor(() => expect(calls()).toHaveLength(2), { timeout: 3000 })
    expect(calls()[1]).toEqual(calls()[0])
    await waitFor(() => expect(screen.getByTestId('workflow-save-outcome')).toHaveAttribute('data-outcome', 'Published'))
    expect(screen.getByTestId('workflow-save-outcome')).toHaveTextContent(/Edits made after it was sent are not saved yet/)
    expect(String(calls()[1])).not.toContain('edited-while-waiting')
    expect(canvasHoldsLaterEdit()).toBe(true)
    expect(useWorkflowEditorStore.getState().isDirty).toBe(true)
    expect(onClose).not.toHaveBeenCalled()
    if (door.name !== 'update') expect(onSave).not.toHaveBeenCalled()
  })

  it('Retry now after a rollback refused 503 repeats the rollback and never saves the canvas', async () => {
    const user = setupUser()
    const rollback = vi.spyOn(api.workflows, 'rollback').mockRejectedValueOnce(unanswered(60)).mockResolvedValueOnce(makeWorkflow())
    const onSave = vi.fn().mockResolvedValue(answer('Published'))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('drawer-rollback-to-1'))
    await user.click(await screen.findByRole('button', { name: 'Rollback' }))
    expect(await screen.findByTestId('workflow-save-refusal')).toHaveAttribute('data-refusal', 'compileUnanswered')
    await user.click(screen.getByTestId('workflow-save-retry'))

    await waitFor(() => expect(rollback).toHaveBeenCalledTimes(2))
    expect(rollback.mock.calls[1]).toEqual([WORKFLOW_ID, 1])
    expect(onSave).not.toHaveBeenCalled()
  })

  it('retries by itself once only: a second 503 waits for Retry now', async () => {
    fakeClock()
    const user = setupUser()
    const onSave = vi.fn().mockRejectedValueOnce(publishOwed(1)).mockRejectedValueOnce(publishOwed(1))
    renderEditor(onSave)

    await user.click(await screen.findByTestId('workflow-editor-save-button'))
    expect(await screen.findByTestId('workflow-save-refusal')).toHaveTextContent(/Trying again in 1 s/)
    await vi.advanceTimersByTimeAsync(1000)
    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(2), { timeout: 3000 })
    await waitFor(() => expect(screen.getByTestId('workflow-save-refusal')).not.toHaveTextContent(/Trying again/))
    await vi.advanceTimersByTimeAsync(1500)
    expect(onSave).toHaveBeenCalledTimes(2)
    expect(screen.getByTestId('workflow-save-retry')).toBeInTheDocument()
  })

  it('a 503 that stored the draft marks the sent text saved when nothing was edited since', async () => {
    const user = setupUser()
    renderEditor(vi.fn().mockRejectedValue(publishOwed(60)))
    act(() => useWorkflowEditorStore.setState({ isDirty: true }))

    await user.click(await screen.findByTestId('workflow-editor-save-button'))

    await screen.findByTestId('workflow-save-refusal')
    expect(useWorkflowEditorStore.getState().isDirty).toBe(false)
  })

  it.each(['Published', 'Unchanged', 'DraftDoesNotCompile', 'DraftCompiles', 'DraftNotJudged', 'DraftUnchanged'] as const)(
    'a save answered %s keeps the editor open', async (outcome) => {
      const user = setupUser()
      const onClose = renderEditor(vi.fn().mockResolvedValue(answer(outcome, outcome === 'DraftDoesNotCompile' ? [cycleDiagnostic] : [])))
      const publishes = outcome === 'Published' || outcome === 'Unchanged'

      await user.click(await screen.findByTestId(publishes ? 'workflow-editor-save-button' : 'workflow-editor-save-draft-button'))

      await screen.findByTestId('workflow-save-outcome')
      expect(onClose).not.toHaveBeenCalled()
      expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument()
    })

  it('a publish that disabled automations keeps the editor open for the page to show them', async () => {
    const user = setupUser()
    const onClose = renderEditor(vi.fn().mockResolvedValue({
      ...answer('Published'),
      cascade: { hasErrors: true, disabledAutomations: [{ automationId: 'a1', automationName: 'Nightly', reason: 'Input gone.' }] },
    }))

    await user.click(await screen.findByTestId('workflow-editor-save-button'))

    await screen.findByTestId('workflow-save-outcome')
    expect(onClose).not.toHaveBeenCalled()
  })
})

describe('a refetched workflow and the edits on the canvas', () => {
  beforeEach(() => stubValidation({ structure: [] }))
  afterEach(() => {
    resetStore()
  })

  const fromServer = makeWorkflow({
    definitionJson: JSON.stringify({ nodes: [{ id: 'from-server', blockTypeId: 'Log', position: { x: 0, y: 0 }, configuration: {} }], edges: [] }),
  })
  function Host({ onSave }: { onSave: ComponentProps<typeof WorkflowEditor>['onSave'] }) {
    const [workflow, setWorkflow] = useState(makeWorkflow())
    return (
      <>
        <button data-testid="refetch" onClick={() => setWorkflow({ ...fromServer })} />
        <WorkflowEditor workflow={workflow} blockTypes={blockTypes} onSave={onSave} onClose={vi.fn()} />
      </>
    )
  }
  const canvasIds = () => useWorkflowEditorStore.getState().nodes.map((n) => n.id)
  const edit = () => act(() => useWorkflowEditorStore.setState((state) => ({
    nodes: [...state.nodes, { id: 'unsaved-edit', blockTypeId: 'Log', position: { x: 1, y: 1 }, configuration: {} }],
    isDirty: true,
  })))

  it('keeps unsaved edits over a refetch', async () => {
    const user = setupUser()
    renderWithDataRouter(<Host onSave={vi.fn()} />)
    await screen.findByTestId('workflow-editor-save-button')
    edit()

    await user.click(screen.getByTestId('refetch'))

    expect(canvasIds()).toContain('unsaved-edit')
    expect(canvasIds()).not.toContain('from-server')
    expect(useWorkflowEditorStore.getState().isDirty).toBe(true)
  })

  it('loads a refetch over a canvas with nothing unsaved', async () => {
    const user = setupUser()
    renderWithDataRouter(<Host onSave={vi.fn()} />)
    await screen.findByTestId('workflow-editor-save-button')

    await user.click(screen.getByTestId('refetch'))

    expect(canvasIds()).toContain('from-server')
  })

  it('loads the refetch a Reload asked for, over unsaved edits', async () => {
    const user = setupUser()
    const detail = `Workflow '${WORKFLOW_ID}' was changed by another write after this one read it; nothing was published. Read it again and retry.`
    renderWithDataRouter(<Host onSave={vi.fn().mockRejectedValue(new ApiError(detail, 409, undefined, { status: 409, detail }))} />)
    await screen.findByTestId('workflow-editor-save-button')
    edit()
    await user.click(screen.getByTestId('workflow-editor-save-button'))
    await user.click(await screen.findByTestId('workflow-save-reload'))

    await user.click(screen.getByTestId('refetch'))

    expect(canvasIds()).toContain('from-server')
    expect(canvasIds()).not.toContain('unsaved-edit')
  })
})

describe('publishing from the version history', () => {
  beforeEach(() => stubValidation())
  afterEach(() => {
    resetStore()
  })

  it('a 400 shows its detail and the diagnostics as markers', async () => {
    const user = setupUser()
    const detail = 'The workflow does not compile: 1 problem(s), the first is cycle: a cycle.'
    vi.spyOn(api.workflows, 'publish').mockRejectedValue(new ApiError(detail, 400, undefined, {
      title: 'Bad Request', status: 400, detail, diagnostics: [cycleDiagnostic],
    }))
    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />)
    await awaitLiveAnswer()

    await user.click(await screen.findByTestId('drawer-publish'))

    const refusal = await screen.findByTestId('workflow-save-refusal')
    expect(refusal).toHaveAttribute('data-refusal', 'doesNotCompile')
    expect(refusal).toHaveTextContent(detail)
    expect(screen.getByTestId('workflow-compile-markers')).toHaveTextContent(cycleDiagnostic.message)
  })

  it('a 409 offers Reload', async () => {
    const user = setupUser()
    const detail = `Workflow '${WORKFLOW_ID}' was changed by another write after this one read it; nothing was published. Read it again and retry.`
    vi.spyOn(api.workflows, 'publish').mockRejectedValue(new ApiError(detail, 409, undefined, { status: 409, detail }))
    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />)

    await user.click(await screen.findByTestId('drawer-publish'))

    expect(await screen.findByTestId('workflow-save-refusal')).toHaveAttribute('data-refusal', 'changedByAnotherWrite')
    expect(screen.getByTestId('workflow-save-reload')).toBeInTheDocument()
  })
})

describe('the workflow list after a publish or rollback from the editor', () => {
  beforeEach(() => stubValidation())
  afterEach(() => {
    resetStore()
  })

  it.each([
    { door: 'publish', act: async (user: ReturnType<typeof setupUser>) => user.click(await screen.findByTestId('drawer-publish')) },
    {
      door: 'rollback',
      act: async (user: ReturnType<typeof setupUser>) => {
        await user.click(await screen.findByTestId('drawer-rollback-to-1'))
        await user.click(await screen.findByRole('button', { name: 'Rollback' }))
      },
    },
  ])('a $door marks the list and its script holders stale, so a fixed workflow loses its Scripting off badge', async ({ act: perform }) => {
    const user = setupUser()
    vi.spyOn(api.workflows, 'publish').mockResolvedValue(makeWorkflow({ currentVersionNumber: 2 }))
    vi.spyOn(api.workflows, 'rollback').mockResolvedValue(makeWorkflow({ currentVersionNumber: 2 }))
    queryClient.setQueryData(queryKeys.workflows, [])
    queryClient.setQueryData(queryKeys.workflowScriptHolders, { publishedHolderIds: [WORKFLOW_ID], draftHolderIds: [] })
    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />)

    await perform(user)

    await waitFor(() => expect(queryClient.getQueryState(queryKeys.workflowScriptHolders)?.isInvalidated).toBe(true))
    expect(queryClient.getQueryState(queryKeys.workflows)?.isInvalidated).toBe(true)
  })
})

describe('a document the editor cannot open', () => {
  it.each([
    ['a node with no position', JSON.stringify({ nodes: [{ id: 'n1', blockTypeId: 'SetDeviceState', configuration: {} }], edges: [] }), /cannot be read: a node with no 'position' \(rule L7/],
    ['a text that is not JSON', '{"nodes": [', /cannot be read/],
  ])('%s: shown, no entry node added, and no save offered', async (_label, definitionJson, sentence) => {
    const user = setupUser({ pointerEventsCheck: 0 })
    const onSave = vi.fn()
    renderWithDataRouter(
      <WorkflowEditor workflow={makeWorkflow({ definitionJson })} blockTypes={blockTypes} onSave={onSave} onClose={vi.fn()} />,
    )

    expect(await screen.findByTestId('loaded-document-fault')).toHaveTextContent(sentence)
    expect(useWorkflowEditorStore.getState().nodes).toEqual([])
    expect(screen.getByTestId('workflow-editor-save-button')).toBeDisabled()
    expect(screen.getByTestId('workflow-editor-save-draft-button')).toBeDisabled()
    await user.click(screen.getByTestId('workflow-editor-save-button'))
    expect(onSave).not.toHaveBeenCalled()
  })
})

describe('findings on sub-canvases', () => {
  const port = (name: string) => ({ name, displayName: name, type: 'String', isRequired: false })
  const catalogue: WorkflowBlockTypeResponse[] = [
    {
      blockTypeId: 'IfElse', displayName: 'If / Else', description: '', category: 'Control',
      inputs: [port('Condition')], outputs: [], hasDynamicPorts: false, configurationSchema: [],
      subCanvasNames: ['Then', 'Else'], subCanvasInputs: {}, subCanvasOutputs: {}, supportsDeclaredOutputs: false,
    },
    {
      blockTypeId: 'SetDeviceState', displayName: 'Set Device State', description: '', category: 'Device',
      inputs: [], outputs: [], hasDynamicPorts: false, configurationSchema: [],
      subCanvasNames: [], subCanvasInputs: {}, subCanvasOutputs: {}, supportsDeclaredOutputs: false,
    },
  ]
  const branch = (prefix: string) => ({
    nodes: [
      { id: `${prefix}-in`, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
      { id: `${prefix}-act`, blockTypeId: 'SetDeviceState', position: { x: 100, y: 0 }, configuration: {} },
      { id: `${prefix}-out`, blockTypeId: 'WorkflowOutput', position: { x: 200, y: 0 }, configuration: {} },
    ],
    edges: [
      { id: `${prefix}-e1`, sourceNodeId: `${prefix}-in`, targetNodeId: `${prefix}-act`, mappings: {} },
      { id: `${prefix}-e2`, sourceNodeId: `${prefix}-act`, targetNodeId: `${prefix}-out`, mappings: {} },
    ],
  })
  const document = {
    nodes: [
      { id: 'in', blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
      { id: 'if1', blockTypeId: 'IfElse', position: { x: 100, y: 0 }, configuration: {}, subCanvases: { Then: branch('then') } },
      { id: 'plug1', blockTypeId: 'PluginLoop', position: { x: 100, y: 100 }, configuration: {}, subCanvases: { Body: branch('body') } },
    ],
    edges: [
      { id: 'r1', sourceNodeId: 'in', targetNodeId: 'if1', mappings: {} },
      { id: 'r2', sourceNodeId: 'in', targetNodeId: 'plug1', mappings: {} },
    ],
  }
  const thenPath = [{ nodeId: 'if1', branchName: 'Then' }]
  type SavedCanvas = { nodes: { id: string; subCanvases?: Record<string, SavedCanvas> }[] }
  const bodyPath = [{ nodeId: 'plug1', branchName: 'Body' }]

  function renderDocument(onSave = vi.fn().mockResolvedValue(answer('Published'))) {
    renderWithDataRouter(
      <WorkflowEditor
        workflow={makeWorkflow({ definitionJson: JSON.stringify(document) })}
        blockTypes={catalogue}
        onSave={onSave}
        onClose={vi.fn()}
      />,
    )
    return onSave
  }

  it('labels a finding by the node on its own canvas, and a click opens that canvas and flashes the node', async () => {
    const user = setupUser()
    stubValidation({ warnings: [{ nodeId: 'then-act', message: 'Output unset.', canvasPath: thenPath }], structure: [] })
    renderDocument()

    await openFindings()
    const group = await screen.findByText('Set Device State in Then of If / Else')
    await user.click(group)

    const state = useWorkflowEditorStore.getState()
    expect(state.canvasStack.map((f) => ({ nodeId: f.parentNodeId, branchName: f.subCanvasName }))).toEqual(thenPath)
    expect(state.selectedNodeId).toBe('then-act')
    expect(state.flashNodeId).toBe('then-act')
  })

  describe('device-model findings', () => {
    const deviceId = '99999999-9999-4999-8999-999999999999'
    const modelFinding = (id: string, blockId: string, message: string) => ({
      id, deviceId, objectType: 'workflow', objectId: '56565656-5656-4565-8565-565656565656', reference: `node:${blockId}:switch.isOn`,
      code: 'device.capability.missing', message, severity: 'Error', modelEventId: null,
      createdAtUtc: '2026-04-09T10:00:00Z', clearedAtUtc: null,
    })

    it('shows a finding under the block it names, opens that canvas on click, and picks up a pushed one', async () => {
      useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
      const user = setupUser()
      let open = [modelFinding('12121212-1212-4121-8121-121212121212', 'then-act', 'Capability isOn no longer exists')]
      server.use(http.get('/api/model-findings', ({ request }) => {
        expect(new URL(request.url).searchParams.get('objectId')).toBe(WORKFLOW_ID)
        return HttpResponse.json(open)
      }))
      stubValidation({ warnings: [], structure: [] })
      renderDocument()

      await openFindings()
      const panel = await screen.findByTestId('workflow-model-findings')
      expect(await within(panel).findByText('Set Device State in Then of If / Else')).toBeInTheDocument()
      expect(within(panel).getByText('Capability isOn no longer exists')).toBeInTheDocument()

      await user.click(within(panel).getByText('Capability isOn no longer exists'))
      const state = useWorkflowEditorStore.getState()
      expect(state.canvasStack.map((f) => ({ nodeId: f.parentNodeId, branchName: f.subCanvasName }))).toEqual(thenPath)
      expect(state.selectedNodeId).toBe('then-act')

      open = [...open, modelFinding('34343434-3434-4343-8343-343434343434', 'body-act', 'Channel 3 no longer exists')]
      act(() => relayDeviceModelFindingsChanged({ deviceId, objects: [{ objectType: 'workflow', objectId: WORKFLOW_ID }] }))

      expect(await screen.findByText('Channel 3 no longer exists')).toBeInTheDocument()
    })

    it('says the canvas shows a draft, and lists a finding whose block the draft lacks without a way to open it', async () => {
      useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
      const getVersionSpy = vi.spyOn(api.workflows, 'getVersion').mockResolvedValue({
        id: DRAFT_VERSION_ID, workflowId: WORKFLOW_ID, versionNumber: 2,
        definitionJson: JSON.stringify({ nodes: [{ id: 'draft-only', blockTypeId: 'DraftBlock', position: { x: 0, y: 0 }, configuration: {} }], edges: [] }),
        inputParametersJson: '[]', outputParametersJson: '[]', createdByUserId: '11111111-0000-0000-0000-000000000001',
        createdAtUtc: '2026-05-30T10:00:00Z', changeMessage: null, isPublished: false, publishedAtUtc: null,
      })
      server.use(http.get('/api/model-findings', () => HttpResponse.json([
        modelFinding('12121212-1212-4121-8121-121212121212', 'then-act', 'Capability isOn no longer exists'),
      ])))
      stubValidation({ warnings: [], structure: [] })
      renderWithDataRouter(
        <WorkflowEditor
          workflow={makeWorkflow({ definitionJson: JSON.stringify(document), draftVersionId: DRAFT_VERSION_ID, draftVersionNumber: 2 })}
          blockTypes={catalogue}
          onSave={vi.fn()}
          onClose={vi.fn()}
        />,
      )

      await openFindings()
      const panel = await screen.findByTestId('workflow-model-findings')
      expect(await within(panel).findByTestId('workflow-model-findings-draft-note')).toHaveTextContent('unpublished draft')
      expect(within(panel).getByText('Set Device State block (not on the canvas)')).toBeInTheDocument()
      expect(within(panel).getByText('Capability isOn no longer exists')).toBeInTheDocument()
      expect(within(panel).queryByRole('button')).not.toBeInTheDocument()
      getVersionSpy.mockRestore()
    })

    it('says nothing about a draft when the canvas shows the published version', async () => {
      useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
      server.use(http.get('/api/model-findings', () => HttpResponse.json([
        modelFinding('12121212-1212-4121-8121-121212121212', 'then-act', 'Capability isOn no longer exists'),
      ])))
      stubValidation({ warnings: [], structure: [] })
      renderDocument()

      await openFindings()
      await within(await screen.findByTestId('workflow-model-findings')).findByRole('button', { name: 'Set Device State in Then of If / Else' })
      expect(screen.queryByTestId('workflow-model-findings-draft-note')).not.toBeInTheDocument()
    })

    it('opens the block canvas from the keyboard', async () => {
      useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
      const user = setupUser()
      server.use(http.get('/api/model-findings', () => HttpResponse.json([
        modelFinding('12121212-1212-4121-8121-121212121212', 'then-act', 'Capability isOn no longer exists'),
      ])))
      stubValidation({ warnings: [], structure: [] })
      renderDocument()

      await openFindings()
      const panel = await screen.findByTestId('workflow-model-findings')
      const block = await within(panel).findByRole('button', { name: 'Set Device State in Then of If / Else' })
      block.focus()
      await user.keyboard('{Enter}')

      const state = useWorkflowEditorStore.getState()
      expect(state.canvasStack.map((f) => ({ nodeId: f.parentNodeId, branchName: f.subCanvasName }))).toEqual(thenPath)
      expect(state.selectedNodeId).toBe('then-act')
    })

    it('does not ask for findings without devices.view', async () => {
      useAuthStore.getState().setAuthenticated(buildUser(['automations.manage']))
      let requests = 0
      server.use(http.get('/api/model-findings', () => { requests += 1; return HttpResponse.json([], { status: 403 }) }))
      stubValidation({ warnings: [], structure: [] })
      renderDocument()

      await screen.findByTestId('workflow-canvas')
      expect(screen.queryByTestId('workflow-model-findings')).not.toBeInTheDocument()
      expect(requests).toBe(0)
    })

    it('shows nothing when the workflow has no findings', async () => {
      stubValidation({ warnings: [], structure: [] })
      renderDocument()

      await screen.findByTestId('workflow-canvas')
      expect(screen.queryByTestId('workflow-model-findings')).not.toBeInTheDocument()
    })
  })

  it('does not open a branch of a container the catalogue does not have, and says why', async () => {
    const user = setupUser()
    stubValidation({ warnings: [{ nodeId: 'body-act', message: 'Output unset.', canvasPath: bodyPath }], structure: [] })
    renderDocument()

    await openFindings()
    await user.click(await screen.findByText(/in Body of PluginLoop/))

    expect(useWorkflowEditorStore.getState().canvasStack).toEqual([])
    expect(screen.getByTestId('finding-navigation-notice')).toHaveTextContent(/'PluginLoop', which the block catalogue does not have/)
  })

  const nested = {
    ...document,
    nodes: document.nodes.map((n) => n.id === 'if1'
      ? { ...n, subCanvases: { Then: { ...branch('then'), nodes: [...branch('then').nodes, { id: 'if2', blockTypeId: 'IfElse', position: { x: 0, y: 100 }, configuration: {}, subCanvases: { Else: branch('else') } }] } } }
      : n),
  }
  const elsePath = [...thenPath, { nodeId: 'if2', branchName: 'Else' }]
  function renderNested() {
    renderWithDataRouter(
      <WorkflowEditor workflow={makeWorkflow({ definitionJson: JSON.stringify(nested) })} blockTypes={catalogue} onSave={vi.fn()} onClose={vi.fn()} />,
    )
  }

  it('names each container of a nested branch by the block it is, looked up on its own canvas', async () => {
    stubValidation({ warnings: [{ nodeId: 'else-act', message: 'Output unset.', canvasPath: elsePath }], structure: [] })
    renderNested()

    await openFindings()
    expect(await screen.findByText('Set Device State in Then of If / Else → Else of If / Else')).toBeInTheDocument()
  })

  it('opens a nested branch from inside another branch: the path is walked from the root', async () => {
    const user = setupUser()
    stubValidation({
      warnings: [
        { nodeId: 'then-act', message: 'Output unset.', canvasPath: thenPath },
        { nodeId: 'else-act', message: 'Output unset.', canvasPath: elsePath },
      ],
      structure: [],
    })
    renderNested()

    const openPath = () => useWorkflowEditorStore.getState().canvasStack.map((f) => ({ nodeId: f.parentNodeId, branchName: f.subCanvasName }))

    await openFindings()
    await user.click(await screen.findByText('Set Device State in Then of If / Else'))
    await user.click(screen.getByText('Set Device State in Then of If / Else → Else of If / Else'))
    expect(openPath()).toEqual(elsePath)
    expect(useWorkflowEditorStore.getState().selectedNodeId).toBe('else-act')

    await user.click(screen.getByText('Set Device State in Then of If / Else'))
    expect(openPath()).toEqual(thenPath)
    expect(useWorkflowEditorStore.getState().selectedNodeId).toBe('then-act')
  })

  it('does not open a branch its container does not declare, and says why', async () => {
    const user = setupUser()
    stubValidation({ warnings: [{ nodeId: 'then-act', message: 'Output unset.', canvasPath: [{ nodeId: 'if1', branchName: 'Loop' }] }], structure: [] })
    renderDocument()

    await openFindings()
    await user.click(await screen.findByText(/in Loop of If \/ Else/))

    expect(useWorkflowEditorStore.getState().canvasStack).toEqual([])
    expect(screen.getByTestId('finding-navigation-notice')).toHaveTextContent(/'If \/ Else' declares no branch 'Loop'/)
  })

  it('a save after following findings keeps the entry and exit nodes of every canvas', async () => {
    const user = setupUser()
    stubValidation({
      warnings: [
        { nodeId: 'body-act', message: 'Output unset.', canvasPath: bodyPath },
        { nodeId: 'then-act', message: 'Output unset.', canvasPath: thenPath },
      ],
      structure: [],
    })
    const onSave = renderDocument()

    await openFindings()
    await user.click(await screen.findByText(/in Body of PluginLoop/))
    await user.click(screen.getByText('Set Device State in Then of If / Else'))
    await user.click(screen.getByTestId('workflow-editor-save-button'))

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    const saved: SavedCanvas = JSON.parse(onSave.mock.calls[0]![0].definition)
    const ids = (canvas: SavedCanvas) => canvas.nodes.map((n) => n.id)
    const branchOf = (id: string, name: string): SavedCanvas =>
      saved.nodes.find((n) => n.id === id)?.subCanvases?.[name] ?? { nodes: [] }
    expect(ids(saved)).toEqual(expect.arrayContaining(['in', 'if1', 'plug1']))
    expect(ids(branchOf('if1', 'Then'))).toEqual(expect.arrayContaining(['then-in', 'then-act', 'then-out']))
    expect(ids(branchOf('plug1', 'Body'))).toEqual(['body-in', 'body-act', 'body-out'])
  })

  it('a wire naming a missing node on a branch can be removed from the save dialog, and the save then goes through', async () => {
    const user = setupUser()
    stubValidation()
    const dangling = {
      ...document,
      nodes: document.nodes.map((n) => n.id === 'if1'
        ? { ...n, subCanvases: { Then: { ...branch('then'), edges: [...branch('then').edges, { id: 'ghost-wire', sourceNodeId: 'then-act', targetNodeId: 'ghost', mappings: {} }] } } }
        : n),
    }
    const onSave = vi.fn().mockResolvedValue(answer('Published'))
    renderWithDataRouter(
      <WorkflowEditor workflow={makeWorkflow({ definitionJson: JSON.stringify(dangling) })} blockTypes={catalogue} onSave={onSave} onClose={vi.fn()} />,
    )

    await user.click(await screen.findByTestId('workflow-editor-save-button'))
    expect(await screen.findByText(/names target node 'ghost'/)).toBeInTheDocument()
    expect(onSave).not.toHaveBeenCalled()

    await user.click(screen.getByTestId('structural-finding-remove-wire'))
    await user.click(screen.getByRole('button', { name: 'Close' }))
    await user.click(screen.getByTestId('workflow-editor-save-button'))

    await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
    expect(onSave.mock.calls[0]![0].definition).not.toContain('ghost-wire')
  })
})

describe('the editor and the port-type vocabulary', () => {
  beforeEach(() => {
    resetWorkflowEditorStore()
    queryClient.removeQueries({ queryKey: portTypeVocabularyQuery.queryKey })
  })

  it('renders no editor before the vocabulary is read, and opens it on the served one', async () => {
    let release: () => void = () => {}
    const held = new Promise<void>((resolve) => { release = resolve })
    server.use(http.get('/api/workflows/port-types', async () => {
      await held
      return HttpResponse.json(SERVED_PORT_TYPE_VOCABULARY)
    }))

    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />)

    expect(await screen.findByTestId('workflow-editor-vocabulary-loading')).toBeInTheDocument()
    expect(screen.queryByTestId('workflow-editor-save-button')).toBeNull()

    release()

    expect(await screen.findByTestId('workflow-editor-save-button')).toBeInTheDocument()
    expect(currentWorkflowEditorSession().portTypes.has('Device')).toBe(true)
  })

  it('says the editor is unavailable, and why, when the vocabulary cannot be read', async () => {
    server.use(http.get('/api/workflows/port-types', () =>
      HttpResponse.json({ title: 'Forbidden', status: 403, detail: 'An access token is required.' }, { status: 403 })))

    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />)

    expect(await screen.findByTestId('workflow-editor-unavailable')).toHaveTextContent('An access token is required.')
    expect(screen.queryByTestId('workflow-editor-save-button')).toBeNull()
  })

  it('offers the page’s way back while the vocabulary is read', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    let release: () => void = () => {}
    const held = new Promise<void>((resolve) => { release = resolve })
    server.use(http.get('/api/workflows/port-types', async () => {
      await held
      return HttpResponse.json(SERVED_PORT_TYPE_VOCABULARY)
    }))

    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={vi.fn()} onClose={onClose} />)

    await user.click(await screen.findByTestId('workflow-editor-close'))
    expect(onClose).toHaveBeenCalledTimes(1)

    release()
    expect(await screen.findByTestId('workflow-editor-save-button')).toBeInTheDocument()
  })
})

const DEBUG_WORKFLOW_ID = '0b6f7d3e-9f0c-4a55-8d5a-6f3f7c0d1e21'
const DEBUG_SESSION_ID = '5c1d7a52-2f3a-4c27-9a4e-1c0d7b6f8e90'
const declared = JSON.stringify([{ name: 'label', displayName: 'Label', type: 'string', isRequired: true }])

function renderDebugEditor(inputParametersJson: string) {
  const workflow = makeWorkflow({ id: DEBUG_WORKFLOW_ID, inputParametersJson })
  server.use(
    http.get(`/api/workflows/${DEBUG_WORKFLOW_ID}`, () => HttpResponse.json({
      ...workflow,
      isEnabled: true,
      createdByUserId: '11111111-0000-0000-0000-000000000001',
      createdAtUtc: '2026-03-31T18:00:00Z',
      updatedAtUtc: '2026-03-31T18:00:00Z',
    })),
  )
  renderWithDataRouter(<WorkflowEditor workflow={workflow} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />)
}

const startButton = () => screen.findByRole('button', { name: 'Start debug session' })


describe('starting the debugger from the editor', () => {
  beforeEach(() => {
    debugPanelProps.length = 0
    debugSessionCalls.createSession.mockResolvedValue({ id: DEBUG_SESSION_ID })
    debugSessionCalls.startExecution.mockResolvedValue(undefined)
  })

  it('hands the start the inputs entered in the dialog', async () => {
    renderDebugEditor(declared)
    const user = setupUser()

    await user.click(await startButton())
    await user.type(await screen.findByRole('textbox', { name: /Label/ }), 'porch')
    await user.click(screen.getByTestId('debug-start-confirm'))

    await waitFor(() => expect(debugSessionCalls.startExecution).toHaveBeenCalled())
    expect(debugSessionCalls.startExecution).toHaveBeenCalledWith(DEBUG_SESSION_ID, '{"label":"porch"}')
  })

  it('starts at once, without asking, a workflow that declares no parameters', async () => {
    renderDebugEditor('[]')
    const user = setupUser()

    await user.click(await startButton())

    await waitFor(() => expect(debugSessionCalls.startExecution).toHaveBeenCalledWith(DEBUG_SESSION_ID, '{}'))
    expect(screen.queryByTestId('debug-start-dialog')).not.toBeInTheDocument()
  })

  it('shows a start the server refused 400 with its diagnostics, and drops the session it ended', async () => {
    const refusal = new ApiError('The start was refused.', 400, undefined, {
      status: 400,
      detail: 'The start was refused.',
      diagnostics: [{ ruleId: 'start-argument-missing', message: 'Parameter label is required.', nodeId: null, portName: null, canvasPath: [], blockSource: null }],
    })
    debugSessionCalls.startExecution.mockRejectedValue(refusal)
    const deleteSession = vi.spyOn(api.workflowDebug, 'deleteSession').mockResolvedValue(undefined)
    renderDebugEditor(declared)
    const user = setupUser()

    await user.click(await startButton())
    await user.click(await screen.findByTestId('debug-start-confirm'))

    await waitFor(() => expect(deleteSession).toHaveBeenCalledWith(DEBUG_SESSION_ID))
    await waitFor(() => expect(debugPanelProps.at(-1)?.startRefusal).toMatchObject({
      detail: 'The start was refused.',
      diagnostics: [{ ruleId: 'start-argument-missing' }],
    }))
  })

  it('leaves the session of a start that failed some other way, which may be running', async () => {
    debugSessionCalls.startExecution.mockRejectedValue(new Error('Network Error'))
    const deleteSession = vi.spyOn(api.workflowDebug, 'deleteSession').mockResolvedValue(undefined)
    renderDebugEditor('[]')
    const user = setupUser()

    await user.click(await startButton())

    await waitFor(() => expect(debugPanelProps.at(-1)?.startRefusal).toMatchObject({ detail: 'Network Error' }))
    expect(deleteSession).not.toHaveBeenCalled()
  })
})

describe('stopping the debugger', () => {
  beforeEach(() => {
    debugPanelProps.length = 0
    debugSessionCalls.createSession.mockResolvedValue({ id: DEBUG_SESSION_ID })
    debugSessionCalls.startExecution.mockResolvedValue(undefined)
    debugSessionCalls.deleteSession.mockReset()
  })

  afterEach(() => { debugSessionCalls.session = null })

  const startAndStop = async () => {
    const user = setupUser()
    renderDebugEditor('[]')
    await user.click(await startButton())
    await waitFor(() => expect(debugPanelProps.at(-1)?.open).toBe(true))
    await act(async () => { await (debugPanelProps.at(-1)!.onKill as () => Promise<void>)() })
  }

  it('closes the panel and deletes the session', async () => {
    debugSessionCalls.kill.mockResolvedValue('answered')

    await startAndStop()

    expect(debugSessionCalls.deleteSession).toHaveBeenCalledOnce()
    expect(debugPanelProps.at(-1)?.open).toBe(false)
  })

  it('keeps the panel open, which then says so, when the session is lost', async () => {
    debugSessionCalls.kill.mockResolvedValue('sessionLost')

    await startAndStop()

    expect(debugSessionCalls.deleteSession).not.toHaveBeenCalled()
    expect(debugPanelProps.at(-1)?.open).toBe(true)
  })
})

describe('breakpoints', () => {
  const block = (id: string) => ({ id, blockTypeId: 'delay', configuration: {}, position: { x: 0, y: 0 } })
  const twoBlocks = makeWorkflow({ definitionJson: JSON.stringify({ nodes: [block('first'), block('second')], edges: [] }) })
  const shownOnCanvas = () => screen.getByTestId('workflow-canvas-breakpoints').textContent
  const rightClick = async (id: string) =>
    fireEvent.contextMenu(await screen.findByRole('button', { name: `block ${id}` }))

  const renderEditor = () => renderWithDataRouter(
    <WorkflowEditor workflow={twoBlocks} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />,
  )

  beforeEach(() => {
    debugPanelProps.length = 0
    debugSessionCalls.session = null
    debugSessionCalls.createSession.mockResolvedValue({ id: DEBUG_SESSION_ID })
    debugSessionCalls.startExecution.mockResolvedValue(undefined)
    debugSessionCalls.setBreakpoints.mockResolvedValue(undefined)
  })

  afterEach(() => { debugSessionCalls.session = null })

  it('creates the session with a breakpoint set by right click before the start', async () => {
    renderEditor()
    const user = setupUser()

    await rightClick('second')
    expect(shownOnCanvas()).toBe('["second"]')
    expect(debugPanelProps.at(-1)?.breakpoints).toEqual(['second'])
    await user.click(await startButton())

    await waitFor(() => expect(debugSessionCalls.createSession).toHaveBeenCalledWith(['second']))
    expect(debugSessionCalls.setBreakpoints).not.toHaveBeenCalled()
  })

  it('starts with no breakpoint when a second right click took it away', async () => {
    renderEditor()
    const user = setupUser()

    await rightClick('first')
    await rightClick('first')
    await user.click(await startButton())

    await waitFor(() => expect(debugSessionCalls.createSession).toHaveBeenCalledWith([]))
  })

  it('leaves out the breakpoint of a block that was deleted', async () => {
    renderEditor()
    const user = setupUser()

    await rightClick('first')
    await rightClick('second')
    act(() => { useWorkflowEditorStore.getState().removeNode('first') })

    expect(shownOnCanvas()).toBe('["second"]')
    await user.click(await startButton())
    await waitFor(() => expect(debugSessionCalls.createSession).toHaveBeenCalledWith(['second']))
  })

  it('sends nothing to a run that has ended', async () => {
    debugSessionCalls.session = { status: 'Completed' }
    renderEditor()

    await rightClick('first')

    expect(shownOnCanvas()).toBe('["first"]')
    expect(debugSessionCalls.setBreakpoints).not.toHaveBeenCalled()
  })

  it.each(['Bound', 'Running', 'Paused'])('sends the full new list while the run is %s', async (status) => {
    debugSessionCalls.session = { status }
    renderEditor()

    await rightClick('first')
    await rightClick('second')

    expect(debugSessionCalls.setBreakpoints.mock.calls).toEqual([[['first']], [['first', 'second']]])
  })

  it('puts the old list back when the run refuses the new one', async () => {
    debugSessionCalls.session = { status: 'Running' }
    renderEditor()
    await rightClick('first')
    debugSessionCalls.setBreakpoints.mockRejectedValueOnce(new Error('refused'))

    await rightClick('second')

    await waitFor(() => expect(shownOnCanvas()).toBe('["first"]'))
  })
  it('says of a never published workflow that nothing runs it, not that a published version does', async () => {
    server.use(http.get(`/api/workflows/${WORKFLOW_ID}/versions/1`, () => HttpResponse.json({}, { status: 404 })))
    renderWithDataRouter(
      <WorkflowEditor
        workflow={makeWorkflow({ currentVersionNumber: null, draftVersionId: DRAFT_VERSION_ID, draftVersionNumber: 1 })}
        blockTypes={blockTypes}
        onSave={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    const banner = await screen.findByTestId('workflow-unpublished-banner')
    expect(banner).toHaveTextContent('has no published version, so nothing runs it yet')
    expect(banner).not.toHaveTextContent('run the published version')
  })
})

describe('compile problems before a save', () => {
  beforeEach(() => stubValidation({ structure: [] }))
  afterEach(() => { resetStore() })

  const gateBlockTypes: WorkflowBlockTypeResponse[] = [
    {
      blockTypeId: 'IfElse',
      displayName: 'If / Else',
      description: '',
      category: 'Control',
      inputs: [],
      outputs: [],
      hasDynamicPorts: false,
      configurationSchema: [],
      subCanvasNames: [],
      subCanvasInputs: {},
      subCanvasOutputs: {},
    },
  ]
  const gateWorkflow = () => makeWorkflow({
    definitionJson: JSON.stringify({
      nodes: [{ id: 'gate', blockTypeId: 'IfElse', position: { x: 0, y: 0 }, configuration: { Condition: 'expr:${trigger.someField}' } }],
      edges: [],
    }),
  })
  const typeMismatch = {
    ruleId: 'expression-type-mismatch',
    message: 'the expression is a Json value, which is read only through a projection and is not a result',
    nodeId: 'gate',
    portName: 'Condition',
    canvasPath: [],
    blockSource: null,
  }
  const deviceFinding = { ...typeMismatch, ruleId: 'device-subtype-mismatch', message: 'the device is not a light', portName: 'DeviceId' }

  let compiled: object[] = []
  let analysisStatus = 200
  beforeEach(() => {
    compiled = []
    analysisStatus = 200
    server.use(
      http.post('/api/workflows/analysis', async ({ request }) => {
        const { revision } = (await request.json()) as { revision: number }
        if (analysisStatus !== 200) return HttpResponse.json({ title: 'down' }, { status: analysisStatus })
        return HttpResponse.json({ revision, registryGeneration: 1, diagnostics: compiled, nodes: [] })
      }),
    )
  })

  const renderGate = (onSave: ComponentProps<typeof WorkflowEditor>['onSave'] = vi.fn()) =>
    renderWithDataRouter(<WorkflowEditor workflow={gateWorkflow()} blockTypes={gateBlockTypes} onSave={onSave} onClose={vi.fn()} />)
  const editGate = (condition: string) => act(() => { useWorkflowEditorStore.getState().updateNodeConfig('gate', { Condition: condition }) })
  const openPanel = async () => {
    await openFindings()
    return screen.getByTestId('workflow-findings')
  }

  it('counts the problems of the unsaved draft in a closed panel and lists them, each on its block, once opened', async () => {
    compiled = [typeMismatch]
    renderGate()

    const panel = await screen.findByTestId('workflow-findings')
    expect(within(panel).getByRole('status')).toHaveTextContent('1 problem to fix')
    expect(within(panel).queryByText(typeMismatch.message)).not.toBeInTheDocument()

    await userEvent.click(within(panel).getByRole('button', { name: /problem/ }))
    expect(panel).toHaveTextContent('If / Else')
    expect(panel).toHaveTextContent(typeMismatch.message)
    expect(panel).toHaveTextContent('expression-type-mismatch')
  })

  it('selects the block of a row on a click, and on Enter or Space from the keyboard', async () => {
    compiled = [typeMismatch]
    renderGate()
    const panel = await openPanel()
    const row = within(panel).getByRole('button', { name: new RegExp(typeMismatch.message) })

    await userEvent.click(row)
    expect(useWorkflowEditorStore.getState().selectedNodeId).toBe('gate')

    for (const key of ['{Enter}', ' ']) {
      act(() => { useWorkflowEditorStore.getState().setSelectedNode(null) })
      row.focus()
      await userEvent.keyboard(key)
      expect(useWorkflowEditorStore.getState().selectedNodeId).toBe('gate')
    }
  })

  describe('the port a row names', () => {
    const setPropertyType: WorkflowBlockTypeResponse = {
      ...gateBlockTypes[0],
      blockTypeId: 'SetProperty',
      displayName: 'Set Property',
      inputs: [
        { name: 'Target', displayName: 'Property to set', type: 'PropertyRef', isRequired: true },
        { name: 'Value', displayName: 'Value to write', type: '$T', isRequired: true },
      ],
      outputs: [{ name: 'Written', displayName: 'Written value', type: '$T', isRequired: false }],
      typeParameters: [{ name: 'T' }],
    }
    const renderSetProperty = (diagnostic: object) => {
      compiled = [{ ...typeMismatch, message: 'the server says no', ...diagnostic }]
      renderWithDataRouter(
        <WorkflowEditor
          workflow={makeWorkflow({
            definitionJson: JSON.stringify({
              nodes: [
                { id: 'gate', blockTypeId: 'IfElse', position: { x: 0, y: 0 }, configuration: {} },
                { id: 'set', blockTypeId: 'SetProperty', position: { x: 200, y: 0 }, configuration: {} },
              ],
              edges: [],
            }),
            inputParametersJson: JSON.stringify([{ name: 'level', displayName: 'Level', type: 'Number', isRequired: true }]),
            outputParametersJson: JSON.stringify([{ name: 'result', displayName: 'Result', type: 'Bool', isRequired: false }]),
          })}
          blockTypes={[...gateBlockTypes, setPropertyType]}
          onSave={vi.fn()}
          onClose={vi.fn()}
        />,
      )
    }
    const problemRow = async () => within(await openPanel()).getByRole('button', { name: /the server says no/ })

    it('names the block and the input of a literal the server cannot read, and selects that block on a click', async () => {
      renderSetProperty({ ruleId: 'literal-port-value-invalid', nodeId: 'set', portName: 'Value' })
      const row = await problemRow()

      expect(row).toHaveTextContent("Set Property, input 'Value to write'")
      await userEvent.click(row)
      expect(useWorkflowEditorStore.getState().selectedNodeId).toBe('set')
    })

    it('names an output of the block as an output', async () => {
      renderSetProperty({ ruleId: 'port-type-unresolved', nodeId: 'set', portName: 'Written' })

      const row = await problemRow()
      expect(row).toHaveTextContent("Set Property, output 'Written value'")
      expect(row).not.toHaveTextContent('input')
    })

    it('asks for the property instead of naming a type parameter', async () => {
      renderSetProperty({ ruleId: 'type-parameter-unbound', nodeId: 'set', portName: 'Value' })

      const panel = await openPanel()
      expect(panel).toHaveTextContent('Choose a property in this block first')
      expect(panel).not.toHaveTextContent('the server says no')
    })

    it('names a port the block lacks neutrally, even when an input of the block has that name', async () => {
      renderSetProperty({ ruleId: 'wire-port-unknown', nodeId: 'set', portName: 'Value' })

      const row = await problemRow()
      expect(row).toHaveTextContent("Set Property, port 'Value'")
      expect(row).not.toHaveTextContent('input')
    })

    it('names a workflow parameter of a diagnostic without a block by the parameter list it is in', async () => {
      renderSetProperty({ ruleId: 'port-type-malformed', nodeId: null, portName: 'result' })

      const row = await problemRow()
      expect(row).toHaveTextContent("Workflow output 'result'")
      expect(row).not.toHaveTextContent('input')
    })
  })

  it('lists every problem as list items, and no row is an alert', async () => {
    compiled = Array.from({ length: 8 }, (_, i) => ({ ...typeMismatch, ruleId: `rule-${i}`, message: `problem number ${i}` }))
    renderGate()
    const panel = await openPanel()

    expect(within(panel).getAllByRole('listitem')).toHaveLength(8)
    expect(within(panel).getByRole('status')).toHaveTextContent('8 problems to fix')
    expect(within(panel).queryByRole('alert')).not.toBeInTheDocument()
  })

  it('lists a problem the client-side check already reports for the same block, port and rule in that check only', async () => {
    stubValidation({ structure: [], errors: [{ nodeId: 'gate', code: 'x', ruleId: 'expression-type-mismatch', portName: 'Condition', message: 'client words' }] })
    compiled = [typeMismatch]
    renderGate()

    await waitFor(() => expect(useWorkflowEditorStore.getState().analysis).not.toBeNull())
    const panel = await openPanel()
    expect(within(panel).getByRole('status')).toHaveTextContent('1 problem to fix')
    expect(within(panel).getAllByRole('listitem')).toHaveLength(1)
    expect(panel).toHaveTextContent('client words')
  })

  it('lists a problem of the last save once when the live check finds it too', async () => {
    compiled = [typeMismatch]
    renderGate(vi.fn().mockResolvedValue(answer('DraftDoesNotCompile', [typeMismatch, deviceFinding])))
    await awaitLiveAnswer()

    await userEvent.click(screen.getByTestId('workflow-editor-save-draft-button'))

    await screen.findByTestId('workflow-save-outcome')
    expect(screen.getAllByText(typeMismatch.message)).toHaveLength(1)
  })

  it('still lists the server\'s problem on another port of a block and rule the client check reports', async () => {
    stubValidation({ structure: [], errors: [{ nodeId: 'gate', code: 'x', ruleId: 'expression-type-mismatch', portName: 'Condition', message: 'client words' }] })
    compiled = [{ ...typeMismatch, portName: 'Other', message: 'the other port' }]
    renderGate()

    const panel = await openPanel()
    await waitFor(() => expect(panel).toHaveTextContent('the other port'))
    expect(panel).toHaveTextContent('client words')
  })

  it('shows a fixed problem nowhere: not live, and not as the saved draft\'s', async () => {
    compiled = [typeMismatch]
    const onSave = vi.fn().mockResolvedValue(answer('DraftDoesNotCompile', [typeMismatch]))
    renderGate(onSave)
    await openPanel()

    await userEvent.click(screen.getByTestId('workflow-editor-save-draft-button'))
    await screen.findByTestId('workflow-save-outcome')
    expect(screen.getAllByText(typeMismatch.message)).toHaveLength(1)

    compiled = []
    editGate('true')

    await waitFor(() => expect(screen.queryByTestId('workflow-findings')).not.toBeInTheDocument())
    expect(screen.queryByText(typeMismatch.message)).not.toBeInTheDocument()
  })

  it('keeps a validator finding of a save over a draft that compiled until the next save', async () => {
    const onSave = vi.fn()
      .mockResolvedValueOnce(answer('DraftDoesNotCompile', [deviceFinding]))
      .mockResolvedValueOnce(answer('DraftCompiles'))
    renderGate(onSave)
    await waitFor(() => {
      const state = useWorkflowEditorStore.getState()
      expect(state.analysis?.revision).toBe(state.revision)
    })

    await userEvent.click(screen.getByTestId('workflow-editor-save-draft-button'))
    const findings = await screen.findByTestId('workflow-compile-markers')
    expect(findings).toHaveTextContent(deviceFinding.message)

    editGate('true')
    await waitFor(() => {
      const state = useWorkflowEditorStore.getState()
      expect(state.analysis?.revision).toBe(state.revision)
    })
    expect(screen.getByTestId('workflow-compile-markers')).toHaveTextContent(deviceFinding.message)

    await userEvent.click(screen.getByTestId('workflow-editor-save-draft-button'))
    await waitFor(() => expect(screen.queryByTestId('workflow-findings')).not.toBeInTheDocument())
  })

  it('keeps the last list, marked as checking, while an edit awaits its answer', async () => {
    compiled = [typeMismatch]
    renderGate()
    const panel = await openPanel()

    let release: () => void = () => {}
    const gate = new Promise<void>((resolve) => { release = resolve })
    server.use(http.post('/api/workflows/analysis', async ({ request }) => {
      const { revision } = (await request.json()) as { revision: number }
      await gate
      return HttpResponse.json({ revision, registryGeneration: 1, diagnostics: [], nodes: [] })
    }))
    editGate('true')

    await waitFor(() => expect(panel).toHaveAttribute('data-checking', 'true'))
    expect(panel).toHaveTextContent(typeMismatch.message)
    expect(within(panel).getByRole('status')).toHaveTextContent('checking')

    release()
    await waitFor(() => expect(screen.queryByTestId('workflow-findings')).not.toBeInTheDocument())
  })

  it('says the server could not check the draft and drops the dimmed list and the checking heading', async () => {
    compiled = [typeMismatch]
    renderGate()
    const panel = await openPanel()

    analysisStatus = 503
    editGate('true')

    await waitFor(() => expect(screen.getByTestId('workflow-compile-check-failure')).toBeInTheDocument())
    expect(panel).toHaveAttribute('data-checking', 'false')
    expect(panel).not.toHaveTextContent(typeMismatch.message)
    expect(within(panel).getByRole('status')).toHaveTextContent('could not check')
  })

  it('says in the heading that the check failed while a save\'s set is still listed', async () => {
    const onSave = vi.fn().mockResolvedValue(answer('DraftDoesNotCompile', [deviceFinding]))
    renderGate(onSave)
    await awaitLiveAnswer()
    await userEvent.click(screen.getByTestId('workflow-editor-save-draft-button'))
    const panel = await screen.findByTestId('workflow-findings')
    expect(within(panel).getByRole('status')).toHaveTextContent('1 problem to fix')

    analysisStatus = 503
    editGate('true')

    await waitFor(() => expect(within(panel).getByRole('status')).toHaveTextContent('(check failed)'))
  })

  it('a repeat of a refused save does not bring back a problem the canvas has fixed since', async () => {
    compiled = [typeMismatch]
    const detail = 'Whether the draft compiles could not be answered. Nothing was published; asking again may succeed.'
    const onSave = vi.fn()
      .mockRejectedValueOnce(new ApiError(detail, 503, undefined, { status: 503, detail }, 60))
      .mockResolvedValueOnce(answer('DraftDoesNotCompile', [typeMismatch]))
    renderGate(onSave)
    await awaitLiveAnswer()
    await userEvent.click(screen.getByTestId('workflow-editor-save-draft-button'))
    expect(await screen.findByTestId('workflow-save-refusal')).toHaveAttribute('data-refusal', 'compileUnanswered')

    compiled = []
    editGate('true')
    await waitFor(() => expect(screen.queryByTestId('workflow-findings')).not.toBeInTheDocument())
    await userEvent.click(screen.getByTestId('workflow-save-retry'))

    await screen.findByTestId('workflow-save-outcome')
    expect(onSave).toHaveBeenCalledTimes(2)
    expect(screen.queryByText(typeMismatch.message)).not.toBeInTheDocument()
  })

  describe('a Publish from the version history, which acts on the stored draft', () => {
    const refusePublish = (...diagnostics: object[]) => {
      const detail = `The workflow does not compile: ${diagnostics.length} problem(s).`
      vi.spyOn(api.workflows, 'publish').mockRejectedValue(new ApiError(detail, 400, undefined, {
        title: 'Bad Request', status: 400, detail, diagnostics,
      }))
    }

    it('opens the panel on a refusal and lists the set it carries', async () => {
      refusePublish(typeMismatch)
      renderGate()
      await awaitLiveAnswer()

      await userEvent.click(await screen.findByTestId('drawer-publish'))

      expect(await screen.findByTestId('workflow-compile-markers')).toHaveTextContent(typeMismatch.message)
    })

    it('lists that set beside the live answer when the canvas has unsaved edits', async () => {
      compiled = [deviceFinding]
      refusePublish(typeMismatch)
      renderGate()
      await awaitLiveAnswer()
      editGate('true')
      await awaitLiveAnswer()
      expect(useWorkflowEditorStore.getState().isDirty).toBe(true)

      await userEvent.click(await screen.findByTestId('drawer-publish'))

      expect(await screen.findByTestId('workflow-compile-markers')).toHaveTextContent(typeMismatch.message)
      expect(screen.getByTestId('workflow-live-problems')).toHaveTextContent(deviceFinding.message)
    })

    it('lets the live answer supersede that set when the canvas is the stored draft', async () => {
      compiled = [deviceFinding]
      refusePublish(typeMismatch)
      renderGate()
      await awaitLiveAnswer()

      await userEvent.click(await screen.findByTestId('drawer-publish'))

      await screen.findByTestId('workflow-save-refusal')
      expect(screen.queryByTestId('workflow-compile-markers')).not.toBeInTheDocument()
    })
  })
})

describe('a workflow that holds a C# script block while the deployment turned scripting off', () => {
  const scriptNode = { id: 'script-1', blockTypeId: 'CSharpScript', position: { x: 0, y: 0 }, configuration: { Code: 'return;' } }
  const scriptWorkflow = () => makeWorkflow({ definitionJson: JSON.stringify({ nodes: [scriptNode], edges: [] }) })
  const PUBLISHED_VERSION_ID = 'cv-0001-0000-0000-000000000000'

  function signIn(cSharpScripting: boolean) {
    useAuthStore.getState().setAuthenticated(buildUser(['automations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], cSharpScripting }))
  }

  function renderEditor(workflow: WorkflowResponse) {
    renderWithDataRouter(<WorkflowEditor workflow={workflow} blockTypes={blockTypes} onSave={vi.fn()} onClose={vi.fn()} />)
  }

  it('opens a published holder with a banner that names the setting and says it cannot run or be saved', async () => {
    signIn(false)
    renderEditor(makeWorkflow({ ...scriptWorkflow(), currentVersionId: PUBLISHED_VERSION_ID }))

    const banner = await screen.findByTestId('workflow-scripting-switched-off-banner')
    expect(banner).toHaveTextContent('Managed:Capabilities:CSharpScripting')
    expect(banner).toHaveTextContent(/published version cannot run, and a version that holds the block cannot be saved or published/)
  })

  it('says only that the published version cannot run once the canvas no longer holds the block', async () => {
    signIn(false)
    renderEditor(makeWorkflow({ ...scriptWorkflow(), currentVersionId: PUBLISHED_VERSION_ID }))
    await screen.findByTestId('workflow-scripting-switched-off-banner')

    act(() => {
      useWorkflowEditorStore.setState({ nodes: [] })
    })

    const banner = screen.getByTestId('workflow-scripting-switched-off-banner')
    expect(banner).toHaveTextContent(/published version of this workflow contains a C# script block.*cannot run until a version without the block is published/)
    expect(banner).not.toHaveTextContent('cannot be saved')
  })

  it('gives the canvas the scripting-off wording for the stored script block', async () => {
    signIn(false)
    renderEditor(scriptWorkflow())

    expect(await screen.findByTestId('workflow-canvas-described-script-1')).toHaveTextContent('C# script (scripting off)')
  })

  it('says only that a never-published workflow cannot be saved or published', async () => {
    signIn(false)
    renderEditor(scriptWorkflow())

    const banner = await screen.findByTestId('workflow-scripting-switched-off-banner')
    expect(banner).toHaveTextContent(/cannot be saved or published while it holds the block/)
    expect(banner).not.toHaveTextContent('cannot run')
  })

  it('finds a script block inside a sub-canvas and drops the banner once no block is left', async () => {
    signIn(false)
    renderEditor(makeWorkflow())
    await screen.findByTestId('workflow-canvas')
    expect(screen.queryByTestId('workflow-scripting-switched-off-banner')).not.toBeInTheDocument()

    act(() => {
      useWorkflowEditorStore.setState({
        nodes: [{ id: 'try-1', blockTypeId: 'TryCatch', position: { x: 0, y: 0 }, configuration: {}, subCanvases: { Try: { nodes: [{ ...scriptNode, blockTypeId: 'csharpscript' }], edges: [] } } }],
      })
    })
    expect(screen.getByTestId('workflow-scripting-switched-off-banner')).toBeInTheDocument()

    act(() => {
      useWorkflowEditorStore.setState({ nodes: [] })
    })
    expect(screen.queryByTestId('workflow-scripting-switched-off-banner')).not.toBeInTheDocument()
  })

  it('shows no banner while the deployment leaves scripting on', async () => {
    signIn(true)
    renderEditor(scriptWorkflow())

    await waitFor(() => expect(useWorkflowEditorStore.getState().nodes.some((n) => n.id === 'script-1')).toBe(true))
    expect(screen.queryByTestId('workflow-scripting-switched-off-banner')).not.toBeInTheDocument()
  })
})

function draftVersion(id: string, versionNumber: number, nodeId: string) {
  return {
    id,
    workflowId: WORKFLOW_ID,
    versionNumber,
    definitionJson: JSON.stringify({ nodes: [{ id: nodeId, blockTypeId: 'Log', position: { x: 0, y: 0 }, configuration: {} }], edges: [] }),
    inputParametersJson: '[]',
    outputParametersJson: '[]',
    createdByUserId: '11111111-0000-0000-0000-000000000001',
    createdAtUtc: '2026-05-30T10:00:00Z',
    changeMessage: null,
    isPublished: false,
    publishedAtUtc: null,
  }
}

describe('a workflow whose draft is still being read', () => {
  beforeEach(() => stubValidation({ structure: [] }))
  afterEach(() => {
    resetStore()
  })

  const savingControls = () => [
    screen.getByTestId('workflow-editor-save-button'),
    screen.getByTestId('workflow-editor-save-draft-button'),
    screen.getByTestId('workflow-unpublished-banner-publish'),
  ]
  const previousWorkflowsGraph = () => act(() => useWorkflowEditorStore.setState({
    nodes: [{ id: 'previous-workflow-node', blockTypeId: 'Log', position: { x: 0, y: 0 }, configuration: {} }],
    selectedEdgeId: 'previous-workflow-edge',
  }))

  it('offers no save until the draft is on the canvas, so the previous workflow graph is never saved into this one', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    const onSave = vi.fn().mockResolvedValue(answer('DraftCompiles'))
    let resolveDraft: (version: ReturnType<typeof draftVersion>) => void = () => {}
    vi.spyOn(api.workflows, 'getVersion').mockReturnValue(new Promise((resolve) => { resolveDraft = resolve }))
    previousWorkflowsGraph()

    renderWithDataRouter(<WorkflowEditor
      workflow={makeWorkflow({ draftVersionId: DRAFT_VERSION_ID, draftVersionNumber: 7 })}
      blockTypes={blockTypes}
      onSave={onSave}
      onClose={vi.fn()}
    />)

    expect(await screen.findByTestId('workflow-draft-reading')).toBeInTheDocument()
    for (const shown of ['workflow-canvas', 'sub-canvas-breadcrumb', 'mapping-dialog']) {
      expect(screen.queryByTestId(shown)).not.toBeInTheDocument()
    }
    for (const control of savingControls()) expect(control).toBeDisabled()
    await user.click(screen.getByTestId('workflow-editor-save-draft-button'))
    expect(onSave).not.toHaveBeenCalled()

    await act(async () => resolveDraft(draftVersion(DRAFT_VERSION_ID, 7, 'draft-node')))

    expect(await screen.findByTestId('workflow-canvas')).toBeInTheDocument()
    for (const control of savingControls()) expect(control).toBeEnabled()
    await user.click(screen.getByTestId('workflow-editor-save-draft-button'))
    const savedDefinition = JSON.parse(onSave.mock.calls[0][0].definition) as { nodes: Array<{ id: string }> }
    expect(savedDefinition.nodes.map((n) => n.id)).toContain('draft-node')
    expect(savedDefinition.nodes.map((n) => n.id)).not.toContain('previous-workflow-node')
  })

  it('says a failed draft read failed, keeps saving off, and reads the draft again on Retry', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    let resolveRetry: (version: ReturnType<typeof draftVersion>) => void = () => {}
    const getVersion = vi.spyOn(api.workflows, 'getVersion')
      .mockRejectedValueOnce(new ApiError('Service unavailable', 503))
      .mockReturnValue(new Promise((resolve) => { resolveRetry = resolve }))
    previousWorkflowsGraph()

    renderWithDataRouter(<WorkflowEditor
      workflow={makeWorkflow({ draftVersionId: DRAFT_VERSION_ID, draftVersionNumber: 8 })}
      blockTypes={blockTypes}
      onSave={vi.fn()}
      onClose={vi.fn()}
    />)

    expect(await screen.findByTestId('workflow-draft-read-failed')).toBeInTheDocument()
    for (const control of savingControls()) expect(control).toBeDisabled()

    await user.click(screen.getByTestId('workflow-draft-read-retry'))

    expect(await screen.findByTestId('workflow-draft-reading')).toBeInTheDocument()
    expect(screen.queryByTestId('workflow-draft-read-failed')).not.toBeInTheDocument()
    for (const control of savingControls()) expect(control).toBeDisabled()
    await act(async () => resolveRetry(draftVersion(DRAFT_VERSION_ID, 8, 'draft-after-retry')))

    expect(await screen.findByTestId('workflow-canvas')).toBeInTheDocument()
    expect(getVersion).toHaveBeenCalledTimes(2)
    expect(useWorkflowEditorStore.getState().nodes.map((n) => n.id)).toContain('draft-after-retry')
    for (const control of savingControls()) expect(control).toBeEnabled()
  })
})

describe('edits to the workflow settings count as unsaved', () => {
  beforeEach(() => {
    parameterDialogProps.length = 0
    stubValidation({ structure: [] })
  })
  afterEach(() => {
    resetStore()
  })

  const rename = (name: string) => act(() => parameterDialogProps.at(-1)!.setName(name))

  it('asks before closing over a renamed workflow, though the canvas is untouched', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={vi.fn()} onClose={onClose} />)
    await screen.findByTestId('workflow-canvas')

    rename('Renamed')
    await user.click(screen.getByTestId('workflow-editor-close-button'))

    expect(onClose).not.toHaveBeenCalled()
    expect(await screen.findByTestId('close-unsaved-changes-dialog')).toBeVisible()
  })

  it('closes without asking once the setting is changed back', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    renderWithDataRouter(<WorkflowEditor workflow={makeWorkflow()} blockTypes={blockTypes} onSave={vi.fn()} onClose={onClose} />)
    await screen.findByTestId('workflow-canvas')

    act(() => parameterDialogProps.at(-1)!.setExecutionTimeoutSeconds(90))
    act(() => parameterDialogProps.at(-1)!.setExecutionTimeoutSeconds(null))
    await user.click(screen.getByTestId('workflow-editor-close-button'))

    expect(onClose).toHaveBeenCalledOnce()
  })

  it('keeps a rename over a refetch, and drops the question once the save settles', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    const onSave = vi.fn().mockResolvedValue(answer('DraftCompiles'))
    function Host() {
      const [workflow, setWorkflow] = useState(makeWorkflow())
      return (
        <>
          <button data-testid="refetch" onClick={() => setWorkflow(makeWorkflow({ executionTimeoutSeconds: 30 }))} />
          <WorkflowEditor workflow={workflow} blockTypes={blockTypes} onSave={onSave} onClose={onClose} />
        </>
      )
    }
    renderWithDataRouter(<Host />)
    await screen.findByTestId('workflow-canvas')

    rename('Renamed')
    await user.click(screen.getByTestId('refetch'))
    expect(parameterDialogProps.at(-1)).toMatchObject({ name: 'Renamed', executionTimeoutSeconds: null })

    await user.click(screen.getByTestId('workflow-editor-save-draft-button'))
    await waitFor(() => expect(onSave).toHaveBeenCalledOnce())
    expect(onSave.mock.calls[0][0].name).toBe('Renamed')
    await screen.findByTestId('workflow-save-outcome')
    await user.click(screen.getByTestId('workflow-editor-close-button'))

    expect(onClose).toHaveBeenCalledOnce()
  })
})

describe('an editor opened from a link closes through the route blocker', () => {
  beforeEach(() => {
    parameterDialogProps.length = 0
    stubValidation({ structure: [] })
  })
  afterEach(() => {
    resetStore()
  })

  function OpenedFromALink({ onSave }: { onSave: ComponentProps<typeof WorkflowEditor>['onSave'] }) {
    const [searchParams, setSearchParams] = useSearchParams()
    if (!searchParams.has('edit')) return <div data-testid="editor-closed" />
    return (
      <WorkflowEditor
        workflow={makeWorkflow()}
        blockTypes={blockTypes}
        onSave={onSave}
        onClose={() => setSearchParams({}, { replace: true })}
      />
    )
  }

  const edits = [
    ['the canvas', () => act(() => useWorkflowEditorStore.setState({ isDirty: true }))],
    ['a setting', () => act(() => parameterDialogProps.at(-1)!.setName('Renamed'))],
  ] as const

  it.each(edits)('after an edit to %s, a published save stays in the editor and Close then leaves without asking', async (_, edit) => {
    const user = setupUser()
    renderWithDataRouter(<OpenedFromALink onSave={vi.fn().mockResolvedValue(answer('Published'))} />, { path: `/?edit=${WORKFLOW_ID}` })
    await screen.findByTestId('workflow-canvas')
    edit()

    await user.click(screen.getByTestId('workflow-editor-save-button'))
    await screen.findByTestId('workflow-save-outcome')
    expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument()
    await user.click(screen.getByTestId('workflow-editor-close-button'))

    expect(await screen.findByTestId('editor-closed')).toBeInTheDocument()
    expect(screen.queryByTestId('close-unsaved-changes-dialog')).not.toBeInTheDocument()
    expect(screen.queryByTestId('unsaved-changes-dialog')).not.toBeInTheDocument()
  })

  it.each(edits)('after an edit to %s, Leave anyway leaves without asking a second time', async (_, edit) => {
    const user = setupUser()
    renderWithDataRouter(<OpenedFromALink onSave={vi.fn()} />, { path: `/?edit=${WORKFLOW_ID}` })
    await screen.findByTestId('workflow-canvas')
    edit()

    await user.click(screen.getByTestId('workflow-editor-close-button'))
    await user.click(await screen.findByTestId('close-unsaved-changes-confirm'))

    expect(await screen.findByTestId('editor-closed')).toBeInTheDocument()
    expect(screen.queryByTestId('unsaved-changes-dialog')).not.toBeInTheDocument()
  })
})
