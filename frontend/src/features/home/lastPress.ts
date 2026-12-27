import { useQueryClient } from '@tanstack/react-query'
import { useEffect, useState } from 'react'

import type { DeviceEventOccurredEvent } from '../../contracts/generated/devices'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { formatTimestamp } from '../../lib/formatDate'
import { queryKeys } from '../../lib/queryKeys'
import { DIAL_ROTATED, declaredChannelLabel, signedSteps } from '../devices/dial'

export const NO_PRESSES_LABEL = 'No recent presses'

const TICK_MS = 60_000

export type LastPress = { occurredAtUtc: string; buttonIndex: number | null } & (
  | { kind: 'press' }
  | { kind: 'rotation'; steps: number | null }
)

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
  if (press.kind === 'rotation') {
    const dial = label ?? (press.buttonIndex === null ? 'Dial' : `Dial ${press.buttonIndex + 1}`)
    return press.steps === null ? `${dial} rotated` : `${dial} rotated ${signedSteps(press.steps)}`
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
      const buttonIndex = payload.buttonIndex ?? null
      const press: LastPress = eventType === DIAL_ROTATED
        ? { kind: 'rotation', occurredAtUtc, buttonIndex, steps: payload.steps ?? null }
        : { kind: 'press', occurredAtUtc, buttonIndex }
      setLive((previous) => newer(previous, press))
      setNow(Date.now())
      const recorded = press.kind === 'rotation'
        ? { lastRotation: { occurredAtUtc, buttonIndex, steps: press.steps } }
        : { lastEvent: { occurredAtUtc, buttonIndex } }
      queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
        current?.map((entry) => (entry.id === deviceId ? { ...entry, ...recorded } : entry)),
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
  return describeLastPress(device, newer(newer(storedPress(device), storedRotation(device)), live), now)
}

function storedPress({ lastEvent }: TypedDeviceSummary): LastPress | null {
  return lastEvent?.occurredAtUtc
    ? { kind: 'press', occurredAtUtc: lastEvent.occurredAtUtc, buttonIndex: lastEvent.buttonIndex ?? null }
    : null
}

function storedRotation({ lastRotation }: TypedDeviceSummary): LastPress | null {
  return lastRotation?.occurredAtUtc
    ? {
        kind: 'rotation',
        occurredAtUtc: lastRotation.occurredAtUtc,
        buttonIndex: lastRotation.buttonIndex ?? null,
        steps: lastRotation.steps ?? null,
      }
    : null
}
