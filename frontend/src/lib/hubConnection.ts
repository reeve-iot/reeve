import { HttpTransportType, HubConnectionBuilder, type HubConnection } from '@microsoft/signalr'
import { resolveHubUrl } from './env'

export function hubConnectionBuilder(path: string): HubConnectionBuilder {
  return new HubConnectionBuilder().withUrl(resolveHubUrl(path), {
    skipNegotiation: true,
    transport: HttpTransportType.WebSockets,
  })
}

const CLUSTER_REFUSAL_CODE = /\b(?:replica_not_serving|replica_fenced|replica_behind|write_refused)\b/

export function isClusterRefusal(error: unknown): boolean {
  const message = error instanceof Error ? error.message : typeof error === 'string' ? error : ''
  return CLUSTER_REFUSAL_CODE.test(message)
}

export function isHubWriteUnconfirmed(error: unknown): boolean {
  return error instanceof Error && /\bwrite_unconfirmed\b/.test(error.message)
}

export function stopOnClusterRefusal(connection: HubConnection, error: unknown): void {
  if (isClusterRefusal(error)) {
    void connection.stop().catch(() => undefined)
  }
}

export const IMMEDIATE_RECONNECT = [0]

const RESTART_INTERVAL_MS = 5_000
const RESTART_SPREAD_MS = 1_000

export interface RestartLoop {
  schedule(): void
  cancel(): void
}

export function createRestartLoop(restart: () => void): RestartLoop {
  let timer: ReturnType<typeof setTimeout> | null = null
  let cancelled = false

  const disarm = () => {
    if (timer === null) return
    clearTimeout(timer)
    timer = null
    window.removeEventListener('online', restartNow)
  }
  const restartNow = () => {
    disarm()
    restart()
  }

  return {
    schedule() {
      if (cancelled || timer !== null) {
        return
      }
      timer = setTimeout(restartNow, RESTART_INTERVAL_MS + Math.random() * RESTART_SPREAD_MS)
      window.addEventListener('online', restartNow)
    },
    cancel() {
      cancelled = true
      disarm()
    },
  }
}
