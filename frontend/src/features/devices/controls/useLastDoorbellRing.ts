import { useQuery } from '@tanstack/react-query'
import { useEffect, useState } from 'react'

import type { DeviceEventOccurredEvent } from '../../../contracts/generated/devices'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'

export const DOORBELL_EVENT_TYPE = 'camera.doorbellPressed'

const STORED_EVENT_COUNT = 100
const TICK_MS = 60_000

function newest(a: string | null, b: string | null): string | null {
  if (a === null || b === null) return a ?? b
  return new Date(b).getTime() > new Date(a).getTime() ? b : a
}

export function useLastDoorbellRing(deviceId: string, enabled: boolean): { lastRingUtc: string | null; now: number } {
  const [live, setLive] = useState<string | null>(null)
  const [now, setNow] = useState(() => Date.now())
  const stored = useQuery({
    queryKey: queryKeys.deviceEvents(deviceId, STORED_EVENT_COUNT),
    queryFn: ({ signal }) => apiClient.events.list({ deviceId, limit: STORED_EVENT_COUNT }, signal),
    enabled,
  })

  useEffect(() => {
    if (!enabled) return
    const handler = (event: Event) => {
      const { eventType, occurredAtUtc } = (event as CustomEvent<DeviceEventOccurredEvent>).detail
      if (eventType !== DOORBELL_EVENT_TYPE) return
      setLive((previous) => newest(previous, occurredAtUtc))
      setNow(Date.now())
    }
    window.addEventListener(`reeve:deviceEvent:${deviceId}`, handler)
    const timer = setInterval(() => setNow(Date.now()), TICK_MS)
    return () => {
      window.removeEventListener(`reeve:deviceEvent:${deviceId}`, handler)
      clearInterval(timer)
    }
  }, [enabled, deviceId])

  const recorded = (stored.data ?? [])
    .filter((row) => row.eventType === DOORBELL_EVENT_TYPE)
    .reduce<string | null>((latest, row) => newest(latest, row.occurredAtUtc), null)
  return { lastRingUtc: enabled ? newest(recorded, live) : null, now }
}
