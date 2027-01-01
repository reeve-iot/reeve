import { vi } from 'vitest'
import type { DeviceView } from '../features/widget-sdk/contract/refs'
import type { Snapshot } from '../features/widget-sdk/contract/sdk'
import type { FrameHost } from '../features/widget-sdk/frame/frameHost'
import type { FrameSdkVersion, HostMessage, WelcomeMessage } from '../features/widget-sdk/frame/messages'

export function guid(index: number): string {
  return `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`
}

export function fakeHost() {
  const watches: {
    deviceId: string
    key: string | undefined
    sdk: FrameSdkVersion | undefined
    push: (snapshot: Snapshot<unknown>) => void
    stopped: boolean
  }[] = []
  const open = (deviceId: string, key: string | undefined, sdk: FrameSdkVersion | undefined, push: unknown) => {
    const watch = { deviceId, key, sdk, push: push as (snapshot: Snapshot<unknown>) => void, stopped: false }
    watches.push(watch)
    return () => {
      watch.stopped = true
    }
  }
  const host = {
    watchDevice: vi.fn((id: string, listener: (snapshot: Snapshot<DeviceView>) => void) =>
      open(id, undefined, undefined, listener),
    ),
    watchValue: vi.fn((id: string, key: string, sdk: FrameSdkVersion, listener: (snapshot: Snapshot<unknown>) => void) =>
      open(id, key, sdk, listener),
    ),
    query: vi.fn<FrameHost['query']>(async () => ({ telemetry: [] })),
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
