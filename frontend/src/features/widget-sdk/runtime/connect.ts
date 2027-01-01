import type { LogLevel, Stop } from '../contract/sdk'
import type { FrameMessage, FrameTheme, HostAnswer, HostMessage, WelcomeMessage } from '../frame/messages'

export interface Connection {
  sdk: WelcomeMessage['sdk']
  config: Record<string, unknown>
  ask: (message: (n: number) => FrameMessage) => Promise<unknown>
  watch: (message: (n: number) => FrameMessage, listener: (answer: HostAnswer) => void) => Stop
  tell: (message: FrameMessage) => void
}

const LOG_LEVELS: readonly string[] = ['debug', 'info', 'warn', 'error'] satisfies LogLevel[]

function reasonOf(error: unknown): string {
  return error instanceof Error ? error.message : String(error)
}

function connectionOver(
  port: MessagePort,
  { sdk, config }: WelcomeMessage,
  showTheme: (theme: FrameTheme) => void,
): Connection {
  const asked = new Map<number, { resolve: (result: unknown) => void; reject: (reason: string) => void }>()
  const watched = new Map<number, (answer: HostAnswer) => void>()
  let last = 0

  port.onmessage = (event: MessageEvent) => {
    const answer = event.data as HostMessage
    if (answer.type === 'theme') {
      showTheme(answer.theme)
      return
    }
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
        const question = { resolve, reject }
        asked.set(n, question)
        try {
          port.postMessage(message(n))
        } catch (error) {
          asked.delete(n)
          question.reject(reasonOf(error))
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
  const showTheme = (theme: FrameTheme) => {
    scope.document.documentElement.style.colorScheme = theme
  }
  return new Promise((resolve) => {
    const { port1, port2 } = new MessageChannel()
    port1.onmessage = (event: MessageEvent) => {
      const welcome = event.data as WelcomeMessage
      if (welcome.sdk === 2) showTheme(welcome.theme)
      resolve(connectionOver(port1, welcome, showTheme))
    }
    scope.parent.postMessage({ type: 'reeve:hello' }, scope.location.origin, [port2])
  })
}

export function logLine(connection: Connection, level: unknown, message: unknown): void {
  const known = typeof level === 'string' && LOG_LEVELS.includes(level) ? (level as LogLevel) : 'info'
  connection.tell({ type: 'log', level: known, message })
}
