import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import React from 'react'
import { renderHook, act } from '@testing-library/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { queryClient } from '../../lib/queryClient'
import { useAuthStore } from '../auth/authStore'
import { workloadQueryKeys } from './queryKeys'
import { useWorkloadRealtimeSync } from './useWorkloadRealtimeSync'

interface WorkloadStatusChangedPush {
  id: string
  pluginInstanceId: string
  pluginTypeId: string
  workloadId: string
  state: string
  stateReason: string
  stateMessage: string | null
}

type MockConn = {
  on: ReturnType<typeof vi.fn>
  start: ReturnType<typeof vi.fn>
  stop: ReturnType<typeof vi.fn>
  invoke: ReturnType<typeof vi.fn>
  state: string
  connectionId: string | null
}

function getLastConn(): MockConn {
  return (globalThis as Record<string, unknown>).__lastSignalRConn as MockConn
}

const wrapper = ({ children }: { children: React.ReactNode }) =>
  React.createElement(QueryClientProvider, { client: queryClient }, children)

async function flushAsync() {
  for (let i = 0; i < 5; i++) {
    await Promise.resolve()
  }
}

describe('useWorkloadRealtimeSync', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '77777777-7777-7777-7777-777777777777',
        userName: 'operator',
        displayName: 'Operator',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
    vi.restoreAllMocks()
  })

  it('invalidates the workloads query on a WorkloadStatusChanged push', async () => {
    const { unmount } = renderHook(() => useWorkloadRealtimeSync(), { wrapper })
    await act(async () => { await flushAsync() })

    const conn = getLastConn()
    expect(conn.start).toHaveBeenCalled()
    const handler = conn.on.mock.calls.find((c) => c[0] === 'WorkloadStatusChanged')?.[1] as
      | ((payload: WorkloadStatusChangedPush) => void)
      | undefined
    expect(handler).toBeDefined()

    const invalidateSpy = vi.spyOn(queryClient, 'invalidateQueries')

    act(() => {
      handler!({
        id: '11111111-1111-1111-1111-111111111111',
        pluginInstanceId: '22222222-2222-2222-2222-222222222222',
        pluginTypeId: 'acme.zwave',
        workloadId: 'zwave-js',
        state: 'Healthy',
        stateReason: 'HealthObserved',
        stateMessage: null,
      })
    })

    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: workloadQueryKeys.all })

    unmount()
  })

  it('does not connect when there is no authenticated user', async () => {
    useAuthStore.setState({ status: 'unknown', user: null })

    const { unmount } = renderHook(() => useWorkloadRealtimeSync(), { wrapper })
    await act(async () => { await flushAsync() })

    expect(getLastConn()).toBeUndefined()

    unmount()
  })
})
