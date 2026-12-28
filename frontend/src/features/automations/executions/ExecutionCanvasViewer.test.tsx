import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render } from '../../../test/render'
import { screen, waitFor } from '@testing-library/react'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { ExecutionCanvasViewer } from './ExecutionCanvasViewer'
import { useExecutionStream } from './useExecutionStream'
import type { WorkflowExecutionDetailResponse, WorkflowResponse } from '../../../contracts/automationContracts'
import { apiClient } from '../../../lib/api'
import { setupUser } from '../../../test/userEvent'

vi.mock('./useExecutionStream', () => ({
  useExecutionStream: vi.fn().mockReturnValue({ highlights: [] })
}))

const mockExecution: WorkflowExecutionDetailResponse = {
  id: 'exec-1',
  workflowId: 'wf-1',
  automationId: null,
  triggerId: null,
  status: 'Running',
  startedAtUtc: new Date().toISOString(),
  completedAtUtc: null,
  errorMessage: null,
  durationMs: null,
  entries: [],
  steps: [],
  failureReason: null,
}

describe('ExecutionCanvasViewer', () => {
  beforeEach(() => {
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue({ id: 'wf-1', definitionJson: '{"nodes":[],"edges":[]}' } as never)
    vi.spyOn(apiClient.workflows, 'getExecutionReplay').mockResolvedValue([] as never)
    vi.spyOn(apiClient.workflowBlocks, 'list').mockResolvedValue([] as never)
  })

  it('draws the workflow parameters and has the server bind the types against them', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['automations.manage']))
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue({
      id: 'wf-1',
      definitionJson: '{"nodes":[],"edges":[]}',
      inputParametersJson: JSON.stringify([{ name: 'Room', displayName: 'Room', type: 'String', isRequired: true }]),
      outputParametersJson: '[]',
    } as never)
    const analysed = vi.spyOn(apiClient.workflows, 'analyzeDraft')

    render(<ExecutionCanvasViewer execution={mockExecution} />)

    expect(await screen.findByTestId(`workflow-port-label-${WORKFLOW_INPUT_NODE_ID}-output-Room`)).toBeInTheDocument()
    await waitFor(() => expect(analysed).toHaveBeenCalled())
    expect(analysed.mock.lastCall?.[0]).toMatchObject({ workflowId: null })
    expect(analysed.mock.lastCall?.[0].inputParametersJson).toContain('Room')
  })

  it('renders live tracking switch for running execution', async () => {
    render(<ExecutionCanvasViewer execution={mockExecution} />)

    const switchControl = await screen.findByRole('switch', { name: /Live tracking/i })
    expect(switchControl).toBeInTheDocument()
    expect(switchControl).toBeChecked()
  })

  it('renders replay controls when not live', async () => {
    const finishedExecution: WorkflowExecutionDetailResponse = { ...mockExecution, status: 'Succeeded' }

    vi.spyOn(apiClient.workflows, 'getExecutionReplay').mockResolvedValueOnce([
      { id: 'step1', sortOrder: 0, nodeId: 'n1', nodeType: 'BlockA', status: 'Succeeded', inputsJson: '{"a":1}', outputsJson: null, durationMs: 10, errorMessage: null, errorStackTrace: null, executionId: 'exec-1', startedAt: new Date().toISOString(), endedAt: new Date().toISOString() },
      { id: 'step2', sortOrder: 1, nodeId: 'n2', nodeType: 'BlockB', status: 'Succeeded', inputsJson: null, outputsJson: null, durationMs: 5, errorMessage: null, errorStackTrace: null, executionId: 'exec-1', startedAt: new Date().toISOString(), endedAt: new Date().toISOString() }
    ] as never)

    render(<ExecutionCanvasViewer execution={finishedExecution} />)

    const playButton = await screen.findByRole('button', { name: /Play/i })
    expect(playButton).toBeInTheDocument()

    const slider = screen.getByRole('slider')
    expect(slider).toBeInTheDocument()
  })

  it('replays only the blocks of the workflow on the canvas', async () => {
    const replayed = { status: 'Succeeded', inputsJson: null, outputsJson: null }
    vi.spyOn(apiClient.workflows, 'getExecutionReplay').mockResolvedValueOnce([
      { ...replayed, id: 'step1', nodeId: 'n1', nodeType: 'CalledBlock', callStackJson: '[{"node":"c","workflowId":"wf-2","versionId":"v"}]' },
      { ...replayed, id: 'step2', nodeId: 'n1', nodeType: 'RootBlock', callStackJson: null },
    ] as never)
    const user = setupUser()

    render(<ExecutionCanvasViewer execution={{ ...mockExecution, status: 'Succeeded' }} />)

    expect(await screen.findByText('Step: 0 / 1')).toBeInTheDocument()
    await user.click(screen.getByTestId('SkipNextIcon').closest('button')!)

    expect(screen.getByText('Step: 1 / 1 (RootBlock)')).toBeInTheDocument()
  })

  it('names the replayed block and keeps its type', async () => {
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue({
      id: 'wf-1',
      definitionJson: JSON.stringify({
        nodes: [{ id: 'n1', blockTypeId: 'RootBlock', displayName: 'Porch lamp', position: { x: 0, y: 0 }, configuration: {} }],
        edges: [],
      }),
    } as never)
    vi.spyOn(apiClient.workflows, 'getExecutionReplay').mockResolvedValueOnce([
      { id: 'step1', nodeId: 'n1', nodeType: 'RootBlock', status: 'Succeeded', inputsJson: null, outputsJson: null },
    ] as never)
    const user = setupUser()

    render(<ExecutionCanvasViewer execution={{ ...mockExecution, status: 'Succeeded' }} />)

    expect(await screen.findByText('Step: 0 / 1')).toBeInTheDocument()
    await user.click(screen.getByTestId('SkipNextIcon').closest('button')!)

    expect(screen.getByText('Step: 1 / 1 (Porch lamp · RootBlock)')).toBeInTheDocument()
  })

  it('follows the live events of the opened execution', async () => {
    render(<ExecutionCanvasViewer execution={mockExecution} />)

    await screen.findByRole('switch', { name: /Live tracking/i })

    expect(useExecutionStream).toHaveBeenLastCalledWith('wf-1', 'exec-1', true)
  })

  it('says why the canvas is empty when the workflow cannot be drawn', async () => {
    const undrawable: WorkflowResponse = {
      id: 'wf-1', name: 'W', description: null, hostMetadata: null,
      definitionJson: JSON.stringify({ nodes: [{ id: 'n1', blockTypeId: 'Delay', configuration: {} }], edges: [] }),
      inputParametersJson: null, outputParametersJson: null, hasImportWarnings: false, revision: 3,
      importWarningsJson: null, createdByUserId: 'u-1', createdAtUtc: '2026-01-01T00:00:00Z', updatedAtUtc: '2026-01-01T00:00:00Z',
      mode: 'Single', maxConcurrentRuns: 1, maxQueuedRuns: 10, overflowBehavior: 'Drop',
    }
    vi.spyOn(apiClient.workflows, 'get').mockResolvedValue(undrawable)

    render(<ExecutionCanvasViewer execution={mockExecution} />)

    expect(await screen.findByTestId('loaded-document-fault')).toHaveTextContent(/cannot be read: a node with no 'position' \(rule L7/)
  })
})
