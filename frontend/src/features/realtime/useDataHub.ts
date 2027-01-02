import { useEffect } from 'react'
import { HubConnectionState, LogLevel } from '@microsoft/signalr'
import type { AutomationNotificationEvent } from '../../contracts/generated/automations'
import { createRestartLoop, hubConnectionBuilder, IMMEDIATE_RECONNECT } from '../../lib/hubConnection'
import { queryClient } from '../../lib/queryClient'
import { api } from '../../lib/http'
import { useAuthStore } from '../auth/authStore'
import { attachDeviceValues } from '../devices/deviceValues'
import {
  noteRealtimeConnected,
  noteRealtimeLost,
  noteRealtimeUpToDate,
  resetRealtimeConnection,
} from '../devices/realtimeConnectionStore'
import { forgetHelperValues, receiveHelperValue, refreshHelpersReadBefore } from '../helpers/helperRealtime'
import { followChanges } from './followChanges'

async function probeSession(): Promise<void> {
  try {
    await api.get('/api/auth/me')
  } catch {
  }
}

export type AutomationNotification = AutomationNotificationEvent

type SignalRDiagnosticWindow = Window & {
  signalrConnected?: boolean
  __signalrDiag?: Record<string, unknown>
}

function updateSignalRDiagnostics(patch: Record<string, unknown>) {
  if (typeof window === 'undefined') return

  const diagnosticsWindow = window as SignalRDiagnosticWindow
  const current = diagnosticsWindow.__signalrDiag ?? {}
  diagnosticsWindow.__signalrDiag = {
    ...current,
    ...patch,
    updatedAtUtc: new Date().toISOString(),
  }
}

export function useDataHub() {
  const userId = useAuthStore((state) => state.user?.id)

  useEffect(() => {
    if (!userId) {
      return undefined
    }

    const connection = hubConnectionBuilder('/hubs/devices')
      .withAutomaticReconnect(IMMEDIATE_RECONNECT)
      .configureLogging(LogLevel.Information)
      .build()

    const values = attachDeviceValues(connection, updateSignalRDiagnostics)
    const changes = followChanges(connection, queryClient)
    connection.on('HelperValueChanged', (payload: unknown) => receiveHelperValue(queryClient, payload))
    const mountedAt = Date.now()
    connection.on('notification', (event: AutomationNotification) => {
      const domEvent = new CustomEvent<AutomationNotification>('reeve:notification', { detail: event })
      window.dispatchEvent(domEvent)
    })

    let disposed = false
    const noteReconnected = () => {
      window.dispatchEvent(new Event('reeve:realtime-reconnected'))
      void changes.readEverythingAgain().then(() => {
        if (!disposed) noteRealtimeUpToDate()
      })
    }

    const noteHubConnected = () => {
      noteRealtimeConnected()
      values.forgetAvailabilityStamps()
      forgetHelperValues()
    }

    const restartLoop = createRestartLoop(() => {
      void startConnection({ restart: true })
    })

    const startConnection = async ({ restart }: { restart: boolean }) => {
      updateSignalRDiagnostics({ phase: 'starting' })
      if (restart) {
        await probeSession()
        if (disposed) {
          return
        }
      }
      try {
        await connection.start()
        if (typeof window !== 'undefined') {
          ;(window as SignalRDiagnosticWindow).signalrConnected = true
        }
        updateSignalRDiagnostics({
          phase: 'connected',
          lastError: null,
        })
        if (disposed && connection.state !== HubConnectionState.Disconnected) {
          await connection.stop()
          return
        }
        noteHubConnected()
        if (restart) {
          noteReconnected()
        } else {
          values.readDeviceDetailsAgain()
          refreshHelpersReadBefore(queryClient, mountedAt)
          noteRealtimeUpToDate()
        }
      } catch (error) {
        if (disposed) {
          return
        }

        const message = error instanceof Error ? error.message : String(error)
        console.error('SignalR connection error:', message)
        updateSignalRDiagnostics({ phase: 'start-failed', lastError: message })
        restartLoop.schedule()
      }
    }

    connection.onreconnecting((error) => {
      console.warn('SignalR reconnecting:', error?.message)
      noteRealtimeLost()
      void probeSession()
      if (typeof window !== 'undefined') {
        ;(window as SignalRDiagnosticWindow).signalrConnected = false
      }
      updateSignalRDiagnostics({
        phase: 'reconnecting',
        lastError: error?.message ?? null,
      })
    })

    connection.onreconnected(() => {
      if (typeof window !== 'undefined') {
        ;(window as SignalRDiagnosticWindow).signalrConnected = true
      }
      updateSignalRDiagnostics({
        phase: 'reconnected',
        lastError: null,
      })
      noteHubConnected()
      noteReconnected()
    })

    connection.onclose((error) => {
      if (!disposed) noteRealtimeLost()
      if (typeof window !== 'undefined') {
        ;(window as SignalRDiagnosticWindow).signalrConnected = false
      }
      updateSignalRDiagnostics({
        phase: 'closed',
        lastError: error?.message ?? null,
      })
      if (error) {
        console.error('SignalR connection closed with error:', error.message)
      }
      restartLoop.schedule()
    })

    noteRealtimeLost()
    void startConnection({ restart: false })

    return () => {
      disposed = true
      restartLoop.cancel()
      resetRealtimeConnection()
      changes.dispose()
      forgetHelperValues()
      if (connection.state !== HubConnectionState.Disconnected) {
        void connection.stop().catch(() => undefined)
      }
    }
  }, [userId])
}
