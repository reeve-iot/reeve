import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { render } from '../../../test/render'
import { act, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { ExecutionDetails } from './ExecutionDetails'
import {
  workflowExecutionDetailResponseSchema,
  type WorkflowExecutionDetailResponse,
  type WorkflowExecutionLogEntryResponse,
  type WorkflowExecutionStepResponse,
} from '../../../contracts/automationContracts'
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

describe('ExecutionDetails — a step that is not repeated', () => {
  it('says what to do instead of the code of the interrupted step', async () => {
    vi.spyOn(apiClient.automations, 'getExecution').mockResolvedValue({
      ...baseExecution, status: 'Failed', errorMessage: 'block_not_idempotent_during_recovery: s', failureReason: null,
    })

    render(<ExecutionDetails automationId="auto-1" executionId="exec-1" />)

    expect(await screen.findByText(/Check the device, then start the workflow again/)).toBeInTheDocument()
    expect(screen.queryByText(/block_not_idempotent/)).not.toBeInTheDocument()
  })
})

const callStack = (...calls: [node: string, workflowId: string][]) =>
  JSON.stringify(calls.map(([node, workflowId]) => ({ node, workflowId, versionId: `${workflowId}-v` })))

function step(
  sortOrder: number,
  nodeType: string,
  extra: Partial<WorkflowExecutionStepResponse> = {},
): WorkflowExecutionStepResponse {
  return {
    id: `step-${sortOrder}`,
    nodeId: nodeType.toLowerCase(),
    nodeType,
    startedAt: '2026-01-01T00:00:00Z',
    endedAt: '2026-01-01T00:00:01Z',
    durationMs: 1,
    status: 'Succeeded',
    sortOrder,
    inputsJson: null,
    outputsJson: null,
    errorMessage: null,
    errorStackTrace: null,
    errorJson: null,
    attemptNumber: 1,
    callStackJson: null,
    ...extra,
  }
}

function logEntry(id: string, extra: Partial<WorkflowExecutionLogEntryResponse>): WorkflowExecutionLogEntryResponse {
  return {
    id,
    nodeId: 'log',
    blockTypeId: 'Log',
    level: 'Info',
    message: id,
    dataJson: null,
    iterationIndex: null,
    callStackJson: null,
    timestamp: '2026-01-01T00:00:00Z',
    attemptNumber: 1,
    ...extra,
  }
}

const failure = JSON.stringify({ type: 'Boom', message: 'it broke', caughtBy: null, policy: 'Fail', timestampUtc: '' })

async function open(execution: Partial<WorkflowExecutionDetailResponse>, tab?: RegExp) {
  vi.spyOn(apiClient.automations, 'getExecution').mockResolvedValue({ ...baseExecution, ...execution })
  const user = setupUser()
  render(<ExecutionDetails automationId="auto-1" executionId="exec-1" />)
  await screen.findByText('Execution details')
  if (tab) await user.click(screen.getByRole('tab', { name: tab }))
  return user
}

describe('ExecutionDetails — steps of attempts and called workflows', () => {
  beforeEach(() => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([{ id: 'wf-2', name: 'Night lights' }] as never)
  })

  const inner = callStack(['call', 'wf-2'])
  const innermost = callStack(['call', 'wf-2'], ['call/deeper', 'wf-unknown'])

  it('nests the steps of a called workflow under each run of its call block, to any depth', async () => {
    await open({
      steps: [
        step(0, 'First', { callStackJson: inner }),
        step(1, 'Grandchild', { callStackJson: innermost }),
        step(2, 'Deeper', { callStackJson: inner }),
        step(3, 'Call'),
        step(4, 'Second', { callStackJson: inner }),
        step(5, 'Call'),
        step(6, 'After'),
      ],
    }, /Steps/)

    const [firstRun, secondRun] = await screen.findAllByRole('group', { name: 'Called workflow: Night lights (call block call)' })
    const nested = within(firstRun).getByRole('group', { name: 'Called workflow (call block deeper)' })

    expect(within(firstRun).getByText('First')).toBeInTheDocument()
    expect(within(firstRun).getByText('Deeper')).toBeInTheDocument()
    expect(within(nested).getByText('Grandchild')).toBeInTheDocument()
    expect(within(firstRun).queryByText('Second')).not.toBeInTheDocument()
    expect(within(secondRun).getByText('Second')).toBeInTheDocument()
    expect(screen.queryByText('After', { selector: '[role="group"] *' })).not.toBeInTheDocument()
    expect(screen.getAllByText('Call')).toHaveLength(2)
    expect(screen.queryByText('No end of this call is recorded.')).not.toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: /Attempt/ })).not.toBeInTheDocument()
  })

  it('keeps each step once when the call block recorded none', async () => {
    await open({ steps: [step(0, 'Orphan', { callStackJson: inner }), step(1, 'After')] }, /Steps/)

    const group = await screen.findByRole('group', { name: 'Called workflow: Night lights (call block call)' })

    expect(within(group).getByText('Orphan')).toBeInTheDocument()
    expect(within(group).queryByText('After')).not.toBeInTheDocument()
    expect(screen.getAllByText('Orphan')).toHaveLength(1)
    expect(screen.getAllByText('After')).toHaveLength(1)
  })

  it('says that no end of a call is recorded when the call block has no step', async () => {
    await open({ steps: [step(0, 'Orphan', { callStackJson: callStack(['outer/call@body', 'wf-2']) })] }, /Steps/)

    const group = await screen.findByRole('group', { name: 'Called workflow: Night lights (call block call)' })

    expect(within(group).getByText('No end of this call is recorded.')).toBeInTheDocument()
  })

  it.each([
    [1, [3, 4, 5, 6, 6]],
    [2, [4, 5, 6, 6, 6]],
  ])('gives the calls of a run with %s attempts heading levels %j', async (attempts, levels) => {
    const calls = ['a', 'b', 'c', 'd', 'e'].map((node) => [node, 'wf-2'] as [string, string])
    await open({
      steps: [
        step(0, 'Deep', { callStackJson: callStack(...calls) }),
        ...(attempts > 1 ? [step(1, 'Again', { attemptNumber: 2 })] : []),
      ],
    }, /Steps/)

    expect(screen.getAllByRole('heading', { name: /Called workflow/ }).map((heading) => Number(heading.tagName.slice(1))))
      .toEqual(levels)
  })

  it('opens the details of a step from the keyboard', async () => {
    const user = await open({ steps: [step(0, 'Only', { inputsJson: '{"a":1}' })] }, /Steps/)
    const toggle = screen.getByRole('button', { name: 'Show details' })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')

    toggle.focus()
    await user.keyboard('{Enter}')

    expect(screen.getByRole('button', { name: 'Hide details' })).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText('{"a":1}')).toBeInTheDocument()
  })

  it('groups the steps of several attempts, the newest last', async () => {
    await open({
      steps: [step(1, 'Again', { attemptNumber: 2 }), step(0, 'Once')],
    }, /Steps/)

    expect(screen.getAllByRole('heading', { name: /Attempt/ }).map((heading) => heading.textContent))
      .toEqual(['Attempt 1', 'Attempt 2'])
    expect(within(screen.getByRole('region', { name: 'Attempt 1' })).getByText('Once')).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Attempt 2' })).getByText('Again')).toBeInTheDocument()
  })

  it('shows a failing nested step with its parents when only errors are asked for', async () => {
    const user = await open({
      steps: [
        step(0, 'Fine', { callStackJson: inner }),
        step(1, 'Broken', { callStackJson: inner, errorJson: failure, status: 'Failed' }),
        step(2, 'Call'),
        step(3, 'Unrelated'),
      ],
    }, /Steps/)

    await user.click(screen.getByRole('button', { name: 'Errors only' }))

    const group = screen.getByRole('group', { name: /Called workflow/ })
    expect(within(group).getByText('Broken')).toBeInTheDocument()
    expect(screen.getByText('Call')).toBeInTheDocument()
    expect(screen.queryByText('Fine')).not.toBeInTheDocument()
    expect(screen.queryByText('Unrelated')).not.toBeInTheDocument()
  })
})

