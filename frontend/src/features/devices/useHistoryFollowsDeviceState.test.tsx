import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { renderHook } from '@testing-library/react'
import type { ReactNode } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import { queryKeys } from '../../lib/queryKeys'
import { HISTORY_REFRESH_WINDOW_MS, useHistoryFollowsDeviceState } from './useHistoryFollowsDeviceState'

const DEVICE = 'a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a1a1'
const on = (toggle: boolean) => ({ 'light.isOn': { kind: CapabilityKind.Toggle, toggle } })

let client: QueryClient
const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>

function mount() {
  const invalidate = vi.spyOn(client, 'invalidateQueries').mockResolvedValue()
  const hook = renderHook(({ state }) => useHistoryFollowsDeviceState(DEVICE, state), {
    wrapper,
    initialProps: { state: on(false) },
  })
  return { invalidate, hook }
}

beforeEach(() => {
  vi.useFakeTimers()
  client = new QueryClient()
})

afterEach(() => {
  vi.useRealTimers()
})

describe('useHistoryFollowsDeviceState', () => {
  it('reads nothing on mount or on a push that leaves the state alone', () => {
    const { invalidate, hook } = mount()
    hook.rerender({ state: on(false) })
    vi.advanceTimersByTime(HISTORY_REFRESH_WINDOW_MS * 2)

    expect(invalidate).not.toHaveBeenCalled()
  })

  it('reads nothing when the same state comes with its null members spelled out', () => {
    const { invalidate, hook } = mount()
    hook.rerender({ state: { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: false, number: null, text: null } } })
    vi.advanceTimersByTime(HISTORY_REFRESH_WINDOW_MS * 2)

    expect(invalidate).not.toHaveBeenCalled()
  })

  it('re-reads this device’s history once for a burst of state changes', () => {
    const { invalidate, hook } = mount()
    hook.rerender({ state: on(true) })
    hook.rerender({ state: on(false) })
    hook.rerender({ state: on(true) })
    vi.advanceTimersByTime(HISTORY_REFRESH_WINDOW_MS)

    expect(invalidate).toHaveBeenCalledTimes(1)
    expect(invalidate).toHaveBeenCalledWith({ queryKey: queryKeys.deviceHistory(DEVICE), exact: true })
  })

  it('drops a pending read when the page unmounts', () => {
    const { invalidate, hook } = mount()
    hook.rerender({ state: on(true) })
    hook.unmount()
    vi.advanceTimersByTime(HISTORY_REFRESH_WINDOW_MS)

    expect(invalidate).not.toHaveBeenCalled()
  })
})
