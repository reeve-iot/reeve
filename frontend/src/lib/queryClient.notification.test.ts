import { MutationObserver, QueryClient } from '@tanstack/react-query'
import { afterEach, describe, expect, it } from 'vitest'

import type { AutomationNotification } from '../features/devices/useDeviceRealtimeSync'
import { ApiError } from './http'
import { createGlobalMutationCache, type ResidentFacingErrorCopy } from './queryClient'

const RAW_BACKEND_DETAIL =
  "The device adapter ('reeve.zigbee2mqtt') did not respond in time for device " +
  "'11111111-1111-4111-8111-111111111111'."

const RESIDENT_COPY: ResidentFacingErrorCopy = {
  title: 'Command failed',
  message: 'The command could not be sent. Please try again.',
  byStatus: { 403: 'You do not have permission to control this device.' },
}

const listeners: Array<() => void> = []

afterEach(() => {
  while (listeners.length > 0) listeners.pop()?.()
})

function captureNotifications(): AutomationNotification[] {
  const events: AutomationNotification[] = []
  const listener = (event: Event) => events.push((event as CustomEvent<AutomationNotification>).detail)
  window.addEventListener('reeve:notification', listener)
  listeners.push(() => window.removeEventListener('reeve:notification', listener))
  return events
}

async function runFailingMutation(
  error: unknown,
  meta?: Record<string, unknown>,
): Promise<void> {
  const client = new QueryClient({
    mutationCache: createGlobalMutationCache(),
    defaultOptions: { mutations: { retry: false } },
  })
  const observer = new MutationObserver(client, {
    mutationFn: () => Promise.reject(error),
    meta,
    retry: false,
  })
  await observer.mutate().catch(() => undefined)
}

describe('global mutation error net — notification wording', () => {
  it('forwards the backend wording verbatim for a mutation that declares no resident-facing copy', async () => {
    const events = captureNotifications()

    await runFailingMutation(new ApiError(RAW_BACKEND_DETAIL, 504))

    expect(events).toHaveLength(1)
    expect(events[0]?.level).toBe('error')
    expect(events[0]?.title).toBe('Command failed')
    expect(events[0]?.message).toBe(RAW_BACKEND_DETAIL)
  })

  it('substitutes the status-specific resident copy when the mutation declares it', async () => {
    const events = captureNotifications()

    await runFailingMutation(new ApiError('User lacks the devices.control permission for device 11111111-1111-4111-8111-111111111111', 403), {
      residentFacingError: RESIDENT_COPY,
    })

    expect(events).toHaveLength(1)
    expect(events[0]?.title).toBe('Command failed')
    expect(events[0]?.message).toBe('You do not have permission to control this device.')
    expect(JSON.stringify(events[0])).not.toContain('devices.control')
    expect(JSON.stringify(events[0])).not.toContain('11111111-1111-4111-8111-111111111111')
  })

  it('falls back to the declared default for a status with no entry, and for no status at all', async () => {
    const events = captureNotifications()

    await runFailingMutation(new ApiError(RAW_BACKEND_DETAIL, 500), {
      residentFacingError: RESIDENT_COPY,
    })
    await runFailingMutation(new Error('Unsupported canonical device type: WeirdThing'), {
      residentFacingError: RESIDENT_COPY,
    })

    expect(events).toHaveLength(2)
    for (const event of events) {
      expect(event.message).toBe('The command could not be sent. Please try again.')
      expect(event.title).toBe('Command failed')
    }
    expect(JSON.stringify(events)).not.toContain('reeve.zigbee2mqtt')
    expect(JSON.stringify(events)).not.toContain('WeirdThing')
  })

  it('still fires for a mutation that declares resident copy — meta re-words the net, it does not silence it', async () => {
    const events = captureNotifications()

    await runFailingMutation(new ApiError(RAW_BACKEND_DETAIL, 504), {
      residentFacingError: RESIDENT_COPY,
    })

    expect(events).toHaveLength(1)
  })

  it('leaves the wording alone when a mutation declares its own onError (it owns its error UX)', async () => {
    const events = captureNotifications()
    const client = new QueryClient({
      mutationCache: createGlobalMutationCache(),
      defaultOptions: { mutations: { retry: false } },
    })
    const observer = new MutationObserver(client, {
      mutationFn: () => Promise.reject(new ApiError(RAW_BACKEND_DETAIL, 504)),
      meta: { residentFacingError: RESIDENT_COPY },
      onError: () => undefined,
      retry: false,
    })

    await observer.mutate().catch(() => undefined)

    expect(events).toHaveLength(0)
  })
})
