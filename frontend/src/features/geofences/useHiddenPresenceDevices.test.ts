import { act, renderHook } from '@testing-library/react'
import { beforeEach, describe, expect, it } from 'vitest'
import {
  clearHiddenPresenceDevices,
  hiddenPresenceDevicesKey,
  HIDDEN_PRESENCE_DEVICES_KEY,
  useHiddenPresenceDevices,
} from './useHiddenPresenceDevices'

const ALICE = 'user-alice'
const BOB = 'user-bob'

describe('useHiddenPresenceDevices', () => {
  beforeEach(() => {
    window.localStorage.clear()
  })

  it('treats an unknown device as visible', () => {
    const { result } = renderHook(() => useHiddenPresenceDevices(ALICE))

    expect(result.current.isVisible('device-a')).toBe(true)
  })

  it('hides a device and remembers it across a remount', () => {
    const first = renderHook(() => useHiddenPresenceDevices(ALICE))
    act(() => first.result.current.toggle('device-a'))
    expect(first.result.current.isVisible('device-a')).toBe(false)

    const second = renderHook(() => useHiddenPresenceDevices(ALICE))
    expect(second.result.current.isVisible('device-a')).toBe(false)
  })

  it('shows a hidden device again when toggled back', () => {
    const { result } = renderHook(() => useHiddenPresenceDevices(ALICE))

    act(() => result.current.toggle('device-a'))
    act(() => result.current.toggle('device-a'))

    expect(result.current.isVisible('device-a')).toBe(true)
  })

  it('leaves other devices visible when one is hidden', () => {
    const { result } = renderHook(() => useHiddenPresenceDevices(ALICE))

    act(() => result.current.toggle('device-a'))

    expect(result.current.isVisible('device-b')).toBe(true)
  })

  it('ignores a corrupt stored value rather than throwing', () => {
    window.localStorage.setItem(hiddenPresenceDevicesKey(ALICE), 'not json')

    const { result } = renderHook(() => useHiddenPresenceDevices(ALICE))

    expect(result.current.isVisible('device-a')).toBe(true)
  })

  it('does not leak one principal’s hidden set to the next', () => {
    const alice = renderHook(() => useHiddenPresenceDevices(ALICE))
    act(() => alice.result.current.toggle('device-a'))
    expect(alice.result.current.isVisible('device-a')).toBe(false)

    const bob = renderHook(() => useHiddenPresenceDevices(BOB))

    expect(bob.result.current.isVisible('device-a')).toBe(true)
  })

  it('keeps each principal’s choice under its own key', () => {
    const alice = renderHook(() => useHiddenPresenceDevices(ALICE))
    act(() => alice.result.current.toggle('device-a'))

    const bob = renderHook(() => useHiddenPresenceDevices(BOB))
    act(() => bob.result.current.toggle('device-b'))

    expect(renderHook(() => useHiddenPresenceDevices(ALICE)).result.current.isVisible('device-a')).toBe(false)
    expect(renderHook(() => useHiddenPresenceDevices(ALICE)).result.current.isVisible('device-b')).toBe(true)
    expect(renderHook(() => useHiddenPresenceDevices(BOB)).result.current.isVisible('device-b')).toBe(false)
  })

  it('clears every principal on session teardown', () => {
    const alice = renderHook(() => useHiddenPresenceDevices(ALICE))
    act(() => alice.result.current.toggle('device-a'))
    const bob = renderHook(() => useHiddenPresenceDevices(BOB))
    act(() => bob.result.current.toggle('device-b'))
    window.localStorage.setItem(HIDDEN_PRESENCE_DEVICES_KEY, JSON.stringify(['device-hidden']))

    clearHiddenPresenceDevices()

    expect(window.localStorage.getItem(hiddenPresenceDevicesKey(ALICE))).toBeNull()
    expect(window.localStorage.getItem(hiddenPresenceDevicesKey(BOB))).toBeNull()
    expect(window.localStorage.getItem(HIDDEN_PRESENCE_DEVICES_KEY)).toBeNull()
  })
})
