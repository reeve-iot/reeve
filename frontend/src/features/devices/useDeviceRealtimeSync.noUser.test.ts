import { renderHook, act } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { useAuthStore } from '../auth/authStore'
import { useDeviceRealtimeSync } from './useDeviceRealtimeSync'

type MockConn = {
  on: ReturnType<typeof vi.fn>
  start: ReturnType<typeof vi.fn>
  stop: ReturnType<typeof vi.fn>
  invoke: ReturnType<typeof vi.fn>
  onreconnecting: ReturnType<typeof vi.fn>
  onreconnected: ReturnType<typeof vi.fn>
  onclose: ReturnType<typeof vi.fn>
  state: string
  connectionId: string | null
}

function getLastConn(): MockConn {
  return (globalThis as Record<string, unknown>).__lastSignalRConn as MockConn
}

async function flushAsync() {
  for (let i = 0; i < 8; i++) {
    await Promise.resolve()
  }
}

describe('useDeviceRealtimeSync', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '22222222-2222-2222-2222-222222222222',
        userName: 'tester',
        displayName: 'Tester',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('opens no connection when there is no authenticated user', async () => {
    useAuthStore.setState({ status: 'unknown', user: null })

    const { unmount } = renderHook(() => useDeviceRealtimeSync())
    await act(async () => { await flushAsync() })

    expect(getLastConn()).toBeUndefined()

    unmount()
  })
})
