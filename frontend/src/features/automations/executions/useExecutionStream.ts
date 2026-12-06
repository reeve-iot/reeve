import { useEffect, useState } from 'react'
import * as signalR from '@microsoft/signalr'
import { createRestartLoop, hubConnectionBuilder, stopOnClusterRefusal, type RestartLoop } from '../../../lib/hubConnection'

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

export function useExecutionStream(workflowId: string | undefined, enabled: boolean = true) {
  const [highlights, setHighlights] = useState<RuntimeHighlight[]>([])

  useEffect(() => {
    if (!enabled || !workflowId) return

    let connection: signalR.HubConnection | null = null
    let restartLoop: RestartLoop | null = null
    let isMounted = true

    const connect = async () => {
      const hub = hubConnectionBuilder('/hubs/workflows')
        .withAutomaticReconnect([0, 1000, 2000, 5000, 10000])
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
        if (!isMounted) return
        setHighlights(prev => {
          const filtered = prev.filter(h => h.nodeId !== event.nodeId)
          return [...filtered, {
            nodeId: event.nodeId,
            status: 'running',
            inputsJson: event.inputs ? JSON.stringify(event.inputs, null, 2) : null
          }]
        })
      })

      hub.on('NodeCompleted', (event: NodeCompletedEvent) => {
        if (!isMounted) return
        setHighlights(prev => {
          const filtered = prev.filter(h => h.nodeId !== event.nodeId)
          return [...filtered, {
            nodeId: event.nodeId,
            status: 'success',
            inputsJson: event.inputs ? JSON.stringify(event.inputs, null, 2) : null,
            outputsJson: event.outputs ? JSON.stringify(event.outputs, null, 2) : null
          }]
        })
      })

      hub.on('NodeFailed', (event: NodeFailedEvent) => {
        if (!isMounted) return
        setHighlights(prev => {
          const filtered = prev.filter(h => h.nodeId !== event.nodeId)
          return [...filtered, {
            nodeId: event.nodeId,
            status: 'error',
            inputsJson: event.inputs ? JSON.stringify(event.inputs, null, 2) : null
          }]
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
        loop.reset()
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
  }, [workflowId, enabled])

  return { highlights, setHighlights }
}