describe('ExecutionDetails — logs of attempts and called workflows', () => {
  beforeEach(() => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([{ id: 'wf-2', name: 'Night lights' }] as never)
  })

  it('keeps a called workflow and each attempt apart from a root block of the same id', async () => {
    const user = await open({
      entries: [
        logEntry('root', {}),
        logEntry('called', { callStackJson: callStack(['call', 'wf-2']) }),
        logEntry('retried', { attemptNumber: 2 }),
      ],
    }, /Logs/)

    const headers = await screen.findAllByRole('button', { name: /Node: log/ })
    await waitFor(() => expect(headers[1]).toHaveTextContent('Called workflow: Night lights'))
    expect(headers).toHaveLength(3)
    expect(headers[0]).toHaveTextContent('Attempt 1')
    expect(headers[0]).not.toHaveTextContent('Called workflow')
    expect(headers[2]).toHaveTextContent('Attempt 2')

    const toggle = screen.getByRole('button', { name: 'Show details' })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    toggle.focus()
    await user.keyboard('{Enter}')
    expect(screen.getByRole('button', { name: 'Show less' })).toHaveAttribute('aria-expanded', 'true')

    expect(screen.getByText(/Called workflow: Night lights \(call block: call\)/, { selector: 'pre div' })).toBeInTheDocument()
    expect(screen.queryByText(/object Object/)).not.toBeInTheDocument()
  })

  it('groups a 1.x run by node and lists its call stack as before', async () => {
    const list = vi.spyOn(apiClient.workflows, 'list')
    list.mockClear()
    const user = await open({
      entries: [logEntry('root', {}), logEntry('called', { callStackJson: '["Parent"]' })],
    }, /Logs/)

    const header = screen.getByRole('button', { name: /Node: log/ })
    expect(header).toHaveTextContent('2 entries')
    expect(header).not.toHaveTextContent('Attempt')

    await user.click(screen.getByText('Show details'))

    expect(screen.getByText(/↳ Parent/)).toBeInTheDocument()
    expect(list).not.toHaveBeenCalled()
  })
})

