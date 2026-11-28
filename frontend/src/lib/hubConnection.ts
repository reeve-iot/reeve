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

export interface RestartLoop {
  schedule(): void
  reset(): void
  cancel(): void
}

export function createRestartLoop(restart: () => void): RestartLoop {
  let timer: ReturnType<typeof setTimeout> | null = null
  let attempt = 0
  let cancelled = false
  return {
    schedule() {
      if (cancelled || timer !== null) {
        return
      }
      const delay = Math.min(2_000 * 2 ** attempt, 30_000)
      attempt += 1
      timer = setTimeout(() => {
        timer = null
        restart()
      }, delay)
    },
    reset() {
      attempt = 0
    },
    cancel() {
      cancelled = true
      if (timer !== null) {
        clearTimeout(timer)
        timer = null
      }
    },
  }
}
