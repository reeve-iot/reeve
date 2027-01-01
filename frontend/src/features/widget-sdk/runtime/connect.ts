import type { LogLevel, Stop } from '../contract/sdk'
import type { FrameMessage, HostMessage, WelcomeMessage } from '../frame/messages'

export interface Connection {
  sdk: WelcomeMessage['sdk']
  config: Record<string, unknown>
  ask: (message: (n: number) => FrameMessage) => Promise<unknown>
  watch: (message: (n: number) => FrameMessage, listener: (answer: HostMessage) => void) => Stop
  tell: (message: FrameMessage) => void
}

const LOG_LEVELS: readonly string[] = ['debug', 'info', 'warn', 'error'] satisfies LogLevel[]

function reasonOf(error: unknown): string {
  return error instanceof Error ? error.message : String(error)
}

function connectionOver(port: MessagePort, { sdk, config }: WelcomeMessage): Connection {
  const asked = new Map<number, { resolve: (result: unknown) => void; reject: (reason: string) => void }>()
  const watched = new Map<number, (answer: HostMessage) => void>()
  let last = 0

  port.onmessage = (event: MessageEvent) => {
    const answer = event.data as HostMessage
    const question = asked.get(answer.n)
    if (question) {
      asked.delete(answer.n)
      if (answer.type === 'result') question.resolve(answer.result)
      else if (answer.type === 'error') question.reject(answer.message)
      return
    }
    const listener = watched.get(answer.n)
    if (answer.type === 'error') watched.delete(answer.n)
    listener?.(answer)
  }

  return {
    sdk,
    config,
    ask: (message) =>
      new Promise((resolve, reject) => {
        const n = ++last
        asked.set(n, { resolve, reject })
        try {
          port.postMessage(message(n))
        } catch (error) {
          asked.delete(n)
          reject(reasonOf(error))
        }
      }),
    watch: (message, listener) => {
      const n = ++last
      watched.set(n, listener)
      port.postMessage(message(n))
      return () => {
        if (watched.delete(n)) port.postMessage({ type: 'stop', n } satisfies FrameMessage)
      }
    },
    tell: (message) => {
      try {
        port.postMessage(message)
      } catch (error) {
        console.warn(reasonOf(error))
      }
    },
  }
}

export function connectToHost(scope: Window): Promise<Connection> {
  return new Promise((resolve) => {
    const receive = (event: MessageEvent) => {
      const welcome = event.data as WelcomeMessage | null
      const [port] = event.ports
      if (event.source !== scope.parent || welcome?.type !== 'reeve:welcome' || !port) return
      scope.removeEventListener('message', receive)
      resolve(connectionOver(port, welcome))
    }
    scope.addEventListener('message', receive)
    scope.parent.postMessage({ type: 'reeve:hello' }, '*')
  })
}

export function logLine(connection: Connection, level: unknown, message: unknown): void {
  const known = typeof level === 'string' && LOG_LEVELS.includes(level) ? (level as LogLevel) : 'info'
  connection.tell({ type: 'log', level: known, message })
}