describe('ExecutionDetails — waiting for a place', () => {
  it('says since when a run that waited has been running', async () => {
    await open({ startedAtUtc: '2026-01-01T10:00:00Z', grantedAtUtc: '2026-01-01T10:05:00Z' })

    expect(screen.getByText(/Waited for its place until/)).toBeInTheDocument()
  })

  it.each([null, '2026-01-01T10:00:00.900Z'])('says nothing when the place was granted at %s', async (grantedAtUtc) => {
    await open({ startedAtUtc: '2026-01-01T10:00:00Z', grantedAtUtc })

    expect(screen.queryByText(/Waited for its place/)).not.toBeInTheDocument()
  })
})

describe('ExecutionDetails — a replica of the previous release answers', () => {
  it('opens a detail without attempts, call stacks or a grant time', async () => {
    const older: Partial<WorkflowExecutionStepResponse> = step(0, 'Only', { id: '00000000-0000-0000-0000-000000000002' })
    delete older.attemptNumber
    delete older.callStackJson
    const entry: Partial<WorkflowExecutionLogEntryResponse> = logEntry('00000000-0000-0000-0000-000000000003', {})
    delete entry.attemptNumber

    const parsed = workflowExecutionDetailResponseSchema.parse({
      ...baseExecution,
      id: '00000000-0000-0000-0000-000000000001',
      workflowId: '00000000-0000-0000-0000-000000000004',
      steps: [older],
      entries: [entry],
    })

    await open(parsed, /Steps/)

    expect(screen.getByText('Only')).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: /Attempt/ })).not.toBeInTheDocument()
  })
})

