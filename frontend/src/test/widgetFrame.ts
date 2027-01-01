import { vi } from 'vitest'
import type { DeviceView, Snapshot } from '../features/widget-sdk/contract/frame'
import type { FrameHost } from '../features/widget-sdk/frame/frameHost'
import type { HostAnswer, HostMessage, WelcomeMessage } from '../features/widget-sdk/frame/messages'

export function guid(index: number): string {
  return `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`
}

export function fakeHost() {
  const watches: {
    deviceId: string
    key: string | undefined
    push: (snapshot: Snapshot<unknown>) => void
    stopped: boolean
  }[] = []
  const open = (deviceId: string, key: string | undefined, push: unknown) => {
    const watch = { deviceId, key, push: push as (snapshot: Snapshot<unknown>) => void, stopped: false }
    watches.push(watch)
    return () => {
      watch.stopped = true
    }
  }
  const host = {
    watchDevice: vi.fn((id: string, listener: (snapshot: Snapshot<DeviceView>) => void) =>
      open(id, undefined, listener),
    ),
    watchValue: vi.fn((id: string, key: string, listener: (snapshot: Snapshot<unknown>) => void) =>
      open(id, key, listener),
    ),
    query: vi.fn<FrameHost['query']>().mockResolvedValue({
      fromUtc: '2026-06-01T00:00:00Z',
      toUtc: '2026-06-02T00:00:00Z',
      telemetry: [],
      stateEvents: [],
    }),
    act: vi.fn<FrameHost['act']>().mockResolvedValue({ status: 'Accepted' }),
  }
  return { host, watches }
}

export function frameChannel() {
  const { port1, port2: hostPort } = new MessageChannel()
  const posted = vi.spyOn(hostPort, 'postMessage')
  return { hostPort, posted, frame: openedPort(port1) }
}

export function sayHello(source: Window | null, { origin = 'null', data = { type: 'reeve:hello' } as unknown } = {}) {
  const channel = frameChannel()
  window.dispatchEvent(new MessageEvent('message', { source, origin, data, ports: [channel.hostPort] }))
  return channel
}

export function openedPort(port: MessagePort) {
  const received: HostMessage[] = []
  let welcomed: (welcome: WelcomeMessage) => void = () => {}
  let first = true
  const welcome = new Promise<WelcomeMessage>((resolve) => (welcomed = resolve))
  port.onmessage = (event: MessageEvent) => {
    if (first) welcomed(event.data as WelcomeMessage)
    else received.push(event.data as HostMessage)
    first = false
  }
  const closed = new Promise<void>((resolve) => port.addEventListener('close', () => resolve()))
  const answers = () => received.filter((message): message is HostAnswer => message.type !== 'theme')
  const answerTo = async (n: number) => {
    await vi.waitFor(() => {
      if (!answers().some((message) => message.n === n)) throw new Error(`No answer to ${n}`)
    })
    return answers().filter((message) => message.n === n)
  }
  let probe = 1_000_000
  const settled = async () => {
    const n = probe++
    port.postMessage({ type: 'watch', n, ref: { kind: 'device', id: 'not-bound' } })
    await answerTo(n)
    return answers().filter((message) => message.n < 1_000_000)
  }
  return {
    welcome,
    port,
    received,
    closed,
    answers,
    answerTo,
    settled,
    send: (message: unknown) => port.postMessage(message),
  }
}
