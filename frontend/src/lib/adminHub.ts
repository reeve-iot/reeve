import { HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'
import { createRestartLoop, hubConnectionBuilder, IMMEDIATE_RECONNECT, type RestartLoop } from './hubConnection'

type EventHandler = (payload: unknown) => void

export type AdminHubConnect = { readonly firstStart: boolean }
type ConnectedHandler = (connect: AdminHubConnect) => void

interface Subscriber {
  readonly methods: readonly string[]
  readonly onEvent: EventHandler
  readonly onConnected?: ConnectedHandler
}

let connection: HubConnection | null = null
let restartLoop: RestartLoop | null = null
let starting: Promise<void> | null = null
let startedBefore = false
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
  for (const subscriber of subscribers) {
    subscriber.onConnected?.(connect)
  }
}

function start() {
  const target = connection
  if (!target || starting || target.state !== HubConnectionState.Disconnected) {
    return
  }
  const firstStart = !startedBefore
  startedBefore = true
  starting = target.start().then(
    () => {
      starting = null
      if (connection === target) {
        announceConnected({ firstStart })
      }
    },
    () => {
      starting = null
      if (connection === target) {
        restartLoop?.schedule()
      }
    },
  )
}

function ensureConnection(): HubConnection {
  if (connection) {
    return connection
  }
  const built = hubConnectionBuilder('/hubs/admin')
    .withAutomaticReconnect(IMMEDIATE_RECONNECT)
    .configureLogging(LogLevel.Warning)
    .build()
  connection = built
  restartLoop = createRestartLoop(start)
  built.onreconnected(() => {
    if (connection === built) {
      announceConnected({ firstStart: false })
    }
  })
  built.onclose(() => {
    if (connection === built) {
      restartLoop?.schedule()
    }
  })
  return built
}

function teardown() {
  const target = connection
  connection = null
  starting = null
  registeredMethods.clear()
  startedBefore = false
  restartLoop?.cancel()
  restartLoop = null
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
