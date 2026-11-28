import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render } from '../../../test/render'
import { screen, waitFor } from '@testing-library/react'
import { ExecutionDetails } from './ExecutionDetails'
import type { WorkflowExecutionDetailResponse } from '../../../contracts/automationContracts'
import { apiClient } from '../../../lib/api'

vi.mock('./useExecutionStream', () => ({
  useExecutionStream: vi.fn().mockReturnValue({ highlights: [] })
}))

vi.mock('./ExecutionCanvasViewer', () => ({
  ExecutionCanvasViewer: () => <div data-testid="canvas-viewer" />
}))

const baseExecution: WorkflowExecutionDetailResponse = {
  id: 'exec-1',
  workflowId: 'wf-1',
  automationId: null,
  triggerId: null,
  status: 'Succeeded',
  startedAtUtc: new Date().toISOString(),
  completedAtUtc: new Date().toISOString(),
  errorMessage: null,
  durationMs: 42,
  entries: [],
  steps: [],
  outputsJson: null,
  failureReason: null,
}

describe('ExecutionDetails — run-level output panel', () => {
  beforeEach(() => {
    vi.spyOn(apiClient.automations, 'getExecution').mockResolvedValue(baseExecution as never)
  })

  it('renders "Workflow Output" section when outputsJson is non-empty', async () => {
    const executionWithOutputs = { ...baseExecution, outputsJson: '{"result":"hello"}' }
    vi.spyOn(apiClient.automations, 'getExecution').mockResolvedValueOnce(executionWithOutputs as never)

    render(<ExecutionDetails automationId="auto-1" executionId="exec-1" />)

    await waitFor(() => {
      expect(screen.getByText(/Workflow output/i)).toBeInTheDocument()
    })

    expect(screen.getByText(/result/)).toBeInTheDocument()
  })

  it('does NOT render "Workflow Output" section when outputsJson is null', async () => {
    const executionNoOutputs = { ...baseExecution, outputsJson: null }
    vi.spyOn(apiClient.automations, 'getExecution').mockResolvedValueOnce(executionNoOutputs as never)

    render(<ExecutionDetails automationId="auto-1" executionId="exec-1" />)

    await waitFor(() => {
      expect(screen.getByText(/42ms/)).toBeInTheDocument()
    })

    expect(screen.queryByText(/Workflow output/i)).not.toBeInTheDocument()
  })

  it('does NOT render "Workflow Output" section when outputsJson is undefined', async () => {
    const executionUndefined = { ...baseExecution }
    delete (executionUndefined as { outputsJson?: string | null }).outputsJson
    vi.spyOn(apiClient.automations, 'getExecution').mockResolvedValueOnce(executionUndefined as never)

    render(<ExecutionDetails automationId="auto-1" executionId="exec-1" />)

    await waitFor(() => {
      expect(screen.getByText(/42ms/)).toBeInTheDocument()
    })

    expect(screen.queryByText(/Workflow output/i)).not.toBeInTheDocument()
  })
})

describe('ExecutionDetails — a refused start', () => {
  it.each([
    ['did-not-compile', /does not compile, so no step ran/],
    ['compilation-unanswered', /could not be answered, so no step ran/],
  ] as const)('says why a run refused with %s ran nothing', async (failureReason, sentence) => {
    vi.spyOn(apiClient.automations, 'getExecution').mockResolvedValue({
      ...baseExecution, status: 'Failed', errorMessage: 'The workflow does not compile.', failureReason,
    })

    render(<ExecutionDetails automationId="auto-1" executionId="exec-1" />)

    expect(await screen.findByTestId('execution-failure-reason')).toHaveTextContent(sentence)
  })

  it('says nothing of a refusal for a run that failed at a node', async () => {
    vi.spyOn(apiClient.automations, 'getExecution').mockResolvedValue({
      ...baseExecution, status: 'Failed', errorMessage: 'Block threw.', failureReason: null,
    })

    render(<ExecutionDetails automationId="auto-1" executionId="exec-1" />)

    expect(await screen.findByText('Block threw.')).toBeInTheDocument()
    expect(screen.queryByTestId('execution-failure-reason')).not.toBeInTheDocument()
  })
})
