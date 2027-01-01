import { QueryClient, QueryObserver } from '@tanstack/react-query'
import type { HubConnection } from '@microsoft/signalr'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { changedBy } from '../../lib/changedBy'
import { useAuthStore } from '../auth/authStore'
import { followChanges } from './followChanges'

const DEVICE = '11111111-1111-1111-1111-111111111111'
const OTHER = '22222222-2222-2222-2222-222222222222'
const ME = '33333333-3333-3333-3333-333333333333'

function setUp() {
  const handlers = new Map<string, (payload?: unknown) => void>()
  const connection = { on: (name: string, handler: (payload?: unknown) => void) => handlers.set(name, handler) }
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
  const follower = followChanges(connection as unknown as HubConnection, client)
  const watch = (key: readonly unknown[], read: () => Promise<unknown> = async () => 'read') => {
    const queryFn = vi.fn(read)
    const unsubscribe = new QueryObserver(client, { queryKey: key, queryFn }).subscribe(() => undefined)
    return { queryFn, unsubscribe }
  }
  return { client, follower, watch, send: (name: string, payload?: unknown) => handlers.get(name)?.(payload) }
}

const me = { id: ME, userName: 'anna', permissions: [] }

beforeEach(() => {
  vi.useFakeTimers()
  useAuthStore.setState({ status: 'authenticated', user: me as never })
  vi.spyOn(apiClient.auth, 'me').mockResolvedValue(me as never)
})

afterEach(() => {
  vi.useRealTimers()
  vi.restoreAllMocks()
})

describe('what changed', () => {
  it('collects for 100 ms, then reads the matching queries on screen and marks the others stale', async () => {
    const hub = setUp()
    const rooms = hub.watch(changedBy(['rooms'], 'Room'))
    const scenes = hub.watch(changedBy(['scenes'], 'Scene'))
    const closed = hub.watch(changedBy(['room-picker'], 'Room'))
    await vi.advanceTimersByTimeAsync(0)
    closed.unsubscribe()

    hub.send('changed', { kind: 'Room' })
    hub.send('changed', { kind: 'Room' })
    await vi.advanceTimersByTimeAsync(99)
    expect(rooms.queryFn).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(1)

    expect(rooms.queryFn).toHaveBeenCalledTimes(2)
    expect(scenes.queryFn).toHaveBeenCalledTimes(1)
    expect(closed.queryFn).toHaveBeenCalledTimes(1)
    expect(hub.client.getQueryState(['room-picker'])?.isInvalidated).toBe(true)
  })

  it('reads a detail only for its own id or a change without ids', async () => {
    const hub = setUp()
    const detail = hub.watch(changedBy(['device', DEVICE], { kind: 'Device', id: DEVICE }))
    await vi.advanceTimersByTimeAsync(0)

    hub.send('changed', { kind: 'Device', ids: [OTHER] })
    await vi.advanceTimersByTimeAsync(100)
    expect(detail.queryFn).toHaveBeenCalledTimes(1)

    hub.send('changed', { kind: 'Device', ids: [DEVICE] })
    await vi.advanceTimersByTimeAsync(100)
    expect(detail.queryFn).toHaveBeenCalledTimes(2)

    hub.send('changed', { kind: 'Device' })
    await vi.advanceTimersByTimeAsync(100)
    expect(detail.queryFn).toHaveBeenCalledTimes(3)
  })

  it('ends in the new data when the change lands during the first load', async () => {
    const hub = setUp()
    const answers: Array<(value: string) => void> = []
    const rooms = hub.watch(changedBy(['rooms'], 'Room'), () => new Promise<string>((resolve) => answers.push(resolve)))

    hub.send('changed', { kind: 'Room' })
    await vi.advanceTimersByTimeAsync(100)
    answers[0]('old')
    await vi.advanceTimersByTimeAsync(0)
    answers[1]('new')
    await vi.advanceTimersByTimeAsync(0)

    expect(rooms.queryFn).toHaveBeenCalledTimes(2)
    expect(hub.client.getQueryData(['rooms'])).toBe('new')
  })

  it('lets a slow read end while changes keep coming and reads once more after the last one', async () => {
    const hub = setUp()
    const started: number[] = []
    hub.watch(changedBy(['rooms'], 'Room'), () => {
      const read = started.push(Date.now())
      return new Promise<number>((resolve) => setTimeout(resolve, 3_000, read))
    })
    const changed: number[] = []

    for (let second = 0; second < 10; second += 1) {
      changed.push(Date.now())
      hub.send('changed', { kind: 'Room' })
      await vi.advanceTimersByTimeAsync(1_000)
    }
    expect(hub.client.getQueryData(['rooms'])).toBeGreaterThanOrEqual(2)
    await vi.advanceTimersByTimeAsync(10_000)

    expect(started.at(-1)).toBeGreaterThan(changed.at(-1)!)
    expect(hub.client.getQueryData(['rooms'])).toBe(started.length)
  })

  it('reads everything once, within five seconds, after messages were missed', async () => {
    vi.spyOn(Math, 'random').mockReturnValue(0.5)
    const hub = setUp()
    const plain = hub.watch(['weather'])
    await vi.advanceTimersByTimeAsync(0)

    hub.send('changesMissed')
    hub.send('changesMissed')
    await vi.advanceTimersByTimeAsync(2_499)
    expect(plain.queryFn).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(1)

    expect(plain.queryFn).toHaveBeenCalledTimes(2)
    expect(apiClient.auth.me).toHaveBeenCalledTimes(1)
  })

  it('reads me and everything when the own access changed', async () => {
    const hub = setUp()
    const plain = hub.watch(['weather'])
    await vi.advanceTimersByTimeAsync(0)

    hub.send('changed', { kind: 'Access', ids: [OTHER] })
    await vi.advanceTimersByTimeAsync(100)
    expect(apiClient.auth.me).not.toHaveBeenCalled()
    expect(plain.queryFn).toHaveBeenCalledTimes(1)

    hub.send('changed', { kind: 'Access', ids: [ME] })
    await vi.advanceTimersByTimeAsync(100)
    expect(apiClient.auth.me).toHaveBeenCalledTimes(1)
    expect(plain.queryFn).toHaveBeenCalledTimes(2)
  })
})
