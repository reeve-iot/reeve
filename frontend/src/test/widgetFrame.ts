import { vi } from 'vitest'
import type { DeviceView, Snapshot } from '../features/widget-sdk/contract/frame'
import type { FrameHost } from '../features/widget-sdk/frame/frameHost'
import type { HostMessage, WelcomeMessage } from '../features/widget-sdk/frame/messages'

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
    query: vi.fn<FrameHost['query']>(async () => ({
      fromUtc: '2026-06-01T00:00:00Z',
      toUtc: '2026-06-02T00:00:00Z',
      telemetry: [],
      stateEvents: [],
    })),
    act: vi.fn<FrameHost['act']>(async () => ({ status: 'Accepted' })),
  }
  return { host, watches }
}

export function frameTarget() {
  const postMessage = vi.fn()
  return { target: { postMessage } as unknown as Window, postMessage }
}

export function openedPort(postMessage: ReturnType<typeof vi.fn>, call = postMessage.mock.calls.length - 1) {
  const [welcome, origin, transfer] = postMessage.mock.calls[call] as [WelcomeMessage, string, MessagePort[]]
  const [port] = transfer
  const received: HostMessage[] = []
  port.onmessage = (event: MessageEvent) => received.push(event.data as HostMessage)
  const closed = new Promise<void>((resolve) => port.addEventListener('close', () => resolve()))
  const answerTo = async (n: number) => {
    await vi.waitFor(() => {
      if (!received.some((message) => message.n === n)) throw new Error(`No answer to ${n}`)
    })
    return received.filter((message) => message.n === n)
  }
  let probe = 1_000_000
  const settled = async () => {
    const n = probe++
    port.postMessage({ type: 'watch', n, ref: { kind: 'device', id: 'not-bound' } })
    await answerTo(n)
    return received.filter((message) => message.n < 1_000_000)
  }
  return {
    welcome,
    origin,
    port,
    received,
    closed,
    answerTo,
    settled,
    send: (message: unknown) => port.postMessage(message),
  }
}
