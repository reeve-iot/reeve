import { useQueryClient } from '@tanstack/react-query'
import { useEffect, useState } from 'react'

import { CapabilityKind } from '../../contracts/capabilityAvailability'
import type { DeviceEventOccurredEvent } from '../../contracts/generated/devices'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { formatTimestamp } from '../../lib/formatDate'
import { queryKeys } from '../../lib/queryKeys'
import { DIAL_ROTATED } from '../devices/dial'

export const NO_PRESSES_LABEL = 'No recent presses'

const TICK_MS = 60_000

export interface LastPress {
  occurredAtUtc: string
  buttonIndex: number | null
}

function buttonName(device: Pick<TypedDeviceSummary, 'availabilityDescriptor'>, index: number): string {
  const declared = device.availabilityDescriptor?.capabilities.find((capability) => capability.key === 'scenecontroller.channels')
  const label = declared?.kind === CapabilityKind.Channel ? declared.channels?.find((channel) => channel.number === index)?.label : undefined
  return label !== undefined && label.trim() !== '' ? label : `Button ${index + 1}`
}

export function describeLastPress(
  device: Pick<TypedDeviceSummary, 'availabilityDescriptor'>,
  press: LastPress | null,
  now: number,
): string {
  if (press === null) return NO_PRESSES_LABEL
  const subject = press.buttonIndex === null ? 'Pressed' : `${buttonName(device, press.buttonIndex)} pressed`
  return `${subject} · ${formatTimestamp(press.occurredAtUtc, { now })}`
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
      if (eventType === DIAL_ROTATED) return
      const press = { occurredAtUtc, buttonIndex: payload.buttonIndex ?? null }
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
  const stored = recorded?.occurredAtUtc ? { occurredAtUtc: recorded.occurredAtUtc, buttonIndex: recorded.buttonIndex ?? null } : null
  return describeLastPress(device, newer(stored, live), now)
}
