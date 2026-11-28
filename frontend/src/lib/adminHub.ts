import { HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'
import { hubConnectionBuilder } from './hubConnection'

type EventHandler = (payload: unknown) => void

export type AdminHubConnect = { readonly firstStart: boolean }
type ConnectedHandler = (connect: AdminHubConnect) => void

interface Subscriber {
  readonly methods: readonly string[]
  readonly onEvent: EventHandler
  readonly onConnected?: ConnectedHandler
}

let connection: HubConnection | null = null
let restartTimer: ReturnType<typeof setTimeout> | null = null
let starting: Promise<void> | null = null
let restartAttempt = 0
let connectedOnce = false
const subscribers = new Set<Subscriber>()
const registeredMethods = new Set<string>()

function dispatch(method: string, payload: unknown) {
  for (const subscriber of subscribers) {
    if (subscriber.methods.includes(method)) {
      subscriber.onEvent(payload)
    }
  }
}

function registerMethod(target: HubConnection, method: string) {
  if (registeredMethods.has(method)) {
    return
  }
  registeredMethods.add(method)
  target.on(method, (payload: unknown) => dispatch(method, payload))
}

function announceConnected(connect: AdminHubConnect) {
  connectedOnce = true
  for (const subscriber of subscribers) {
    subscriber.onConnected?.(connect)
  }
}

function scheduleRestart() {
  if (restartTimer !== null || subscribers.size === 0) {
    return
  }
  const delay = Math.min(2_000 * 2 ** restartAttempt, 30_000)
  restartAttempt += 1
  restartTimer = setTimeout(() => {
    restartTimer = null
    start()
  }, delay)
}

function start() {
  const target = connection
  if (!target || starting || target.state !== HubConnectionState.Disconnected) {
    return
  }
  const firstStart = !connectedOnce && restartAttempt === 0
  starting = target.start().then(
    () => {
      starting = null
      restartAttempt = 0
      if (connection === target) {
        announceConnected({ firstStart })
      }
    },
    () => {
      starting = null
      if (connection === target) {
        scheduleRestart()
      }
    },
  )
}

function ensureConnection(): HubConnection {
  if (connection) {
    return connection
  }
  const built = hubConnectionBuilder('/hubs/admin')
    .withAutomaticReconnect([0, 1000, 2000, 5000, 10000])
    .configureLogging(LogLevel.Warning)
    .build()
  connection = built
  built.onreconnected(() => {
    if (connection === built) {
      announceConnected({ firstStart: false })
    }
  })
  built.onclose(() => {
    if (connection === built) {
      scheduleRestart()
    }
  })
  return built
}

function teardown() {
  const target = connection
  connection = null
  starting = null
  registeredMethods.clear()
  restartAttempt = 0
  connectedOnce = false
  if (restartTimer !== null) {
    clearTimeout(restartTimer)
    restartTimer = null
  }
  if (target && target.state !== HubConnectionState.Disconnected) {
    void target.stop().catch(() => undefined)
  }
}

export function subscribeToAdminHub(
  methods: readonly string[],
  onEvent: EventHandler,
  onConnected?: ConnectedHandler,
): () => void {
  const subscriber: Subscriber = { methods, onEvent, onConnected }
  subscribers.add(subscriber)

  const target = ensureConnection()
  for (const method of methods) {
    registerMethod(target, method)
  }
  if (target.state === HubConnectionState.Connected) {
    onConnected?.({ firstStart: false })
  } else {
    start()
  }

  return () => {
    subscribers.delete(subscriber)
    if (subscribers.size === 0) {
      teardown()
    }
  }
}
