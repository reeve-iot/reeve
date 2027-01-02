import { MutationObserver, QueryClient, QueryObserver } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  noteRealtimeConnected,
  noteRealtimeLost,
  noteRealtimeUpToDate,
  resetRealtimeConnection,
} from '../features/devices/realtimeConnectionStore'
import { createGlobalMutationCache } from './queryClient'

function openScreen() {
  const client = new QueryClient({ mutationCache: createGlobalMutationCache() })
  let stored = 'before'
  const screen = new QueryObserver(client, { queryKey: ['thing'], queryFn: async () => stored })
  const close = screen.subscribe(() => undefined)
  const edit = () => new MutationObserver(client, { mutationFn: async () => { stored = 'after' } }).mutate()
  return { screen, edit, close }
}

describe('an own edit', () => {
  afterEach(resetRealtimeConnection)

  it('reads the screen again while the connection is down', async () => {
    const { screen, edit, close } = openScreen()
    await vi.waitFor(() => expect(screen.getCurrentResult().data).toBe('before'))
    noteRealtimeLost()

    await edit()

    await vi.waitFor(() => expect(screen.getCurrentResult().data).toBe('after'))
    close()
  })

  it('leaves the screen to the change message while connected', async () => {
    const { screen, edit, close } = openScreen()
    await vi.waitFor(() => expect(screen.getCurrentResult().data).toBe('before'))
    noteRealtimeConnected()
    noteRealtimeUpToDate()

    await edit()

    expect(screen.getCurrentResult().isFetching).toBe(false)
    expect(screen.getCurrentResult().data).toBe('before')
    close()
  })
})
