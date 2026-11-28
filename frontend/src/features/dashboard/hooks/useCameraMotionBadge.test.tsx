import { act, renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cameraMotionEventTypes } from '../../../contracts/deviceEventContracts'
import { type DeviceEventOccurredEvent } from '../../../contracts/generated/devices'
import type { CameraEntry } from '../types'
import { useCameraMotionBadge } from './useCameraMotionBadge'

const DEVICE_ID = '11111111-1111-4111-8111-111111111111'
const OTHER_DEVICE_ID = '22222222-2222-4222-8222-222222222222'

const camera: CameraEntry = {
  id: 'c1',
  label: 'Nursery',
  source: 'device',
  url: '',
  streamType: 'webrtc',
  refreshIntervalSeconds: 5,
  deviceId: DEVICE_ID,
}

function push(eventType: string, eventId: string | null, deviceId = DEVICE_ID) {
  const detail: DeviceEventOccurredEvent = {
    deviceId,
    eventType,
    payload: { eventId },
    occurredAtUtc: new Date().toISOString(),
  }
  act(() => {
    window.dispatchEvent(new CustomEvent(`reeve:deviceEvent:${deviceId}`, { detail }))
  })
}

const started = (eventId: string | null, deviceId?: string) => push(cameraMotionEventTypes.started, eventId, deviceId)
const stopped = (eventId: string | null, deviceId?: string) => push(cameraMotionEventTypes.stopped, eventId, deviceId)
const advance = (ms: number) => act(() => { vi.advanceTimersByTime(ms) })

describe('useCameraMotionBadge', () => {
  beforeEach(() => vi.useFakeTimers())
  afterEach(() => vi.useRealTimers())

  const lit = (result: { current: Map<string, boolean> }) => result.current.get('c1') === true

  it('lights on a started push and clears on the stop of the same stretch', () => {
    const { result } = renderHook(() => useCameraMotionBadge([camera]))
    expect(lit(result)).toBe(false)

    started('s1')
    expect(lit(result)).toBe(true)

    advance(31_000)
    expect(lit(result)).toBe(true)

    stopped('s1')
    expect(lit(result)).toBe(false)
  })

  it('stays lit for at least 30 s when the stop comes sooner', () => {
    const { result } = renderHook(() => useCameraMotionBadge([camera]))

    started('s1')
    advance(8_000)
    stopped('s1')
    expect(lit(result)).toBe(true)

    advance(21_000)
    expect(lit(result)).toBe(true)
    advance(1_100)
    expect(lit(result)).toBe(false)
  })

  it('ignores the stop of another stretch', () => {
    const { result } = renderHook(() => useCameraMotionBadge([camera]))

    started('s2')
    advance(40_000)
    stopped('s1')

    expect(lit(result)).toBe(true)
    stopped('s2')
    expect(lit(result)).toBe(false)
  })

  it('a new stretch within the minimum lit time is not cut short by the previous stop timer', () => {
    const { result } = renderHook(() => useCameraMotionBadge([camera]))

    started('s1')
    advance(5_000)
    stopped('s1')
    started('s2')
    advance(30_000)

    expect(lit(result)).toBe(true)
    stopped('s2')
    expect(lit(result)).toBe(false)
  })

  it('clears after ten minutes without a stop', () => {
    const { result } = renderHook(() => useCameraMotionBadge([camera]))

    started('s1')
    advance(10 * 60_000 - 1_000)
    expect(lit(result)).toBe(true)
    advance(2_000)
    expect(lit(result)).toBe(false)
  })

  it('does not light for another device or for an unrelated event', () => {
    const { result } = renderHook(() => useCameraMotionBadge([camera]))

    started('s1', OTHER_DEVICE_ID)
    push(cameraMotionEventTypes.detected, 's1')
    push('button.pressed', 's1')

    expect(lit(result)).toBe(false)
  })

  it('lights only the camera whose device raised the edge', () => {
    const second: CameraEntry = { ...camera, id: 'c2', deviceId: OTHER_DEVICE_ID }
    const { result } = renderHook(() => useCameraMotionBadge([camera, second]))

    started('s1', OTHER_DEVICE_ID)

    expect(result.current.get('c2')).toBe(true)
    expect(result.current.get('c1')).not.toBe(true)
  })

  it('does not relight on a start that arrives after its own stop', () => {
    const { result } = renderHook(() => useCameraMotionBadge([camera]))

    started('s1')
    advance(40_000)
    stopped('s1')
    expect(lit(result)).toBe(false)

    started('s1')
    expect(lit(result)).toBe(false)
    started('s2')
    expect(lit(result)).toBe(true)
  })

  it('ignores a re-published start long after the stretch was stopped and cleared', () => {
    const { result } = renderHook(() => useCameraMotionBadge([camera]))

    started('s1')
    stopped('s1')
    advance(31_000)
    started('s1')

    expect(lit(result)).toBe(false)
  })

  it('keeps the badge of a camera that is still listed when another camera is added', () => {
    const second: CameraEntry = { ...camera, id: 'c2', deviceId: OTHER_DEVICE_ID }
    const { result, rerender } = renderHook(({ list }) => useCameraMotionBadge(list), { initialProps: { list: [camera] } })
    started('s1')
    expect(lit(result)).toBe(true)

    rerender({ list: [camera, second] })

    expect(lit(result)).toBe(true)
    stopped('s1')
    advance(31_000)
    expect(lit(result)).toBe(false)
  })

  it('drops the badge of a camera that is re-pointed to another device', () => {
    const { result, rerender } = renderHook(({ list }) => useCameraMotionBadge(list), { initialProps: { list: [camera] } })
    started('s1')
    expect(lit(result)).toBe(true)

    rerender({ list: [{ ...camera, deviceId: OTHER_DEVICE_ID }] })

    expect(lit(result)).toBe(false)
    stopped('s1')
    expect(lit(result)).toBe(false)
  })

  it('drops the badge of a camera that leaves the list', () => {
    const { result, rerender } = renderHook(({ list }) => useCameraMotionBadge(list), { initialProps: { list: [camera] } })
    started('s1')

    rerender({ list: [] })

    expect(lit(result)).toBe(false)
  })

  it('stops listening on unmount', () => {
    const { result, unmount } = renderHook(() => useCameraMotionBadge([camera]))
    unmount()

    started('s1')

    expect(lit(result)).toBe(false)
  })
})
