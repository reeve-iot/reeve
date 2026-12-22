import { act, cleanup, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api } from '../../lib/http'
import { formatTimestamp } from '../../lib/formatDate'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { render } from '../../test/render'
import { useAuthStore } from '../auth/authStore'
import { useDeviceRealtimeSync } from '../devices/useDeviceRealtimeSync'
import { ConnectionLine } from './ConnectionLine'

type MockConn = {
  start: ReturnType<typeof vi.fn>
  onreconnecting: ReturnType<typeof vi.fn>
  onreconnected: ReturnType<typeof vi.fn>
  onclose: ReturnType<typeof vi.fn>
}

const LOST_AT = new Date('2026-08-17T10:05:00Z')

function hub(): MockConn {
  return (globalThis as Record<string, unknown>).__lastSignalRConn as MockConn
}

function Screen() {
  useDeviceRealtimeSync()
  return <ConnectionLine />
}

async function pass(ms: number) {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms)
  })
}

function drop() {
  act(() => {
    hub().onreconnecting.mock.calls[0][0](new Error('dropped'))
  })
}

function close() {
  act(() => {
    hub().onclose.mock.calls[0][0](new Error('dropped'))
  })
}

describe('ConnectionLine', () => {
  beforeEach(async () => {
    vi.useFakeTimers({ now: LOST_AT })
    vi.spyOn(api, 'get').mockResolvedValue({ data: {} })
    vi.spyOn(console, 'error').mockImplementation(() => undefined)
    vi.spyOn(console, 'warn').mockImplementation(() => undefined)
    queryClient.clear()
    useAuthStore.setState({ status: 'authenticated', user: buildUser([]) })
    render(<Screen />)
    await pass(0)
  })

  afterEach(() => {
    cleanup()
    vi.useRealTimers()
    vi.restoreAllMocks()
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('stays away while the connection is up', async () => {
    await pass(60_000)

    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })

  it('appears five seconds after the connection is lost and goes away after the reconnect and the refetch', async () => {
    drop()
    hub().start.mockRejectedValue(new Error('refused'))
    close()
    await pass(4_999)
    expect(screen.queryByRole('status')).not.toBeInTheDocument()

    await pass(1)
    const line = `Not connected. Showing the state from ${formatTimestamp(LOST_AT, { variant: 'time' })}.`
    expect(screen.getByRole('status')).toHaveTextContent(line)

    await pass(120_000)
    expect(screen.getByRole('status')).toHaveTextContent(line)

    vi.spyOn(Math, 'random').mockReturnValue(0.5)
    hub().start.mockResolvedValue(undefined)
    window.dispatchEvent(new Event('online'))
    await pass(0)
    expect(screen.getByRole('status')).toBeInTheDocument()

    await pass(2_500)
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })

  it('stays away for a gap shorter than five seconds, even while the refetch is still to come', async () => {
    vi.spyOn(Math, 'random').mockReturnValue(0.999)
    drop()
    await pass(1_000)
    act(() => {
      hub().onreconnected.mock.calls[0][0]()
    })
    await pass(4_500)

    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })
})
