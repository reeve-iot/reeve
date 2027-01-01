import type { QueryClient } from '@tanstack/react-query'
import { cameraMotionEventTypes } from '../../../contracts/deviceEventContracts'
import { type DeviceEventOccurredEvent } from '../../../contracts/generated/devices'
import type { CameraMotionRef, CameraMotionView } from '../contract/refs'
import type { Reading } from './reading'

const MIN_LIT_MS = 30_000
const NO_STOP_FALLBACK_MS = 10 * 60_000
const STOPPED_IDS_KEPT = 8

const ACTIVE: CameraMotionView = { active: true }
const QUIET: CameraMotionView = { active: false }

interface Stretch {
  id: string | null
  litAt: number
  timer: ReturnType<typeof setTimeout>
}

export function openCameraMotionReading(
  _client: QueryClient,
  changed: () => void,
  { deviceId }: CameraMotionRef,
): Reading<CameraMotionView> {
  let stretch: Stretch | null = null
  let stopped: string[] = []

  const clear = () => {
    if (!stretch) return
    clearTimeout(stretch.timer)
    stretch = null
    changed()
  }

  const onStarted = (stretchId: string | null) => {
    if (stretchId !== null && stopped.includes(stretchId)) return
    if (stretch) clearTimeout(stretch.timer)
    stretch = { id: stretchId, litAt: Date.now(), timer: setTimeout(clear, NO_STOP_FALLBACK_MS) }
    changed()
  }

  const onStopped = (stretchId: string | null) => {
    if (stretchId !== null) {
      stopped = [...stopped.filter((id) => id !== stretchId), stretchId].slice(-STOPPED_IDS_KEPT)
    }
    if (stretch?.id !== stretchId) return
    clearTimeout(stretch.timer)
    const remaining = MIN_LIT_MS - (Date.now() - stretch.litAt)
    if (remaining <= 0) {
      clear()
      return
    }
    stretch.timer = setTimeout(clear, remaining)
  }

  const handler = (event: Event) => {
    const { eventType, payload } = (event as CustomEvent<DeviceEventOccurredEvent>).detail
    const stretchId = payload.eventId ?? null
    if (eventType === cameraMotionEventTypes.started) onStarted(stretchId)
    else if (eventType === cameraMotionEventTypes.stopped) onStopped(stretchId)
  }

  const eventName = `reeve:deviceEvent:${deviceId}`
  window.addEventListener(eventName, handler)

  return {
    snapshot: (stale) => ({ status: 'ready', value: stretch ? ACTIVE : QUIET, stale }),
    observes: () => false,
    reopen: () => {},
    close: () => {
      window.removeEventListener(eventName, handler)
      if (stretch) clearTimeout(stretch.timer)
      stretch = null
    },
  }
}