describe('ExecutionDetails — a run that ends while the page is open', () => {
  afterEach(() => { vi.useRealTimers() })

  it('shows the end of the run and its steps without being opened again', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    const running = { ...baseExecution, status: 'Running' as const, completedAtUtc: null, durationMs: null }
    const ended = { ...baseExecution, steps: [step(1, 'Log')] }
    const getExecution = vi.spyOn(apiClient.automations, 'getExecution')
      .mockResolvedValueOnce(running as never)
      .mockResolvedValue(ended as never)

    render(<ExecutionDetails automationId="auto-1" executionId="exec-1" />)
    expect(await screen.findByRole('tab', { name: 'Steps (0)' })).toBeInTheDocument()

    await act(async () => { await vi.advanceTimersByTimeAsync(3_000) })

    expect(await screen.findByRole('tab', { name: 'Steps (1)' })).toBeInTheDocument()
    expect(screen.queryByText('Running')).not.toBeInTheDocument()

    await act(async () => { await vi.advanceTimersByTimeAsync(30_000) })
    expect(getExecution).toHaveBeenCalledTimes(2)
  })
})

describe('ExecutionDetails — named blocks', () => {
  const placed = (id: string, blockTypeId: string, displayName?: string, subCanvases?: object) =>
    ({ id, blockTypeId, displayName, subCanvases })
  const definition = (...nodes: object[]) => ({ definitionJson: JSON.stringify({ nodes, edges: [] }) }) as never

  beforeEach(() => {
    vi.spyOn(apiClient.workflows, 'list').mockResolvedValue([{ id: 'wf-2', name: 'Night lights' }] as never)
    vi.spyOn(apiClient.workflows, 'get').mockImplementation((id) => Promise.resolve(id === 'wf-1'
      ? definition(
        placed('lamp', 'Lamp', 'Porch lamp'),
        placed('call', 'SubWorkflow', 'Hand over'),
        placed('loop', 'ForLoop', 'Every room', {
          Body: { nodes: [placed('fan', 'Fan', 'Hall fan'), placed('twin', 'Lamp', 'Left')] },
        }),
        placed('other', 'ForLoop', undefined, { Body: { nodes: [placed('twin', 'Lamp', 'Right')] } }),
      )
      : definition(placed('lamp', 'Lamp', 'Garden lamp'))))
  })

  const inCall = callStack(['call', 'wf-2'])

  it('names steps by the definition of the workflow that ran them, keeping the type', async () => {
    await open({
      steps: [
        step(0, 'Lamp'),
        step(1, 'Fan'),
        step(2, 'Lamp', { id: 'called', callStackJson: inCall }),
        step(3, 'SubWorkflow', { nodeId: 'call' }),
        step(4, 'Lamp', { id: 'twin', nodeId: 'twin' }),
        step(5, 'Lamp', { id: 'gone', nodeId: 'gone' }),
      ],
    }, /Steps/)

    expect(await screen.findByText('Porch lamp')).toHaveTextContent('Lamp')
    expect(screen.getByText('Hall fan')).toHaveTextContent('Fan')
    expect(await screen.findByText('Garden lamp')).toHaveTextContent('Lamp')
    expect(screen.getByRole('group', { name: 'Called workflow: Night lights (call block Hand over)' })).toBeInTheDocument()
    expect(screen.queryByText('Left')).not.toBeInTheDocument()
    expect(screen.queryByText('Right')).not.toBeInTheDocument()
    expect(screen.getAllByText('Lamp', { selector: 'p' })).toHaveLength(2)
  })

  it('names log groups and the call block of a log line', async () => {
    const user = await open({
      entries: [
        logEntry('first', { nodeId: 'lamp', blockTypeId: 'Lamp' }),
        logEntry('second', { nodeId: 'lamp', blockTypeId: 'Lamp', callStackJson: inCall }),
      ],
    }, /Logs/)

    expect(await screen.findByRole('button', { name: /Node: Porch lamp/ })).toHaveTextContent('Lamp')
    expect(await screen.findByRole('button', { name: /Node: Garden lamp/ })).toHaveTextContent('Called workflow: Night lights')
    await user.click(screen.getByRole('button', { name: 'Show details' }))
    expect(screen.getByText(/\(call block: Hand over\)/, { selector: 'pre div' })).toBeInTheDocument()
  })

  it('reads as without names when the workflow cannot be read', async () => {
    const get = vi.spyOn(apiClient.workflows, 'get').mockRejectedValue(new Error('not found'))

    await open({ steps: [step(0, 'Lamp')] }, /Steps/)

    await waitFor(() => expect(get).toHaveBeenCalled())
    expect(screen.getByText('Lamp', { selector: 'p' })).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })
})
