import { describe, expect, it, vi } from 'vitest'
import type { HubConnection } from '@microsoft/signalr'
import { isClusterRefusal, stopOnClusterRefusal } from './hubConnection'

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
