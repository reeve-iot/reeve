import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import React from 'react'
import { act, renderHook, waitFor } from '@testing-library/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { server } from '../../../../test/server'
import { readDebugStartRefusal } from '../debugStartRefusal'
import { queryClient } from '../../../../lib/queryClient'
import {
  useWorkflowDebugSession,
  type DebugSessionResponse,
  type DebugSnapshotResponse,
} from './useWorkflowDebugSession'

const mockConnection = {
  start: vi.fn().mockResolvedValue(undefined),
  stop: vi.fn().mockResolvedValue(undefined),
  on: vi.fn(),
  invoke: vi.fn().mockResolvedValue({ outcome: 'Applied', status: 'Paused' }),
  onclose: vi.fn(),
  onreconnected: vi.fn(),
  onreconnecting: vi.fn(),
  state: 'Connected',
}

vi.mock('@microsoft/signalr', () => {
  class HubConnectionBuilder {
    withUrl() { return this }
    withAutomaticReconnect() { return this }
    configureLogging() { return this }
    build() { return mockConnection }
  }

  return {
    HubConnectionBuilder,
    LogLevel: { Warning: 2 },
    HubConnectionState: { Connected: 'Connected', Disconnected: 'Disconnected' },
    HttpTransportType: { WebSockets: 1 },
  }
})

const SESSION_ID = 'session-aaaa-bbbb-cccc-dddddddddddd'
const WORKFLOW_ID = 'wf-1111-2222-3333-444444444444'

const buildSession = (overrides: Partial<DebugSessionResponse> = {}): DebugSessionResponse => ({
  id: SESSION_ID,
  workflowId: WORKFLOW_ID,
  workflowExecutionLogId: null,
  ownerUserId: 'user-0001',
  breakpointsJson: '[]',
  currentPauseNodeId: null,
  status: 'Idle',
  createdAtUtc: '2026-05-25T10:00:00Z',
  lastActivityUtc: '2026-05-25T10:00:00Z',
  ...overrides,
})

const buildSnapshot = (nodeId: string): DebugSnapshotResponse => ({
  id: 'snap-0001',
  debugSessionId: SESSION_ID,
  nodeId,
  capturedAtUtc: '2026-05-25T10:01:30Z',
  inputsJson: '{"x":1}',
  outputsJson: null,
  variablesJson: '{"v":true}',
  expressionEvalsJson: '{}',
})

const wrapper = ({ children }: { children: React.ReactNode }) =>
  React.createElement(QueryClientProvider, { client: queryClient }, children)

