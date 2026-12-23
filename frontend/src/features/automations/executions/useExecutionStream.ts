import { useEffect, useState } from 'react'
import * as signalR from '@microsoft/signalr'
import { createRestartLoop, hubConnectionBuilder, IMMEDIATE_RECONNECT, stopOnClusterRefusal, type RestartLoop } from '../../../lib/hubConnection'

export type ExecutionNodeStatus = 'running' | 'success' | 'error'

export interface RuntimeHighlight {
  nodeId: string
  status: ExecutionNodeStatus
  inputsJson?: string | null
  outputsJson?: string | null
}

export interface NodeStartedEvent {
  executionId: string
  nodeId: string
  inputs: Record<string, unknown>
}

export interface NodeCompletedEvent {
  executionId: string
  nodeId: string
  inputs: Record<string, unknown>
  outputs: Record<string, unknown>
  durationMs: number
}

export interface NodeFailedEvent {
  executionId: string
  nodeId: string
  inputs: Record<string, unknown>
  error: string
  durationMs: number
}

function withHighlight(previous: RuntimeHighlight[], next: RuntimeHighlight): RuntimeHighlight[] {
  return [...previous.filter((highlight) => highlight.nodeId !== next.nodeId), next]
}

function inputsText(inputs: Record<string, unknown> | null | undefined): string | null {
  return inputs ? JSON.stringify(inputs, null, 2) : null
}

const NO_HIGHLIGHTS: RuntimeHighlight[] = []

export function useExecutionStream(workflowId: string | undefined, executionId: string, enabled: boolean = true) {
  const [seen, setSeen] = useState({ executionId, highlights: NO_HIGHLIGHTS })

  useEffect(() => {
    if (!enabled || !workflowId) return

    let connection: signalR.HubConnection | null = null
    let restartLoop: RestartLoop | null = null
    let isMounted = true

    const show = (event: { executionId: string }, highlight: RuntimeHighlight) => {
      if (!isMounted || event.executionId !== executionId) return
      setSeen(prev => ({
        executionId,
        highlights: withHighlight(prev.executionId === executionId ? prev.highlights : NO_HIGHLIGHTS, highlight),
      }))
    }

    const connect = async () => {
      const hub = hubConnectionBuilder('/hubs/workflows')
        .withAutomaticReconnect(IMMEDIATE_RECONNECT)
        .configureLogging(signalR.LogLevel.Information)
        .build()
      connection = hub

      const join = async () => {
        try {
          await hub.invoke('JoinWorkflow', workflowId)
        } catch (error) {
          stopOnClusterRefusal(hub, error)
          throw error
        }
      }
      const loop = createRestartLoop(() => {
        void open()
      })
      restartLoop = loop

      hub.on('NodeStarted', (event: NodeStartedEvent) => {
        show(event, {
          nodeId: event.nodeId,
          status: 'running',
          inputsJson: inputsText(event.inputs),
        })
      })

      hub.on('NodeCompleted', (event: NodeCompletedEvent) => {
        show(event, {
          nodeId: event.nodeId,
          status: 'success',
          inputsJson: inputsText(event.inputs),
          outputsJson: inputsText(event.outputs),
        })
      })

      hub.on('NodeFailed', (event: NodeFailedEvent) => {
        show(event, {
          nodeId: event.nodeId,
          status: 'error',
          inputsJson: inputsText(event.inputs),
        })
      })

      hub.onreconnected(() => {
        if (isMounted) join().catch((err) => console.error('Failed to rejoin workflow hub:', err))
      })
      hub.onclose(() => {
        if (isMounted) loop.schedule()
      })

      const open = async () => {
        if (!isMounted) return
        try {
          await hub.start()
        } catch (err) {
          console.error('Failed to connect to workflow hub:', err)
          loop.schedule()
          return
        }
        if (isMounted) await join().catch((err) => console.error('Failed to join workflow hub:', err))
      }
      await open()
    }

    connect().catch((err) => console.error('Failed to set up workflow hub:', err))

    return () => {
      isMounted = false
      restartLoop?.cancel()
      if (connection) {
        connection.stop().catch((err) => console.error('Failed to stop workflow hub:', err))
      }
    }
  }, [workflowId, executionId, enabled])

  return { highlights: seen.executionId === executionId ? seen.highlights : NO_HIGHLIGHTS }
}
