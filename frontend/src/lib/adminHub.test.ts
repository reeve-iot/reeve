import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { subscribeToAdminHub } from './adminHub'

type MockConn = {
  on: ReturnType<typeof vi.fn>
  start: ReturnType<typeof vi.fn>
  stop: ReturnType<typeof vi.fn>
  onreconnected: ReturnType<typeof vi.fn>
  onclose: ReturnType<typeof vi.fn>
  state: string
}

function getLastConn(): MockConn {
  return (globalThis as Record<string, unknown>).__lastSignalRConn as MockConn
}

async function flushAsync() {
  for (let i = 0; i < 5; i++) {
    await Promise.resolve()
  }
}

function fire(conn: MockConn, method: string, payload: unknown = {}) {
  const handler = conn.on.mock.calls.find((call) => call[0] === method)?.[1] as
    | ((payload: unknown) => void)
    | undefined
  expect(handler).toBeDefined()
  handler!(payload)
}

describe('adminHub — shared connection', () => {
  const releases: Array<() => void> = []

  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
  })

  afterEach(() => {
    while (releases.length > 0) {
      releases.pop()!()
    }
    vi.restoreAllMocks()
  })

  function subscribe(...args: Parameters<typeof subscribeToAdminHub>) {
    const release = subscribeToAdminHub(...args)
    releases.push(release)
    return release
  }

  it('builds one connection for several subscribers', async () => {
    subscribe(['AlertsChanged'], () => {})
    const first = getLastConn()

    subscribe(['WorkloadStatusChanged'], () => {})
    await flushAsync()

    expect(getLastConn()).toBe(first)
    expect(first.start).toHaveBeenCalledTimes(1)
  })

  it('routes a push only to the subscribers that asked for that method', async () => {
    const alerts = vi.fn()
    const workloads = vi.fn()
    subscribe(['AlertsChanged'], alerts)
    subscribe(['WorkloadStatusChanged'], workloads)
    await flushAsync()

    fire(getLastConn(), 'AlertsChanged')

    expect(alerts).toHaveBeenCalledTimes(1)
    expect(workloads).not.toHaveBeenCalled()
  })

  it('listens for every method the server sends, so none is unknown to a page that does not use it', async () => {
    subscribe(['AlertsChanged'], () => {})
    await flushAsync()

    const registered = getLastConn().on.mock.calls.map((call) => call[0])

    expect(registered).toEqual(['WorkloadStatusChanged', 'AlertsChanged', 'HelperValueChanged'])
  })

  it('tells subscribers when the connection comes up so they can re-read what they missed', async () => {
    const onConnected = vi.fn()
    subscribe(['AlertsChanged'], () => {}, onConnected)
    await flushAsync()

    expect(onConnected).toHaveBeenCalledWith({ firstStart: true })
  })

  it('re-announces on a reconnect, which is the only catch-up left once polling is gone', async () => {
    const onConnected = vi.fn()
    subscribe(['AlertsChanged'], () => {}, onConnected)
    await flushAsync()
    onConnected.mockClear()

    const conn = getLastConn()
    const handler = conn.onreconnected.mock.calls[0][0] as () => void
    handler()

    expect(onConnected).toHaveBeenCalledTimes(1)
    expect(onConnected).toHaveBeenCalledWith({ firstStart: false })
  })

  it('does not call a restart after a lost connection a first start', async () => {
    vi.useFakeTimers()
    try {
      const onConnected = vi.fn()
      subscribe(['AlertsChanged'], () => {}, onConnected)
      await flushAsync()
      onConnected.mockClear()

      const conn = getLastConn()
      const onclose = conn.onclose.mock.calls[0][0] as () => void
      onclose()
      await vi.advanceTimersByTimeAsync(30_000)

      expect(conn.start).toHaveBeenCalledTimes(2)
      expect(onConnected).toHaveBeenCalledExactlyOnceWith({ firstStart: false })
    } finally {
      vi.useRealTimers()
    }
  })

  it('starts again at once when the browser is back online', async () => {
    subscribe(['AlertsChanged'], () => {})
    await flushAsync()
    const conn = getLastConn()
    const onclose = conn.onclose.mock.calls[0][0] as () => void
    onclose()
    expect(conn.start).toHaveBeenCalledTimes(1)

    window.dispatchEvent(new Event('online'))

    expect(conn.start).toHaveBeenCalledTimes(2)
  })

  it('tells a subscriber joining a live connection that this is not a first start', async () => {
    subscribe(['AlertsChanged'], () => {})
    await flushAsync()
    getLastConn().state = 'Connected'
    const onConnected = vi.fn()

    subscribe(['WorkloadStatusChanged'], () => {}, onConnected)

    expect(onConnected).toHaveBeenCalledExactlyOnceWith({ firstStart: false })
  })

  it('stops the connection once the last subscriber releases it', async () => {
    const release = subscribe(['AlertsChanged'], () => {})
    const other = subscribe(['WorkloadStatusChanged'], () => {})
    await flushAsync()

    const conn = getLastConn()
    conn.state = 'Connected'

    release()
    expect(conn.stop).not.toHaveBeenCalled()

    other()
    expect(conn.stop).toHaveBeenCalled()
  })
})