describe('useWorkflowDebugSession', () => {
  beforeEach(() => {
    queryClient.clear()
  })

  afterEach(() => {
    vi.clearAllMocks()
  })

  it('returns null session and empty snapshots initially', () => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () =>
        HttpResponse.json(buildSession()),
      ),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () =>
        HttpResponse.json([]),
      ),
    )

    const { result } = renderHook(
      () =>
        useWorkflowDebugSession({
          workflowId: WORKFLOW_ID,
          sessionId: null,
        }),
      { wrapper },
    )

    expect(result.current.session).toBeNull()
    expect(result.current.snapshots).toHaveLength(0)
    expect(result.current.isPaused).toBe(false)
    expect(result.current.currentPauseNodeId).toBeNull()
    expect(result.current.latestSnapshot).toBeNull()
    expect(result.current.breakpoints).toHaveLength(0)
  })

  it('parses breakpoints from session breakpointsJson', async () => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () =>
        HttpResponse.json(buildSession({ breakpointsJson: '["n1","n3","n5"]' })),
      ),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () =>
        HttpResponse.json([]),
      ),
    )

    const { result } = renderHook(
      () =>
        useWorkflowDebugSession({
          workflowId: WORKFLOW_ID,
          sessionId: SESSION_ID,
        }),
      { wrapper },
    )

    await waitFor(() => {
      expect(result.current.session).not.toBeNull()
    })

    expect(result.current.breakpoints).toEqual(['n1', 'n3', 'n5'])
  })

  it('returns empty breakpoints when breakpointsJson is invalid', async () => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () =>
        HttpResponse.json(buildSession({ breakpointsJson: 'not-valid-json' })),
      ),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () =>
        HttpResponse.json([]),
      ),
    )

    const { result } = renderHook(
      () =>
        useWorkflowDebugSession({
          workflowId: WORKFLOW_ID,
          sessionId: SESSION_ID,
        }),
      { wrapper },
    )

    await waitFor(() => {
      expect(result.current.session).not.toBeNull()
    })

    expect(result.current.breakpoints).toEqual([])
  })

  it('loads session data from API', async () => {
    const session = buildSession({ status: 'Running' })
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () =>
        HttpResponse.json(session),
      ),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () =>
        HttpResponse.json([]),
      ),
    )

    const { result } = renderHook(
      () =>
        useWorkflowDebugSession({
          workflowId: WORKFLOW_ID,
          sessionId: SESSION_ID,
        }),
      { wrapper },
    )

    await waitFor(() => {
      expect(result.current.session).not.toBeNull()
    })

    expect(result.current.session?.status).toBe('Running')
    expect(result.current.session?.id).toBe(SESSION_ID)
  })

  it('loads snapshots from API', async () => {
    const snap = buildSnapshot('n3')
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () =>
        HttpResponse.json(buildSession()),
      ),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () =>
        HttpResponse.json([snap]),
      ),
    )

    const { result } = renderHook(
      () =>
        useWorkflowDebugSession({
          workflowId: WORKFLOW_ID,
          sessionId: SESSION_ID,
        }),
      { wrapper },
    )

    await waitFor(() => {
      expect(result.current.snapshots).toHaveLength(1)
    })

    expect(result.current.snapshots[0].nodeId).toBe('n3')
  })

  it('isPaused starts as false', () => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () =>
        HttpResponse.json(buildSession()),
      ),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () =>
        HttpResponse.json([]),
      ),
    )

    const { result } = renderHook(
      () =>
        useWorkflowDebugSession({
          workflowId: WORKFLOW_ID,
          sessionId: SESSION_ID,
        }),
      { wrapper },
    )

    expect(result.current.isPaused).toBe(false)
  })

  it('exposes control functions (step, stepInto, stepOver, resume, kill)', () => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () =>
        HttpResponse.json(buildSession()),
      ),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () =>
        HttpResponse.json([]),
      ),
    )

    const { result } = renderHook(
      () =>
        useWorkflowDebugSession({
          workflowId: WORKFLOW_ID,
          sessionId: SESSION_ID,
        }),
      { wrapper },
    )

    expect(typeof result.current.step).toBe('function')
    expect(typeof result.current.stepInto).toBe('function')
    expect(typeof result.current.stepOver).toBe('function')
    expect(typeof result.current.resume).toBe('function')
    expect(typeof result.current.kill).toBe('function')
    expect(typeof result.current.setBreakpoints).toBe('function')
    expect(typeof result.current.createSession).toBe('function')
    expect(typeof result.current.startExecution).toBe('function')
    expect(typeof result.current.deleteSession).toBe('function')
  })

  it('sends the input parameters with the execute', async () => {
    let body: unknown
    server.use(
      http.post('/api/workflows/debug-sessions/:id/execute', async ({ request }) => {
        body = await request.json()
        return HttpResponse.json(buildSession({ status: 'Running' }), { status: 202 })
      }),
    )
    const { result } = renderHook(() => useWorkflowDebugSession({ workflowId: WORKFLOW_ID, sessionId: null }), { wrapper })

    await act(async () => { await result.current.startExecution(SESSION_ID, '{"label":"porch"}') })

    expect(body).toEqual({ inputParametersJson: '{"label":"porch"}' })
  })

  it('rejects a start the server refused, carrying the diagnostics it gave', async () => {
    server.use(
      http.post('/api/workflows/debug-sessions/:id/execute', () =>
        HttpResponse.json(
          {
            status: 400,
            title: 'Bad Request',
            detail: 'The start was refused.',
            diagnostics: [{
              ruleId: 'start-argument-missing',
              message: "Parameter 'label' is required and no argument was supplied.",
              nodeId: null,
              portName: 'label',
              canvasPath: [],
              blockSource: null,
            }],
          },
          { status: 400 },
        ),
      ),
    )
    const { result } = renderHook(() => useWorkflowDebugSession({ workflowId: WORKFLOW_ID, sessionId: null }), { wrapper })

    const refusal = await result.current.startExecution(SESSION_ID, '{}').catch(readDebugStartRefusal)

    expect(refusal).toMatchObject({
      detail: 'The start was refused.',
      diagnostics: [{ ruleId: 'start-argument-missing', message: expect.stringContaining("'label' is required") }],
    })
  })

  it.each(['WrongState', 'NotHeld', 'Unconfirmed'] as const)('reports a step the hub answers %s', async (outcome) => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () => HttpResponse.json(buildSession())),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () => HttpResponse.json([])),
    )

    const { result } = renderHook(
      () => useWorkflowDebugSession({ workflowId: WORKFLOW_ID, sessionId: SESSION_ID }),
      { wrapper },
    )
    await waitFor(() => expect(result.current.isConnected).toBe(true))
    mockConnection.invoke.mockResolvedValueOnce({ outcome, status: 'Completed' })

    await act(async () => { await result.current.step() })

    if (outcome === 'Unconfirmed') expect(result.current.commandError).toMatch(/may have landed.*read the session/)
    else expect(result.current.commandError).toContain(outcome)
  })

  it('reports a command as pending until the hub answers it', async () => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () => HttpResponse.json(buildSession())),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () => HttpResponse.json([])),
    )
    const { result } = renderHook(
      () => useWorkflowDebugSession({ workflowId: WORKFLOW_ID, sessionId: SESSION_ID }),
      { wrapper },
    )
    await waitFor(() => expect(result.current.isConnected).toBe(true))
    let answer: (value: { outcome: string; status: string }) => void = () => {}
    mockConnection.invoke.mockReturnValueOnce(new Promise((resolve) => { answer = resolve }))
    expect(result.current.isCommandPending).toBe(false)

    let sent: Promise<void> = Promise.resolve()
    act(() => { sent = result.current.step() })
    await waitFor(() => expect(result.current.isCommandPending).toBe(true))

    await act(async () => { answer({ outcome: 'Applied', status: 'Running' }); await sent })
    expect(result.current.isCommandPending).toBe(false)
  })

  it('stops the connection when the cluster refuses a command, and the restart loop brings it back', async () => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () => HttpResponse.json(buildSession())),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () => HttpResponse.json([])),
    )
    const { result } = renderHook(
      () => useWorkflowDebugSession({ workflowId: WORKFLOW_ID, sessionId: SESSION_ID }),
      { wrapper },
    )
    await waitFor(() => expect(result.current.isConnected).toBe(true))
    expect(mockConnection.start).toHaveBeenCalledTimes(1)
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
    try {
      mockConnection.invoke.mockRejectedValueOnce(new Error("An unexpected error occurred invoking 'Step' on the server. HubException: replica_not_serving"))

      await act(async () => { await result.current.step().catch(() => undefined) })
      expect(mockConnection.stop).toHaveBeenCalledTimes(1)

      const closed = mockConnection.onclose.mock.calls[0]![0] as () => void
      await act(async () => { closed() })
      expect(result.current.isConnected).toBe(false)
      await act(async () => { await vi.advanceTimersByTimeAsync(2_000) })

      expect(mockConnection.start).toHaveBeenCalledTimes(2)
      expect(mockConnection.invoke.mock.calls.filter((call) => call[0] === 'JoinDebugSession')).toHaveLength(2)
      expect(result.current.isConnected).toBe(true)
    } finally {
      vi.useRealTimers()
    }
  })

  it('does not stop the connection when a command is committed but unconfirmed, and says so', async () => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () => HttpResponse.json(buildSession())),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () => HttpResponse.json([])),
    )
    const { result } = renderHook(
      () => useWorkflowDebugSession({ workflowId: WORKFLOW_ID, sessionId: SESSION_ID }),
      { wrapper },
    )
    await waitFor(() => expect(result.current.isConnected).toBe(true))
    mockConnection.invoke.mockRejectedValueOnce(new Error("An unexpected error occurred invoking 'Step' on the server. HubException: write_unconfirmed"))

    const error = await act(async () => result.current.step().then(() => null, (thrown: unknown) => thrown))

    expect(mockConnection.stop).not.toHaveBeenCalled()
    expect((error as Error).message).toBe('Saved, but not every server has confirmed it yet. Refreshing.')
  })

  it('keeps the connection up when a command fails for another reason', async () => {
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () => HttpResponse.json(buildSession())),
      http.get('/api/workflows/debug-sessions/:id/snapshots', () => HttpResponse.json([])),
    )
    const { result } = renderHook(
      () => useWorkflowDebugSession({ workflowId: WORKFLOW_ID, sessionId: SESSION_ID }),
      { wrapper },
    )
    await waitFor(() => expect(result.current.isConnected).toBe(true))
    mockConnection.invoke.mockRejectedValueOnce(new Error('Session not found'))

    await act(async () => { await result.current.step().catch(() => undefined) })

    expect(mockConnection.stop).not.toHaveBeenCalled()
  })

  it('does not query when enabled=false', () => {
    let queryCalled = false
    server.use(
      http.get('/api/workflows/debug-sessions/:id', () => {
        queryCalled = true
        return HttpResponse.json(buildSession())
      }),
    )

    renderHook(
      () =>
        useWorkflowDebugSession({
          workflowId: WORKFLOW_ID,
          sessionId: SESSION_ID,
          enabled: false,
        }),
      { wrapper },
    )

    expect(queryCalled).toBe(false)
  })
})
