import { useEffect, useRef, useState } from 'react'
import { cameraMotionEventTypes } from '../../../contracts/deviceEventContracts'
import { type DeviceEventOccurredEvent } from '../../../contracts/generated/devices'
import type { CameraEntry } from '../types'

const MIN_LIT_MS = 30_000
const NO_STOP_FALLBACK_MS = 10 * 60_000

const STOPPED_IDS_KEPT = 8

interface Stretch {
  id: string | null
  deviceId: string
  litAt: number
  timer: ReturnType<typeof setTimeout>
}

export function useCameraMotionBadge(cameras: CameraEntry[]): Map<string, boolean> {
  const [motionState, setMotionState] = useState<Map<string, boolean>>(() => new Map())
  const stretches = useRef(new Map<string, Stretch>())
  const stopped = useRef(new Map<string, string[]>())

  const targetsKey = cameras
    .filter((camera) => camera.deviceId)
    .map((camera) => `${camera.id}|${camera.deviceId}`)
    .join('\n')

  useEffect(() => {
    const targets = targetsKey ? targetsKey.split('\n').map((line) => line.split('|')) : []
    const current = new Map(targets.map(([cameraId, deviceId]) => [cameraId, deviceId]))
    const setLit = (cameraId: string, lit: boolean) =>
      setMotionState((prev) => (prev.get(cameraId) === lit ? prev : new Map(prev).set(cameraId, lit)))

    const clear = (cameraId: string) => {
      const stretch = stretches.current.get(cameraId)
      if (stretch) clearTimeout(stretch.timer)
      stretches.current.delete(cameraId)
      setLit(cameraId, false)
    }

    for (const [cameraId, stretch] of [...stretches.current]) {
      if (current.get(cameraId) !== stretch.deviceId) clear(cameraId)
    }

    const onStarted = (cameraId: string, deviceId: string, stretchId: string | null) => {
      if (stretchId !== null && stopped.current.get(cameraId)?.includes(stretchId)) return
      const previous = stretches.current.get(cameraId)
      if (previous) clearTimeout(previous.timer)
      stretches.current.set(cameraId, {
        id: stretchId,
        deviceId,
        litAt: Date.now(),
        timer: setTimeout(() => clear(cameraId), NO_STOP_FALLBACK_MS),
      })
      setLit(cameraId, true)
    }

    const onStopped = (cameraId: string, stretchId: string | null) => {
      if (stretchId !== null) {
        const ids = stopped.current.get(cameraId) ?? []
        stopped.current.set(cameraId, [...ids.filter((id) => id !== stretchId), stretchId].slice(-STOPPED_IDS_KEPT))
      }
      const stretch = stretches.current.get(cameraId)
      if (!stretch || stretch.id !== stretchId) return
      clearTimeout(stretch.timer)
      const remaining = MIN_LIT_MS - (Date.now() - stretch.litAt)
      if (remaining <= 0) {
        clear(cameraId)
        return
      }
      stretch.timer = setTimeout(() => clear(cameraId), remaining)
    }

    const cleanups = targets.map(([cameraId, deviceId]) => {
      const handler = (event: Event) => {
        const { eventType, payload } = (event as CustomEvent<DeviceEventOccurredEvent>).detail
        const stretchId = payload.eventId ?? null
        if (eventType === cameraMotionEventTypes.started) onStarted(cameraId, deviceId, stretchId)
        else if (eventType === cameraMotionEventTypes.stopped) onStopped(cameraId, stretchId)
      }
      const eventName = `reeve:deviceEvent:${deviceId}`
      window.addEventListener(eventName, handler)
      return () => window.removeEventListener(eventName, handler)
    })

    return () => cleanups.forEach((cleanup) => cleanup())
  }, [targetsKey])

  useEffect(() => {
    const held = stretches.current
    return () => {
      held.forEach((stretch) => clearTimeout(stretch.timer))
      held.clear()
    }
  }, [])

  return motionState
}
