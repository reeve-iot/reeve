import { useCallback, useEffect, useRef, useState } from 'react'
import * as signalR from '@microsoft/signalr'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import { createRestartLoop, hubConnectionBuilder, IMMEDIATE_RECONNECT, type RestartLoop } from '../../../../lib/hubConnection'
import { api } from '../../../../lib/api'
import { ApiError } from '../../../../lib/http'

export type DebugSessionStatus =
  | 'Idle'
  | 'Bound'
  | 'Running'
  | 'Paused'
  | 'Completed'
  | 'Cancelled'
  | 'Failed'

export interface DebugSessionResponse {
  id: string
  workflowId: string
  workflowExecutionLogId: string | null
  ownerUserId: string
  breakpointsJson: string
  currentPauseNodeId: string | null
  status: DebugSessionStatus
  createdAtUtc: string
  lastActivityUtc: string
}

export interface DebugSnapshotResponse {
  id: string
  debugSessionId: string
  nodeId: string
  capturedAtUtc: string
  inputsJson: string
  outputsJson: string | null
  variablesJson: string
  expressionEvalsJson: string
}

export interface DebugPausedEvent {
  snapshotJson: string
  parsedSnapshot?: DebugSnapshotResponse
}

export interface DebugCommandAnswer {
  outcome: 'Applied' | 'NotFound' | 'WrongState' | 'NotHeld' | 'Unconfirmed' | 'NotEnded'
  status: DebugSessionStatus | null
}

export type DebugCommandEnd = 'answered' | 'sessionLost'

export class DebugCommandRefusedError extends Error {
  readonly answer: DebugCommandAnswer

  constructor(answer: DebugCommandAnswer) {
    super(
      answer.outcome === 'Unconfirmed'
        ? 'The debugger could not confirm the command. It may have landed: read the session.'
        : `The debugger did not apply the command: ${answer.outcome}${answer.status ? ' while ' + answer.status : ''}.`,
    )
    this.name = 'DebugCommandRefusedError'
    this.answer = answer
  }
}

const isNotFound = (error: unknown) => error instanceof ApiError && error.status === 404

const debugKeys = {
  session: (sessionId: string) => ['workflow-debug-session', sessionId] as const,
  snapshots: (sessionId: string) => ['workflow-debug-snapshots', sessionId] as const,
}

export interface UseWorkflowDebugSessionOptions {
  workflowId: string
  sessionId: string | null
  enabled?: boolean
}

export interface UseWorkflowDebugSessionResult {
  session: DebugSessionResponse | null
  snapshots: DebugSnapshotResponse[]
  isPaused: boolean
  currentPauseNodeId: string | null
  latestSnapshot: DebugSnapshotResponse | null

  createSession: (breakpointNodeIds: string[]) => Promise<DebugSessionResponse>
  startExecution: (sessionId: string, inputParametersJson?: string | null) => Promise<void>
  step: () => Promise<void>
  stepInto: () => Promise<void>
  stepOver: () => Promise<void>
  resume: () => Promise<void>
  kill: () => Promise<DebugCommandEnd>
  setBreakpoints: (nodeIds: string[]) => Promise<void>
  deleteSession: () => Promise<void>

  commandError: string | null
  isSessionLost: boolean
  isCommandPending: boolean
  isConnected: boolean
  isLoading: boolean
}

