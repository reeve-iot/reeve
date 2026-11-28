import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render } from '../../../test/render'
import { screen } from '@testing-library/react'
import { ExecutionHistoryTable } from './ExecutionHistoryTable'
import type { PagedWorkflowExecutionsResponse, WorkflowExecutionResponse } from '../../../contracts/automationContracts'
import { apiClient } from '../../../lib/api'

const fixedDate = new Date('2026-01-01T00:00:00Z').toISOString()

function makeExecution(id: string, status: WorkflowExecutionResponse['status']): WorkflowExecutionResponse {
  return {
    id,
    workflowId: 'wf-1',
    automationId: 'auto-1',
    triggerId: null,
    status,
    startedAtUtc: fixedDate,
    completedAtUtc: fixedDate,
    errorMessage: null,
    durationMs: 100,
    failureReason: null,
  }
}

function makePaged(items: WorkflowExecutionResponse[]): PagedWorkflowExecutionsResponse {
  return { items, totalCount: items.length, skip: 0, take: 50 }
}

describe('ExecutionHistoryTable', () => {
  beforeEach(() => {
    vi.restoreAllMocks()
  })

  it('renders five distinct status badges with distinct DOM markers', async () => {
    const executions: WorkflowExecutionResponse[] = [
      makeExecution('exec-1', 'Succeeded'),
      makeExecution('exec-2', 'Failed'),
      makeExecution('exec-3', 'Cancelled'),
      makeExecution('exec-4', 'TimedOut'),
      makeExecution('exec-5', 'Running'),
    ]
    vi.spyOn(apiClient.automations, 'getExecutions').mockResolvedValue(makePaged(executions) as never)

    render(<ExecutionHistoryTable automationId="auto-1" onSelectExecution={() => {}} />)

    const rows = await screen.findAllByTestId('execution-row')
    expect(rows).toHaveLength(5)

    const statuses = rows.map(r => r.getAttribute('data-status'))
    expect(statuses).toEqual(['Succeeded', 'Failed', 'Cancelled', 'TimedOut', 'Running'])

    expect(await screen.findByText('Succeeded')).toBeInTheDocument()
    expect(await screen.findByText('Failed')).toBeInTheDocument()
    expect(await screen.findByText('Cancelled')).toBeInTheDocument()
    expect(await screen.findByText('Timed out')).toBeInTheDocument()
    expect(await screen.findByText('Running')).toBeInTheDocument()
  })

  it('does not render "TimedOut" verbatim (uses humanised label)', async () => {
    vi.spyOn(apiClient.automations, 'getExecutions').mockResolvedValue(makePaged([makeExecution('exec-1', 'TimedOut')]) as never)

    render(<ExecutionHistoryTable automationId="auto-1" onSelectExecution={() => {}} />)

    expect(await screen.findByText('Timed out')).toBeInTheDocument()
    expect(screen.queryByText('TimedOut')).not.toBeInTheDocument()
  })

  it('shows total count when executions are present', async () => {
    const executions = [makeExecution('exec-1', 'Succeeded')]
    vi.spyOn(apiClient.automations, 'getExecutions').mockResolvedValue(
      makePaged(executions) as never
    )

    render(<ExecutionHistoryTable automationId="auto-1" onSelectExecution={() => {}} />)

    expect(await screen.findByText('1 total')).toBeInTheDocument()
  })

  it('tells a start refused at admission from a run that failed at a node', async () => {
    vi.spyOn(apiClient.automations, 'getExecutions').mockResolvedValue(makePaged([
      { ...makeExecution('exec-1', 'Failed'), failureReason: 'did-not-compile' },
      makeExecution('exec-2', 'Failed'),
    ]))

    render(<ExecutionHistoryTable automationId="auto-1" onSelectExecution={() => {}} />)

    const rows = await screen.findAllByTestId('execution-row')
    expect(rows[0]).toHaveTextContent(/Refused at start: the workflow does not compile/)
    expect(rows[1]).not.toHaveTextContent(/Refused at start/)
  })

  it.each([
    ['start-arguments-invalid', /Refused at start: its inputs did not fit/],
    ['node-validation-refused', /Refused at start: a step of the workflow was refused by validation/],
    ['cancelled-by-upgrade', /Cancelled by the upgrade/],
  ] as const)('says why a run with failureReason %s ended', async (failureReason, text) => {
    vi.spyOn(apiClient.automations, 'getExecutions').mockResolvedValue(makePaged([
      { ...makeExecution('exec-1', failureReason === 'cancelled-by-upgrade' ? 'Cancelled' : 'Failed'), failureReason },
    ]))

    render(<ExecutionHistoryTable automationId="auto-1" onSelectExecution={() => {}} />)

    expect((await screen.findAllByTestId('execution-row'))[0]).toHaveTextContent(text)
  })
})
