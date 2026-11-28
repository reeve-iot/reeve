import { MutationObserver, QueryClient } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { z } from 'zod'

import type { AutomationNotification } from '../features/devices/useDeviceRealtimeSync'
import { server } from '../test/server'
import { ApiError } from './apiErrors'
import { apiRequest } from './http'
import { createGlobalMutationCache, queryClient as appQueryClient } from './queryClient'

const URL = '/api/cluster-net-test'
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

async function runWrite(options: { onError?: () => void } = {}) {
  const client = new QueryClient({ mutationCache: createGlobalMutationCache() })
  const observer = new MutationObserver(client, {
    mutationFn: () => apiRequest({ url: URL, method: 'POST', data: {} }, z.object({ ok: z.boolean() })),
    retry: false,
    ...options,
  })
  await observer.mutate().catch(() => undefined)
}

const answers = {
  unconfirmed: () => HttpResponse.json({ title: 'Accepted', status: 202, errorCode: 'write_unconfirmed' }, { status: 202 }),
  refused: () => HttpResponse.json({ title: 'Unavailable', status: 503, errorCode: 'write_refused' }, { status: 503 }),
  failedButUnconfirmed: () =>
    HttpResponse.json({ title: 'Internal', status: 500, detail: 'Internal' }, { status: 500, headers: { 'Reeve-Replication': 'unconfirmed' } }),
}

describe('global mutation error net — cluster answers', () => {
  it.each(Object.entries(answers))('%s leaves exactly one notice, the cluster one, and one refresh', async (_name, answer) => {
    server.use(http.post(URL, answer))
    const events = captureNotifications()
    const refresh = vi.spyOn(appQueryClient, 'invalidateQueries')

    await runWrite()

    expect(events).toHaveLength(1)
    expect(events[0]?.level).toBe('warning')
    expect(events[0]?.message).toMatch(/Refreshing\.$/)
    expect(events[0]?.message).not.toContain('Internal')
    expect(refresh).toHaveBeenCalledTimes(1)
  })

  it('does the same when the mutation owns its onError', async () => {
    server.use(http.post(URL, answers.unconfirmed))
    const events = captureNotifications()
    const onError = vi.fn()

    await runWrite({ onError })

    expect(onError).toHaveBeenCalledTimes(1)
    expect(events).toHaveLength(1)
  })

  it('still shows its own message for a failure that carries no cluster notice', async () => {
    server.use(http.post(URL, () => HttpResponse.json({ title: 'Conflict', status: 409, detail: 'The name is taken.' }, { status: 409 })))
    const events = captureNotifications()
    const refresh = vi.spyOn(appQueryClient, 'invalidateQueries')

    await runWrite()

    expect(events.map((event) => event.message)).toEqual(['The name is taken.'])
    expect(refresh).not.toHaveBeenCalled()
  })

  it('adds no notice of its own to an error that already carries one', async () => {
    const error = new ApiError('x', 409)
    error.clusterNotice = 'Saved, but not every server has confirmed it yet. Refreshing.'
    const events = captureNotifications()
    const client = new QueryClient({ mutationCache: createGlobalMutationCache() })

    await new MutationObserver(client, { mutationFn: () => Promise.reject(error), retry: false }).mutate().catch(() => undefined)

    expect(events).toEqual([])
  })
})