export function useWorkflowDebugSession({
  workflowId,
  sessionId,
  enabled = true,
}: UseWorkflowDebugSessionOptions): UseWorkflowDebugSessionResult {
  const queryClient = useQueryClient()
  const connectionRef = useRef<signalR.HubConnection | null>(null)
  const restartLoopRef = useRef<RestartLoop | null>(null)
  const [isConnected, setIsConnected] = useState(false)
  const [commandError, setCommandError] = useState<string | null>(null)
  const [isPaused, setIsPaused] = useState(false)
  const [currentPauseNodeId, setCurrentPauseNodeId] = useState<string | null>(null)
  const [latestSnapshot, setLatestSnapshot] = useState<DebugSnapshotResponse | null>(null)
  const [commandFoundNoSession, setCommandFoundNoSession] = useState(false)

  const [watchedSessionId, setWatchedSessionId] = useState(sessionId)
  if (watchedSessionId !== sessionId) {
    setWatchedSessionId(sessionId)
    setCommandError(null)
    setIsPaused(false)
    setCurrentPauseNodeId(null)
    setLatestSnapshot(null)
    setCommandFoundNoSession(false)
  }

  const { data: session, error: sessionError, isLoading } = useQuery({
    queryKey: sessionId ? debugKeys.session(sessionId) : ['workflow-debug-session', 'none'],
    queryFn: async ({ signal }): Promise<DebugSessionResponse | null> => {
      if (!sessionId) return null
      return await api.workflowDebug.getSession(sessionId, signal) as DebugSessionResponse
    },
    enabled: enabled && sessionId !== null,
    refetchInterval: ({ state }) => (isPaused || commandFoundNoSession || isNotFound(state.error) ? false : 5000),
  })
  const isSessionLost = sessionId !== null && (commandFoundNoSession || isNotFound(sessionError))

  const { data: snapshots = [] } = useQuery({
    queryKey: sessionId ? debugKeys.snapshots(sessionId) : ['workflow-debug-snapshots', 'none'],
    queryFn: async ({ signal }): Promise<DebugSnapshotResponse[]> => {
      if (!sessionId) return []
      return await api.workflowDebug.getSnapshots(sessionId, signal) as DebugSnapshotResponse[]
    },
    enabled: enabled && sessionId !== null,
  })

  useEffect(() => {
    if (!enabled || !sessionId) return

    let isMounted = true

    const connect = async () => {
      const connection = hubConnectionBuilder('/hubs/workflow-debug')
        .withAutomaticReconnect(IMMEDIATE_RECONNECT)
        .configureLogging(signalR.LogLevel.Warning)
        .build()

      connectionRef.current = connection

      const join = () => connection.invoke('JoinDebugSession', sessionId)
      const readSessionAgain = () => {
        void queryClient.invalidateQueries({ queryKey: debugKeys.session(sessionId) })
        void queryClient.invalidateQueries({ queryKey: debugKeys.snapshots(sessionId) })
      }
      const restartLoop = createRestartLoop(() => {
        void open(readSessionAgain)
      })
      restartLoopRef.current = restartLoop

      connection.on('Paused', (snapshotJsonStr: string) => {
        if (!isMounted) return
        setIsPaused(true)
        try {
          const parsed = JSON.parse(snapshotJsonStr) as DebugSnapshotResponse
          setCurrentPauseNodeId(parsed.nodeId ?? null)
          setLatestSnapshot(parsed)
          void queryClient.invalidateQueries({ queryKey: debugKeys.snapshots(sessionId) })
        } catch {
        }
        void queryClient.invalidateQueries({ queryKey: debugKeys.session(sessionId) })
      })

      connection.on('Resumed', () => {
        if (!isMounted) return
        setIsPaused(false)
        setCurrentPauseNodeId(null)
        void queryClient.invalidateQueries({ queryKey: debugKeys.session(sessionId) })
      })

      connection.on('Completed', () => {
        if (!isMounted) return
        setIsPaused(false)
        setCurrentPauseNodeId(null)
        void queryClient.invalidateQueries({ queryKey: debugKeys.session(sessionId) })
      })

      connection.on('SnapshotCaptured', (snapshotJsonStr: string) => {
        if (!isMounted) return
        try {
          const parsed = JSON.parse(snapshotJsonStr) as DebugSnapshotResponse
          setLatestSnapshot(parsed)
        } catch {
        }
        void queryClient.invalidateQueries({ queryKey: debugKeys.snapshots(sessionId) })
      })

      connection.onreconnected(() => {
        if (isMounted) {
          setIsConnected(true)
          join().catch(console.error)
          readSessionAgain()
        }
      })
      connection.onreconnecting(() => {
        if (isMounted) setIsConnected(false)
      })
      connection.onclose(() => {
        if (isMounted) {
          setIsConnected(false)
          restartLoop.schedule()
        }
      })

      const open = async (onConnected?: () => void) => {
        if (!isMounted) return
        try {
          await connection.start()
        } catch (err) {
          console.error('WorkflowDebugHub: connection failed', err)
          restartLoop.schedule()
          return
        }
        if (!isMounted) return
        setIsConnected(true)
        onConnected?.()
        await join().catch((err) => console.error('WorkflowDebugHub: join failed', err))
      }
      await open()
    }

    connect().catch((err) => console.error('WorkflowDebugHub: setup failed', err))

    return () => {
      isMounted = false
      restartLoopRef.current?.cancel()
      restartLoopRef.current = null
      const conn = connectionRef.current
      if (conn) {
        conn.invoke('LeaveDebugSession', sessionId).catch(() => {
        })
        conn.stop().catch((err) => console.error('WorkflowDebugHub: stop failed', err))
        connectionRef.current = null
      }
    }
  }, [sessionId, enabled, queryClient])

  const createSessionMutation = useMutation({
    mutationFn: async (breakpointNodeIds: string[]): Promise<DebugSessionResponse> => {
      return await api.workflowDebug.createSession(
        workflowId, breakpointNodeIds.length > 0 ? breakpointNodeIds : undefined,
      ) as DebugSessionResponse
    },
    onSuccess: (data) => {
      queryClient.setQueryData(debugKeys.session(data.id), data)
    },
  })

  const executeSessionMutation = useMutation({
    mutationFn: ({ sid, inputParametersJson }: { sid: string; inputParametersJson?: string | null }) =>
      api.workflowDebug.executeSession(sid, inputParametersJson),
    onSuccess: (_data, { sid }) => {
      void queryClient.invalidateQueries({ queryKey: debugKeys.session(sid) })
    },
  })

  async function sendCommand(connection: signalR.HubConnection, command: string, sid: string): Promise<void> {
    const answer = await connection.invoke<DebugCommandAnswer>(command, sid)
    if (answer.outcome === 'Unconfirmed') void queryClient.invalidateQueries({ queryKey: debugKeys.session(sid) })
    if (answer.outcome !== 'Applied') throw new DebugCommandRefusedError(answer)
  }

  const stepMutation = useMutation({
    mutationFn: () => {
      if (!connectionRef.current || !sessionId) return Promise.resolve()
      return sendCommand(connectionRef.current, 'Step', sessionId)
    },
  })

  const stepIntoMutation = useMutation({
    mutationFn: () => {
      if (!connectionRef.current || !sessionId) return Promise.resolve()
      return sendCommand(connectionRef.current, 'StepInto', sessionId)
    },
  })

  const stepOverMutation = useMutation({
    mutationFn: () => {
      if (!connectionRef.current || !sessionId) return Promise.resolve()
      return sendCommand(connectionRef.current, 'StepOver', sessionId)
    },
  })

  const resumeMutation = useMutation({
    mutationFn: () => {
      if (!connectionRef.current || !sessionId) return Promise.resolve()
      return sendCommand(connectionRef.current, 'Resume', sessionId)
    },
  })

  const killMutation = useMutation({
    mutationFn: () => {
      if (!connectionRef.current || !sessionId) return Promise.resolve()
      return sendCommand(connectionRef.current, 'Kill', sessionId)
    },
  })

  const setBreakpointsMutation = useMutation({
    mutationFn: (nodeIds: string[]) => {
      if (!connectionRef.current || !sessionId) return Promise.resolve()
      const connection = connectionRef.current
      return connection.invoke('SetBreakpoints', sessionId, nodeIds)
    },
  })

  const deleteSessionMutation = useMutation({
    mutationFn: async () => {
      if (!sessionId) return
      try {
        await api.workflowDebug.deleteSession(sessionId)
      } catch (error) {
        if (!isNotFound(error)) throw error
      }
    },
    onSuccess: () => {
      if (sessionId) {
        queryClient.removeQueries({ queryKey: debugKeys.session(sessionId) })
        queryClient.removeQueries({ queryKey: debugKeys.snapshots(sessionId) })
      }
    },
  })

  const createSession = useCallback(async (breakpointNodeIds: string[]): Promise<DebugSessionResponse> => {
    return createSessionMutation.mutateAsync(breakpointNodeIds)
  }, [createSessionMutation])

  const startExecution = useCallback(async (sid: string, inputParametersJson?: string | null): Promise<void> => {
    await executeSessionMutation.mutateAsync({ sid, inputParametersJson })
  }, [executeSessionMutation])

  const reportRefusal = useCallback(async (command: Promise<unknown>): Promise<DebugCommandEnd> => {
    try {
      await command
      setCommandError(null)
    } catch (error) {
      if (!(error instanceof DebugCommandRefusedError)) throw error
      if (error.answer.outcome === 'NotFound') {
        setCommandError(null)
        setCommandFoundNoSession(true)
        return 'sessionLost'
      }
      setCommandError(error.message)
    }
    return 'answered'
  }, [])

  const step = useCallback(async () => { await reportRefusal(stepMutation.mutateAsync()) }, [reportRefusal, stepMutation])
  const stepInto = useCallback(async () => { await reportRefusal(stepIntoMutation.mutateAsync()) }, [reportRefusal, stepIntoMutation])
  const stepOver = useCallback(async () => { await reportRefusal(stepOverMutation.mutateAsync()) }, [reportRefusal, stepOverMutation])
  const resume = useCallback(async () => { await reportRefusal(resumeMutation.mutateAsync()) }, [reportRefusal, resumeMutation])
  const kill = useCallback(() => reportRefusal(killMutation.mutateAsync()), [reportRefusal, killMutation])

  const setBreakpoints = useCallback(async (nodeIds: string[]) => {
    try {
      await setBreakpointsMutation.mutateAsync(nodeIds)
      setCommandError(null)
    } catch (error) {
      setCommandError(`The breakpoints were not changed: ${error instanceof Error ? error.message : String(error)}`)
      throw error
    }
  }, [setBreakpointsMutation])

  const deleteSession = useCallback(async () => {
    await deleteSessionMutation.mutateAsync()
  }, [deleteSessionMutation])

  const isCommandPending =
    stepMutation.isPending || stepIntoMutation.isPending || stepOverMutation.isPending
    || resumeMutation.isPending || killMutation.isPending

  return {
    session: isSessionLost ? null : session ?? null,
    snapshots,
    isPaused: isPaused && !isSessionLost,
    currentPauseNodeId: isSessionLost ? null : currentPauseNodeId,
    latestSnapshot,
    createSession,
    startExecution,
    step,
    stepInto,
    stepOver,
    resume,
    kill,
    setBreakpoints,
    deleteSession,
    commandError,
    isSessionLost,
    isCommandPending,
    isConnected,
    isLoading,
  }
}
