import { useEffect, useState } from 'react'

import { formatTimestamp } from '../../lib/formatDate'
import { channelName, signedSteps } from '../devices/dial'
import type { Device } from '../devices/deviceStore'

export const NO_PRESSES_LABEL = 'No recent presses'

const TICK_MS = 60_000

export type LastPress = { occurredAtUtc: string; buttonIndex: number | null } & (
  | { kind: 'press' }
  | { kind: 'rotation'; steps: number | null }
)

export function describeLastPress(
  device: Pick<Device, 'availabilityDescriptor'>,
  press: LastPress | null,
  now: number,
): string {
  if (press === null) return NO_PRESSES_LABEL
  return `${describeSubject(device, press)} · ${formatTimestamp(press.occurredAtUtc, { now })}`
}

function describeSubject(device: Pick<Device, 'availabilityDescriptor'>, press: LastPress): string {
  if (press.kind === 'rotation') {
    const dial = press.buttonIndex === null ? 'Dial' : channelName(device, press.buttonIndex, 'Dial')
    return press.steps === null ? `${dial} rotated` : `${dial} rotated ${signedSteps(press.steps)}`
  }
  if (press.buttonIndex === null) return 'Pressed'
  return `${channelName(device, press.buttonIndex, 'Button')} pressed`
}

function newer(a: LastPress | null, b: LastPress | null): LastPress | null {
  if (a === null || b === null) return a ?? b
  return new Date(b.occurredAtUtc).getTime() > new Date(a.occurredAtUtc).getTime() ? b : a
}

export function useLastPress(device: Device, enabled: boolean): string | undefined {
  const [now, setNow] = useState(() => Date.now())

  useEffect(() => {
    if (!enabled) return
    const timer = setInterval(() => setNow(Date.now()), TICK_MS)
    return () => clearInterval(timer)
  }, [enabled])

  if (!enabled) return undefined
  const press = newer(storedPress(device), storedRotation(device))
  const pressedAt = press === null ? 0 : Date.parse(press.occurredAtUtc)
  return describeLastPress(device, press, Math.max(now, pressedAt))
}

function storedPress({ lastEvent }: Device): LastPress | null {
  return lastEvent?.occurredAtUtc
    ? { kind: 'press', occurredAtUtc: lastEvent.occurredAtUtc, buttonIndex: lastEvent.buttonIndex ?? null }
    : null
}

function storedRotation({ lastRotation }: Device): LastPress | null {
  return lastRotation?.occurredAtUtc
    ? {
        kind: 'rotation',
        occurredAtUtc: lastRotation.occurredAtUtc,
        buttonIndex: lastRotation.buttonIndex ?? null,
        steps: lastRotation.steps ?? null,
      }
    : null
}
