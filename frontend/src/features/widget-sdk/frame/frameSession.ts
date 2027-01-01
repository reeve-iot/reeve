import { currentSessionGeneration, isSessionGenerationStale } from '../../../lib/queryClient'
import type { Snapshot, Stop } from '../contract/frame'
import { frameHistory, type FrameHost } from './frameHost'
import { frameMessageSchema } from './messageSchemas'
import type { FrameCapability, FrameMessage, FrameSdkVersion, FrameTheme, HostMessage, WelcomeMessage } from './messages'

export interface FrameSessionOptions {
  widgetId: string
  sdk: FrameSdkVersion
  config: Record<string, unknown>
  theme: FrameTheme
  capabilities: readonly string[]
  boundDeviceIds: readonly string[]
  host: FrameHost
  onMissing: (deviceId: string) => void
  onHeight: (height: number) => void
  onTheme: (theme: FrameTheme) => void
}

export interface FrameSession {
  hello: (port: MessagePort) => void
  loaded: () => void
  setTheme: (theme: FrameTheme) => void
  close: () => void
}

type Watch = Extract<FrameMessage, { type: 'watch' }>
type Act = Extract<FrameMessage, { type: 'act' }>
type Query = Extract<FrameMessage, { type: 'query' }>

interface Connection {
  port: MessagePort
  watches: Map<number, { stop: Stop }>
  warned: boolean
}

type Phase = { state: 'waiting' } | { state: 'open'; connection: Connection; loaded: boolean } | { state: 'closed' }

type Event = { type: 'hello'; port: MessagePort } | { type: 'load' } | { type: 'close' }

type Verdict =
  | { verdict: 'serve'; message: FrameMessage }
  | { verdict: 'refuse'; n: number; reason: string }
  | { verdict: 'drop' }

interface Need {
  n: number
  deviceId: string
  capability: FrameCapability
}

const THEME_BEFORE_WELCOME: FrameTheme = 'light'

function needOf(message: FrameMessage): Need | null {
  switch (message.type) {
    case 'watch':
      return { n: message.n, deviceId: message.ref.id, capability: 'realtime' }
    case 'act':
      return { n: message.n, deviceId: message.action.deviceId, capability: 'action-execute' }
    case 'query':
      return { n: message.n, deviceId: message.question.deviceId, capability: 'history-query' }
    case 'stop':
    case 'log':
    case 'height':
      return null
  }
}

function numberOf(data: unknown): number | null {
  if (typeof data !== 'object' || data === null || !('n' in data)) return null
  return typeof data.n === 'number' && Number.isSafeInteger(data.n) ? data.n : null
}

