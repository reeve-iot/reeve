import { act, renderHook } from '@testing-library/react'
import { describe, it, expect } from 'vitest'
import { useServerSyncedState } from './useServerSyncedState'
import { noteCommandFailure } from '../commandFailures'

describe('useServerSyncedState', () => {
  it('seeds from the server value and re-syncs when the server reports a new value', () => {
    const { result, rerender } = renderHook(
      ({ sv }: { sv: number | null }) => useServerSyncedState(sv, 0),
      { initialProps: { sv: 45 } },
    )
    expect(result.current[0]).toBe(45)

    rerender({ sv: 60 })
    expect(result.current[0]).toBe(60)
  })

  it('does NOT snap back to the fallback on a transient null server value', () => {
    const { result, rerender } = renderHook(
      ({ sv }: { sv: number | null }) => useServerSyncedState(sv, 0),
      { initialProps: { sv: 45 } },
    )
    rerender({ sv: null })
    expect(result.current[0]).toBe(45)
  })

  it('absorbs autonomous server changes WITHOUT overwriting local while interacting (drag guard)', () => {
    const { result, rerender } = renderHook(
      ({ sv, interacting }: { sv: number; interacting: boolean }) =>
        useServerSyncedState(sv, 0, interacting),
      { initialProps: { sv: 45, interacting: false } },
    )

    act(() => result.current[1](120))
    expect(result.current[0]).toBe(120)

    rerender({ sv: 50, interacting: true })
    expect(result.current[0]).toBe(120)

    rerender({ sv: 60, interacting: false })
    expect(result.current[0]).toBe(60)
  })

  it('drops a draft the device never took when a command fails, even though the server value did not change', () => {
    const { result } = renderHook(() => useServerSyncedState(45, 0))
    act(() => result.current[1](80))
    expect(result.current[0]).toBe(80)

    act(() => noteCommandFailure())

    expect(result.current[0]).toBe(45)
  })
})
