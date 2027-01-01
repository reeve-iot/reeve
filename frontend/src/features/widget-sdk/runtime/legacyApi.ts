import type { HistoryQuestion } from '../frame/messages'
import { logLine, type Connection } from './connect'

type Callback = (value: unknown) => void

interface Subscription {
  callbacks: Callback[]
  delivered: { value: unknown } | null
}

const DECLARES_VERSION_2 = 'This widget declares "minSdkVersion" in the manifest: use window.reeve.connect()'

function commandValues(action: string, params: unknown): Record<string, unknown> {
  if (params !== null && typeof params === 'object' && !Array.isArray(params)) {
    const map = params as Record<string, unknown>
    return Object.keys(map).length > 0 ? map : { [action]: true }
  }
  return { [action]: params ?? true }
}

function historyRange(range: unknown): HistoryQuestion['range'] {
  if (range === null || typeof range !== 'object') return undefined
  const { fromUtc, toUtc, limit } = range as Record<string, unknown>
  const window: NonNullable<HistoryQuestion['range']> = {}
  if (typeof fromUtc === 'string') window.fromUtc = fromUtc
  if (typeof toUtc === 'string') window.toUtc = toUtc
  if (Number.isInteger(limit) && (limit as number) > 0) window.limit = limit as number
  return Object.keys(window).length > 0 ? window : undefined
}

export function legacyApi(connection: Promise<Connection>) {
  const subscriptions = new Map<string, Subscription>()
  let configured: ((config: Record<string, unknown>) => void) | null = null

  const version1 = () =>
    connection.then((opened) => (opened.sdk === 1 ? opened : Promise.reject(new Error(DECLARES_VERSION_2))))

  const run = (use: (opened: Connection) => void) => {
    void version1().then(use, (refusal: Error) => console.warn(refusal.message))
  }

  const open = (opened: Connection, deviceId: string, key: string): Subscription => {
    const subscription: Subscription = { callbacks: [], delivered: null }
    opened.watch(
      (n) => ({ type: 'watch', n, ref: { kind: 'device', id: deviceId }, key }),
      (answer) => {
        if (answer.type !== 'value') return
        subscription.delivered = { value: answer.value }
        for (const callback of subscription.callbacks) callback(answer.value)
      },
    )
    return subscription
  }

  return {
    onConfig(callback: (config: Record<string, unknown>) => void) {
      configured = callback
      run((opened) => configured?.(structuredClone(opened.config)))
    },
    subscribe(deviceId: string, capability: string, callback: Callback) {
      run((opened) => {
        const id = `${deviceId}:${capability}`
        const subscription = subscriptions.get(id) ?? open(opened, deviceId, String(capability))
        subscriptions.set(id, subscription)
        subscription.callbacks.push(callback)
        if (subscription.delivered) callback(subscription.delivered.value)
      })
    },
    callAction(deviceId: string, action: string, params?: unknown): Promise<unknown> {
      return version1().then((opened) =>
        opened.ask((n) => ({
          type: 'act',
          n,
          action: { kind: 'deviceCommand', deviceId, form: 'byValue', values: commandValues(action, params) },
        })),
      )
    },
    queryHistory(deviceId: string, capability?: string, range?: unknown): Promise<unknown> {
      return version1().then((opened) =>
        opened.ask((n) => ({
          type: 'query',
          n,
          question: { kind: 'history', deviceId, key: capability ?? undefined, range: historyRange(range) },
        })),
      )
    },
    log(level: string, message: unknown) {
      run((opened) => logLine(opened, level, message))
    },
  }
}
