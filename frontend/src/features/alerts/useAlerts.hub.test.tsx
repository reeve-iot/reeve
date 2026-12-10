import { act, fireEvent, screen, waitFor } from '@testing-library/react'
import { useState } from 'react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { wireAlert } from '../../test/systemFixtures'
import { useAuthStore } from '../auth/authStore'
import { useAlerts } from './useAlerts'

type Connected = (connect: { firstStart: boolean }) => void

const hub = vi.hoisted(() => ({
  live: false,
  released: 0,
  onConnected: [] as Array<(connect: { firstStart: boolean }) => void>,
  onEvent: [] as Array<(payload: unknown) => void>,
}))

vi.mock('../../lib/adminHub', () => ({
  subscribeToAdminHub: (_methods: readonly string[], onEvent: (payload: unknown) => void, onConnected?: Connected) => {
    hub.onEvent.push(onEvent)
    if (onConnected) hub.onConnected.push(onConnected)
    if (hub.live) onConnected?.({ firstStart: false })
    return () => { hub.released += 1 }
  },
}))

function Reader() {
  const query = useAlerts({ needsAttention: true, state: 'Open', limit: 10 })
  return <>{query.data?.items.map((item) => <span key={item.id}>{item.message}</span>)}</>
}

function Readers({ initial }: { initial: number }) {
  const [count, setCount] = useState(initial)
  return (
    <>
      <button type="button" onClick={() => setCount((current) => current - 1)}>One reader fewer</button>
      {Array.from({ length: count }, (_, i) => <Reader key={i} />)}
    </>
  )
}

describe('useAlerts and the admin hub', () => {
  beforeEach(() => {
    hub.onConnected.length = 0
    hub.onEvent.length = 0
    hub.live = false
    hub.released = 0
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
    server.use(http.get('/api/alerts', () => HttpResponse.json({ items: [wireAlert({ message: 'Disk full' })], total: 1, attentionCount: 1, criticalCount: 0 })))
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  async function renderSettled(readers: number) {
    const list = vi.spyOn(apiClient.alerts, 'list')
    render(<>{Array.from({ length: readers }, (_, i) => <Reader key={i} />)}</>)
    expect(await screen.findAllByText('Disk full')).toHaveLength(readers)
    await waitFor(() => expect(queryClient.isFetching()).toBe(0))
    return list
  }

  it('subscribes once for every component that reads the same list', async () => {
    await renderSettled(3)

    expect(hub.onConnected).toHaveLength(1)
  })

  it('does not fetch the list again when the hub first connects after this page fetched it', async () => {
    const list = await renderSettled(1)
    const fetched = list.mock.calls.length

    act(() => hub.onConnected[0]({ firstStart: true }))
    await waitFor(() => expect(queryClient.isFetching()).toBe(0))

    expect(list.mock.calls).toHaveLength(fetched)
  })

  it('fetches the list again when a restart, not the first start, connects the hub after the fetch', async () => {
    const list = await renderSettled(1)
    const fetched = list.mock.calls.length

    act(() => hub.onConnected[0]({ firstStart: false }))

    await waitFor(() => expect(list.mock.calls).toHaveLength(fetched + 1))
  })

  it('asks once when the list mounts while the hub is already connected', async () => {
    hub.live = true

    const list = await renderSettled(1)

    expect(list).toHaveBeenCalledTimes(1)
  })

  it('releases the hub only when the last reader of the list unmounts', async () => {
    render(<Readers initial={2} />)
    await screen.findAllByText('Disk full')

    fireEvent.click(screen.getByRole('button', { name: 'One reader fewer' }))
    expect(hub.released).toBe(0)

    fireEvent.click(screen.getByRole('button', { name: 'One reader fewer' }))
    expect(hub.released).toBe(1)
  })

  it('fetches the list again on a reconnect and on a push', async () => {
    const list = await renderSettled(1)
    act(() => hub.onConnected[0]({ firstStart: true }))
    const fetched = list.mock.calls.length

    act(() => hub.onConnected[0]({ firstStart: false }))
    await waitFor(() => expect(list.mock.calls).toHaveLength(fetched + 1))
    await waitFor(() => expect(queryClient.isFetching()).toBe(0))
    act(() => hub.onEvent[0]({}))

    await waitFor(() => expect(list.mock.calls).toHaveLength(fetched + 2))
  })
})
