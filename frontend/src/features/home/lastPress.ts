import { useQueryClient } from '@tanstack/react-query'
import { useEffect, useState } from 'react'

import type { DeviceEventOccurredEvent } from '../../contracts/generated/devices'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { formatTimestamp } from '../../lib/formatDate'
import { queryKeys } from '../../lib/queryKeys'
import { DIAL_ROTATED, declaredChannelLabel, signedSteps } from '../devices/dial'

export const NO_PRESSES_LABEL = 'No recent presses'

const TICK_MS = 60_000

export interface LastPress {
  occurredAtUtc: string
  buttonIndex: number | null
  eventType?: string | null
  steps?: number | null
}

export function describeLastPress(
  device: Pick<TypedDeviceSummary, 'availabilityDescriptor'>,
  press: LastPress | null,
  now: number,
): string {
  if (press === null) return NO_PRESSES_LABEL
  return `${describeSubject(device, press)} · ${formatTimestamp(press.occurredAtUtc, { now })}`
}

function describeSubject(device: Pick<TypedDeviceSummary, 'availabilityDescriptor'>, press: LastPress): string {
  const label = press.buttonIndex === null ? undefined : declaredChannelLabel(device, press.buttonIndex)
  if (press.eventType === DIAL_ROTATED && press.steps != null) {
    const dial = label ?? (press.buttonIndex === null ? 'Dial' : `Dial ${press.buttonIndex + 1}`)
    return `${dial} rotated ${signedSteps(press.steps)}`
  }
  if (press.buttonIndex === null) return 'Pressed'
  return `${label ?? `Button ${press.buttonIndex + 1}`} pressed`
}

function newer(a: LastPress | null, b: LastPress | null): LastPress | null {
  if (a === null || b === null) return a ?? b
  return new Date(b.occurredAtUtc).getTime() > new Date(a.occurredAtUtc).getTime() ? b : a
}

export function useLastPress(device: TypedDeviceSummary, enabled: boolean): string | undefined {
  const queryClient = useQueryClient()
  const [live, setLive] = useState<LastPress | null>(null)
  const [now, setNow] = useState(() => Date.now())
  const deviceId = device.id

  useEffect(() => {
    if (!enabled) return
    const handler = (event: Event) => {
      const { occurredAtUtc, eventType, payload } = (event as CustomEvent<DeviceEventOccurredEvent>).detail
      const press = { occurredAtUtc, eventType, buttonIndex: payload.buttonIndex ?? null, steps: payload.steps ?? null }
      setLive((previous) => newer(previous, press))
      setNow(Date.now())
      queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
        current?.map((entry) => (entry.id === deviceId ? { ...entry, lastEvent: press } : entry)),
      )
    }
    window.addEventListener(`reeve:deviceEvent:${deviceId}`, handler)
    const timer = setInterval(() => setNow(Date.now()), TICK_MS)
    return () => {
      window.removeEventListener(`reeve:deviceEvent:${deviceId}`, handler)
      clearInterval(timer)
    }
  }, [enabled, deviceId, queryClient])

  if (!enabled) return undefined
  const recorded = device.lastEvent
  const stored = recorded?.occurredAtUtc
    ? {
        occurredAtUtc: recorded.occurredAtUtc,
        buttonIndex: recorded.buttonIndex ?? null,
        eventType: recorded.eventType,
        steps: recorded.steps,
      }
    : null
  return describeLastPress(device, newer(stored, live), now)
}
