import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { HubConnection } from '@microsoft/signalr'
import { createRestartLoop, isClusterRefusal, stopOnClusterRefusal } from './hubConnection'

function fakeConnection() {
  return { stop: vi.fn().mockResolvedValue(undefined) } as unknown as HubConnection & { stop: ReturnType<typeof vi.fn> }
}

describe('a hub call the cluster refused', () => {
  it.each(['replica_not_serving', 'replica_fenced', 'replica_behind', 'write_refused'])(
    'stops the connection when the HubException carries %s',
    (code) => {
      const connection = fakeConnection()

      stopOnClusterRefusal(connection, new Error(`An unexpected error occurred invoking 'Join' on the server. HubException: ${code}`))

      expect(connection.stop).toHaveBeenCalledTimes(1)
    },
  )

  it('leaves the connection up for any other failure', () => {
    const connection = fakeConnection()

    stopOnClusterRefusal(connection, new Error('Connection disconnected with error.'))
    stopOnClusterRefusal(connection, new Error('Unknown device replica_behind_schedule'))
    stopOnClusterRefusal(connection, undefined)

    expect(connection.stop).not.toHaveBeenCalled()
    expect(isClusterRefusal('replica_fenced')).toBe(true)
  })
})

describe('createRestartLoop', () => {
  beforeEach(() => {
    vi.useFakeTimers()
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('backs off from 2 s to a 30 s ceiling and starts over after a success', () => {
    const restart = vi.fn()
    const loop = createRestartLoop(restart)

    const delays: number[] = []
    for (let i = 0; i < 6; i += 1) {
      const before = restart.mock.calls.length
      loop.schedule()
      let waited = 0
      while (restart.mock.calls.length === before) {
        vi.advanceTimersByTime(500)
        waited += 500
      }
      delays.push(waited)
    }
    expect(delays).toEqual([2_000, 4_000, 8_000, 16_000, 30_000, 30_000])

    loop.reset()
    loop.schedule()
    vi.advanceTimersByTime(1_999)
    expect(restart).toHaveBeenCalledTimes(6)
    vi.advanceTimersByTime(1)
    expect(restart).toHaveBeenCalledTimes(7)
  })

  it('arms one restart at a time', () => {
    const restart = vi.fn()
    const loop = createRestartLoop(restart)

    loop.schedule()
    loop.schedule()
    vi.advanceTimersByTime(60_000)

    expect(restart).toHaveBeenCalledTimes(1)
  })

  it('restarts nothing once cancelled', () => {
    const restart = vi.fn()
    const loop = createRestartLoop(restart)

    loop.schedule()
    loop.cancel()
    loop.schedule()
    vi.advanceTimersByTime(60_000)

    expect(restart).not.toHaveBeenCalled()
  })
})
