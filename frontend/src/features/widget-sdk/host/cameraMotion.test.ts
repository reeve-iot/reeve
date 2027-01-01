import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cameraMotionEventTypes } from '../../../contracts/deviceEventContracts'
import { type DeviceEventOccurredEvent } from '../../../contracts/generated/devices'
import { stopWatching, valueOf, watchRef } from '../../../test/widgetWatch'

const DEVICE_ID = '11111111-1111-4111-8111-111111111111'
const OTHER_DEVICE_ID = '22222222-2222-4222-8222-222222222222'

function push(eventType: string, eventId: string | null, deviceId = DEVICE_ID) {
  const detail: DeviceEventOccurredEvent = {
    deviceId,
    eventType,
    payload: { eventId },
    occurredAtUtc: new Date().toISOString(),
  }
  window.dispatchEvent(new CustomEvent(`reeve:deviceEvent:${deviceId}`, { detail }))
}

const started = (eventId: string | null, deviceId?: string) => push(cameraMotionEventTypes.started, eventId, deviceId)
const stopped = (eventId: string | null, deviceId?: string) => push(cameraMotionEventTypes.stopped, eventId, deviceId)
const advance = (ms: number) => vi.advanceTimersByTime(ms)

function watchMotion(deviceId = DEVICE_ID) {
  const watched = watchRef({ kind: 'cameraMotion', deviceId })
  return { ...watched, lit: () => valueOf(watched.last()).active }
}

describe('camera motion', () => {
  beforeEach(() => vi.useFakeTimers())
  afterEach(() => {
    stopWatching()
    vi.useRealTimers()
  })

  it('lights on a started push and clears on the stop of the same stretch', () => {
    const motion = watchMotion()
    expect(motion.lit()).toBe(false)

    started('s1')
    expect(motion.lit()).toBe(true)

    advance(31_000)
    expect(motion.lit()).toBe(true)

    stopped('s1')
    expect(motion.lit()).toBe(false)
  })

  it('stays lit for at least 30 s when the stop comes sooner', () => {
    const motion = watchMotion()

    started('s1')
    advance(8_000)
    stopped('s1')
    expect(motion.lit()).toBe(true)

    advance(21_000)
    expect(motion.lit()).toBe(true)
    advance(1_100)
    expect(motion.lit()).toBe(false)
  })

  it('ignores the stop of another stretch', () => {
    const motion = watchMotion()

    started('s2')
    advance(40_000)
    stopped('s1')

    expect(motion.lit()).toBe(true)
    stopped('s2')
    expect(motion.lit()).toBe(false)
  })

  it('a new stretch within the minimum lit time is not cut short by the previous stop timer', () => {
    const motion = watchMotion()

    started('s1')
    advance(5_000)
    stopped('s1')
    started('s2')
    advance(30_000)

    expect(motion.lit()).toBe(true)
    stopped('s2')
    expect(motion.lit()).toBe(false)
  })

  it('clears after ten minutes without a stop', () => {
    const motion = watchMotion()

    started('s1')
    advance(10 * 60_000 - 1_000)
    expect(motion.lit()).toBe(true)
    advance(2_000)
    expect(motion.lit()).toBe(false)
  })

  it('does not light for another device or for an unrelated event', () => {
    const motion = watchMotion()

    started('s1', OTHER_DEVICE_ID)
    push(cameraMotionEventTypes.detected, 's1')
    push('button.pressed', 's1')

    expect(motion.lit()).toBe(false)
  })

  it('lights only the watch of the device that raised the edge', () => {
    const first = watchMotion()
    const second = watchMotion(OTHER_DEVICE_ID)

    started('s1', OTHER_DEVICE_ID)

    expect(second.lit()).toBe(true)
    expect(first.lit()).toBe(false)
  })

  it('does not relight on a start that arrives after its own stop', () => {
    const motion = watchMotion()

    started('s1')
    advance(40_000)
    stopped('s1')
    expect(motion.lit()).toBe(false)

    started('s1')
    expect(motion.lit()).toBe(false)
    started('s2')
    expect(motion.lit()).toBe(true)
  })

  it('ignores a re-published start long after the stretch was stopped and cleared', () => {
    const motion = watchMotion()

    started('s1')
    stopped('s1')
    advance(31_000)
    started('s1')

    expect(motion.lit()).toBe(false)
  })

  it('keeps the stretch of a device that stays watched when another device is added', () => {
    const motion = watchMotion()
    started('s1')

    watchMotion(OTHER_DEVICE_ID)
    const late = watchMotion()

    expect(motion.lit()).toBe(true)
    expect(late.lit()).toBe(true)
    stopped('s1')
    advance(31_000)
    expect(motion.lit()).toBe(false)
    expect(late.lit()).toBe(false)
  })

  it('starts quiet on another device, whatever the one watched before was doing', () => {
    const before = watchMotion()
    started('s1')
    before.stop()

    const after = watchMotion(OTHER_DEVICE_ID)
    expect(after.lit()).toBe(false)
    stopped('s1')
    expect(after.lit()).toBe(false)
  })

  it('forgets a stretch and its timer when the last watch of the device stops', () => {
    const motion = watchMotion()
    started('s1')

    motion.stop()

    expect(vi.getTimerCount()).toBe(0)
    expect(watchMotion().lit()).toBe(false)
  })

  it('stops listening when nothing watches', () => {
    const motion = watchMotion()
    motion.stop()
    const seen = motion.seen.length

    started('s1')

    expect(motion.seen).toHaveLength(seen)
    expect(vi.getTimerCount()).toBe(0)
  })
})