export function createFrameSession(options: FrameSessionOptions): FrameSession {
  const { widgetId, sdk, config, host } = options
  const bound = new Set(options.boundDeviceIds)
  const capabilities = new Set(options.capabilities)
  const generation = currentSessionGeneration()
  let phase: Phase = { state: 'waiting' }
  let theme = options.theme

  const showTheme = (shown: FrameTheme) => {
    if (sdk === 2) options.onTheme(shown)
  }

  const disconnect = (connection: Connection) => {
    connection.port.onmessage = null
    connection.port.close()
    const watches = [...connection.watches.values()]
    connection.watches.clear()
    for (const watch of watches) watch.stop()
  }

  const connect = (port: MessagePort): Phase => {
    const connection: Connection = { port, watches: new Map(), warned: false }
    const welcome: WelcomeMessage =
      sdk === 2 ? { type: 'reeve:welcome', sdk, config, theme } : { type: 'reeve:welcome', sdk, config }
    port.postMessage(welcome)
    showTheme(theme)
    port.onmessage = (event: MessageEvent) => receive(connection, event.data)
    return { state: 'open', connection, loaded: false }
  }

  const next = (current: Phase, event: Event): Phase => {
    switch (current.state) {
      case 'waiting':
        switch (event.type) {
          case 'hello':
            return connect(event.port)
          case 'load':
            return current
          case 'close':
            return { state: 'closed' }
        }
        break
      case 'open':
        switch (event.type) {
          case 'hello':
            disconnect(current.connection)
            return connect(event.port)
          case 'load':
            if (!current.loaded) return { ...current, loaded: true }
            disconnect(current.connection)
            showTheme(THEME_BEFORE_WELCOME)
            return { state: 'waiting' }
          case 'close':
            disconnect(current.connection)
            return { state: 'closed' }
        }
        break
      case 'closed':
        return current
    }
  }

  const dispatch = (event: Event) => {
    phase = next(phase, isSessionGenerationStale(generation) ? { type: 'close' } : event)
  }

  const serves = (connection: Connection): boolean => {
    if (isSessionGenerationStale(generation)) dispatch({ type: 'close' })
    return phase.state === 'open' && phase.connection === connection
  }

  const send = (connection: Connection, message: HostMessage) => {
    if (serves(connection)) connection.port.postMessage(message)
  }

  const setTheme = (next: FrameTheme) => {
    if (next === theme) return
    theme = next
    if (sdk !== 2 || phase.state !== 'open') return
    send(phase.connection, { type: 'theme', theme })
    showTheme(theme)
  }

  const check = (connection: Connection, data: unknown): Verdict => {
    const parsed = frameMessageSchema.safeParse(data)
    const n = parsed.success ? null : numberOf(data)
    if (!parsed.success) return n === null ? { verdict: 'drop' } : { verdict: 'refuse', n, reason: 'Malformed message' }
    const message = parsed.data
    if (message.type === 'watch' && (message.key === undefined) !== (sdk === 2)) {
      return { verdict: 'refuse', n: message.n, reason: 'Malformed message' }
    }
    const need = needOf(message)
    if (need && sdk === 2 && !capabilities.has(need.capability)) {
      return { verdict: 'refuse', n: need.n, reason: `Capability not declared: ${need.capability}` }
    }
    if (need && !bound.has(need.deviceId)) {
      if (message.type === 'watch') {
        console.warn(
          '[Widget:%s] Subscription denied: Device %s is not bound to this widget.',
          widgetId,
          need.deviceId,
        )
      }
      return { verdict: 'refuse', n: need.n, reason: 'Access denied: Device not bound to widget' }
    }
    if (message.type === 'watch' && connection.watches.has(message.n)) {
      return { verdict: 'refuse', n: message.n, reason: 'Malformed message' }
    }
    return { verdict: 'serve', message }
  }

  const watch = (connection: Connection, { n, ref, key }: Watch) => {
    let stop: Stop = () => {}
    const entry = { stop: () => stop() }
    connection.watches.set(n, entry)
    const report = <T>(snapshot: Snapshot<T>, deliver: () => void) => {
      if (connection.watches.get(n) !== entry || !serves(connection)) return
      if (snapshot.status === 'missing') options.onMissing(ref.id)
      deliver()
    }
    try {
      stop =
        key === undefined
          ? host.watchDevice(ref.id, (snapshot) =>
              report(snapshot, () => send(connection, { type: 'snapshot', n, snapshot })),
            )
          : host.watchValue(ref.id, key, (snapshot) =>
              report(snapshot, () => {
                if (snapshot.status === 'ready') send(connection, { type: 'value', n, value: snapshot.value })
              }),
            )
    } catch (error) {
      connection.watches.delete(n)
      send(connection, { type: 'error', n, message: error instanceof Error ? error.message : 'Subscription failed' })
      return
    }
    if (connection.watches.get(n) !== entry) stop()
  }

  const answer = async (connection: Connection, n: number, ask: () => Promise<unknown>, otherwise: string) => {
    try {
      const result = await ask()
      send(connection, { type: 'result', n, result })
    } catch (error) {
      send(connection, { type: 'error', n, message: error instanceof Error ? error.message : otherwise })
    }
  }

  const act = ({ action }: Act): Promise<unknown> =>
    sdk === 2 ? host.act(action).then(() => undefined) : host.act(action)

  const query = ({ question }: Query): Promise<unknown> =>
    sdk === 2 ? host.query(question).then(frameHistory) : host.query(question)

  const serve = (connection: Connection, message: FrameMessage) => {
    switch (message.type) {
      case 'watch':
        watch(connection, message)
        return
      case 'stop': {
        const watched = connection.watches.get(message.n)
        connection.watches.delete(message.n)
        watched?.stop()
        return
      }
      case 'act':
        void answer(connection, message.n, () => act(message), 'Action failed')
        return
      case 'query':
        void answer(connection, message.n, () => query(message), 'History query failed')
        return
      case 'log':
        console.log('[Widget:%s] %s:', widgetId, message.level, message.message)
        return
      case 'height':
        options.onHeight(message.height)
        return
    }
  }

  const receive = (connection: Connection, data: unknown) => {
    if (!serves(connection)) return
    const verdict = check(connection, data)
    switch (verdict.verdict) {
      case 'serve':
        serve(connection, verdict.message)
        return
      case 'refuse':
        send(connection, { type: 'error', n: verdict.n, message: verdict.reason })
        return
      case 'drop':
        if (!connection.warned) console.warn('[Widget:%s] A message that is not understood was dropped.', widgetId)
        connection.warned = true
        return
    }
  }

  showTheme(THEME_BEFORE_WELCOME)

  return {
    hello: (port) => dispatch({ type: 'hello', port }),
    loaded: () => dispatch({ type: 'load' }),
    setTheme,
    close: () => dispatch({ type: 'close' }),
  }
}
