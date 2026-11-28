import { afterEach, beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest'
import { http, HttpResponse } from 'msw'
import { z } from 'zod'
import { server } from '../test/server'
import { ApiError, WriteRefusedError, WriteUnconfirmedError, apiRequest, isProviderUnavailable } from './http'
import { useAuthStore } from '../features/auth/authStore'
import { buildUser } from '../test/fixtures'
import { queryClient } from './queryClient'
import type { AutomationNotification } from '../features/devices/useDeviceRealtimeSync'

const URL = '/api/cluster-refusal-test'

function problem(status: number, errorCode?: string) {
  return { title: 'Problem', status, detail: 'operator wording', ...(errorCode ? { errorCode } : {}) }
}

function serve(method: 'get' | 'post', first: () => Response, rest: () => Response) {
  const calls = { count: 0 }
  server.use(
    http[method](URL, () => {
      calls.count += 1
      return calls.count === 1 ? first() : rest()
    }),
  )
  return calls
}

const refusal = (code: string, retryAfter?: string) => () =>
  HttpResponse.json(problem(503, code), {
    status: 503,
    headers: retryAfter === undefined ? {} : { 'Retry-After': retryAfter },
  })

const ok = () => HttpResponse.json({ ok: true })

const okSchema = z.object({ ok: z.boolean() })

describe('http.ts — a replica that refuses at admission', () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it.each(['replica_not_serving', 'replica_fenced', 'replica_behind'])(
    'resends a GET once after Retry-After when the answer is %s',
    async (code) => {
      const calls = serve('get', refusal(code, '3'), ok)

      const pending = apiRequest({ url: URL, method: 'GET' }, okSchema)
      await vi.waitFor(() => expect(calls.count).toBe(1))
      await vi.advanceTimersByTimeAsync(2_900)
      expect(calls.count).toBe(1)
      await vi.advanceTimersByTimeAsync(200)

      await expect(pending).resolves.toEqual({ ok: true })
      expect(calls.count).toBe(2)
    },
  )

  it('resends a mutating request too, with the same body, because nothing ran', async () => {
    const bodies: unknown[] = []
    let count = 0
    server.use(
      http.post(URL, async ({ request }) => {
        count += 1
        bodies.push(await request.json())
        return count === 1 ? refusal('replica_fenced', '1')() : ok()
      }),
    )

    const pending = apiRequest({ url: URL, method: 'POST', data: { name: 'lamp' } }, okSchema)
    await vi.waitFor(() => expect(count).toBe(1))
    await vi.advanceTimersByTimeAsync(1_000)

    await expect(pending).resolves.toEqual({ ok: true })
    expect(bodies).toEqual([{ name: 'lamp' }, { name: 'lamp' }])
  })

  it('waits one second when the refusal carries no Retry-After', async () => {
    const calls = serve('get', refusal('replica_behind'), ok)

    const pending = apiRequest({ url: URL, method: 'GET' }, okSchema)
    await vi.waitFor(() => expect(calls.count).toBe(1))
    await vi.advanceTimersByTimeAsync(900)
    expect(calls.count).toBe(1)
    await vi.advanceTimersByTimeAsync(200)

    await expect(pending).resolves.toEqual({ ok: true })
    expect(calls.count).toBe(2)
  })

  it('fails with the ApiError of today when the second answer is a refusal as well', async () => {
    const calls = serve('get', refusal('replica_not_serving', '1'), refusal('replica_behind', '1'))

    const pending = apiRequest({ url: URL, method: 'GET' }, okSchema).catch((thrown: unknown) => thrown)
    await vi.waitFor(() => expect(calls.count).toBe(1))
    await vi.advanceTimersByTimeAsync(1_000)
    const error = await pending

    expect(calls.count).toBe(2)
    expect(error).toBeInstanceOf(ApiError)
    expect((error as ApiError).status).toBe(503)
    expect((error as ApiError).errorCode).toBe('replica_behind')
    expect(isProviderUnavailable(error)).toBe(false)
  })

  it('does not resend a 503 that carries no code', async () => {
    const calls = serve('get', () => new HttpResponse(null, { status: 503, headers: { 'Retry-After': '1' } }), ok)

    const error = await apiRequest({ url: URL, method: 'GET' }, okSchema).catch((thrown: unknown) => thrown)

    expect(calls.count).toBe(1)
    expect((error as ApiError).status).toBe(503)
    expect(isProviderUnavailable(error)).toBe(true)
  })

  it('does not resend write_refused, whatever the method, and says so with a typed error', async () => {
    const calls = serve('post', refusal('write_refused', '1'), ok)

    const error = await apiRequest({ url: URL, method: 'POST', data: {} }, okSchema).catch((thrown: unknown) => thrown)

    expect(calls.count).toBe(1)
    expect(error).toBeInstanceOf(WriteRefusedError)
    expect(error).toBeInstanceOf(ApiError)
    expect((error as WriteRefusedError).clusterNotice).toMatch(/may not have been saved/)
    expect((error as WriteRefusedError).message).toBe((error as WriteRefusedError).clusterNotice)
    expect((error as WriteRefusedError).message).not.toContain('operator wording')
    expect(isProviderUnavailable(error)).toBe(false)
  })
})

describe('http.ts — a write the cluster could not confirm', () => {
  it('rejects a 202 write_unconfirmed with a typed error instead of a ZodError', async () => {
    server.use(http.post(URL, () => HttpResponse.json(problem(202, 'write_unconfirmed'), { status: 202 })))

    const error = await apiRequest({ url: URL, method: 'POST', data: {} }, okSchema).catch((thrown: unknown) => thrown)

    expect(error).toBeInstanceOf(WriteUnconfirmedError)
    expect((error as WriteUnconfirmedError).clusterNotice).toBe(
      'Saved, but not every server has confirmed it yet. Refreshing.',
    )
  })

  it('leaves any other 202 alone', async () => {
    server.use(http.post(URL, () => HttpResponse.json({ ok: true }, { status: 202 })))

    await expect(apiRequest({ url: URL, method: 'POST', data: {} }, okSchema)).resolves.toEqual({ ok: true })
  })
})

describe('http.ts — one notice and one refresh, for every write whether or not a mutation made it', () => {
  const listeners: Array<() => void> = []
  let events: AutomationNotification[]
  let refresh: MockInstance<typeof queryClient.invalidateQueries>

  beforeEach(() => {
    events = []
    const listener = (event: Event) => events.push((event as CustomEvent<AutomationNotification>).detail)
    window.addEventListener('reeve:notification', listener)
    listeners.push(() => window.removeEventListener('reeve:notification', listener))
    refresh = vi.spyOn(queryClient, 'invalidateQueries')
  })

  afterEach(() => {
    while (listeners.length > 0) listeners.pop()?.()
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('announces a 202 write_unconfirmed once and re-reads the cache', async () => {
    server.use(http.post(URL, () => HttpResponse.json(problem(202, 'write_unconfirmed'), { status: 202 })))

    await apiRequest({ url: URL, method: 'POST', data: {} }, okSchema).catch(() => undefined)

    expect(events.map((event) => event.message)).toEqual(['Saved, but not every server has confirmed it yet. Refreshing.'])
    expect(refresh).toHaveBeenCalledTimes(1)
  })

  it('announces a write_refused once and re-reads the cache', async () => {
    server.use(http.post(URL, refusal('write_refused', '1')))

    await apiRequest({ url: URL, method: 'POST', data: {} }, okSchema).catch(() => undefined)

    expect(events.map((event) => event.message)).toEqual(['That change may not have been saved. Refreshing.'])
    expect(refresh).toHaveBeenCalledTimes(1)
  })

  it('announces Reeve-Replication: unconfirmed on a failed write as an ApiError that keeps its own status', async () => {
    server.use(
      http.post(URL, () =>
        HttpResponse.json(problem(409, 'conflict'), { status: 409, headers: { 'Reeve-Replication': 'unconfirmed' } })),
    )

    const error = await apiRequest({ url: URL, method: 'POST', data: {} }, okSchema).catch((thrown: unknown) => thrown)

    expect(error).toBeInstanceOf(ApiError)
    expect(error).not.toBeInstanceOf(WriteUnconfirmedError)
    expect((error as ApiError).status).toBe(409)
    expect(events.map((event) => event.message)).toEqual(['Saved, but not every server has confirmed it yet. Refreshing.'])
    expect(refresh).toHaveBeenCalledTimes(1)
  })

  it('says nothing for an ordinary failure, and nothing for the first, resent, admission refusal', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
    try {
      const calls = serve('post', refusal('replica_behind', '1'), ok)
      const pending = apiRequest({ url: URL, method: 'POST', data: {} }, okSchema)
      await vi.waitFor(() => expect(calls.count).toBe(1))
      await vi.advanceTimersByTimeAsync(1_000)
      await pending
    } finally {
      vi.useRealTimers()
    }
    server.use(http.post(URL, () => HttpResponse.json(problem(409, 'conflict'), { status: 409 })))
    await apiRequest({ url: URL, method: 'POST', data: {} }, okSchema).catch(() => undefined)

    expect(events).toEqual([])
    expect(refresh).not.toHaveBeenCalled()
  })
})

describe('http.ts — Reeve-Skipped on an acknowledged write', () => {
  const listeners: Array<() => void> = []
  let events: AutomationNotification[]
  let warn: MockInstance<typeof console.warn>

  beforeEach(() => {
    events = []
    const listener = (event: Event) => events.push((event as CustomEvent<AutomationNotification>).detail)
    window.addEventListener('reeve:notification', listener)
    listeners.push(() => window.removeEventListener('reeve:notification', listener))
    warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined)
    server.use(http.post(URL, () => HttpResponse.json({ ok: true }, { headers: { 'Reeve-Skipped': '4,7' } })))
  })

  afterEach(() => {
    while (listeners.length > 0) listeners.pop()?.()
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('logs it for everyone and tells only an administrator, as a warning', async () => {
    await expect(apiRequest({ url: URL, method: 'POST', data: {} }, okSchema)).resolves.toEqual({ ok: true })
    expect(warn).toHaveBeenCalledWith('[cluster] Reeve-Skipped:', '4,7')
    expect(events).toEqual([])

    useAuthStore.getState().setAuthenticated(buildUser(['home.manage']))
    await expect(apiRequest({ url: URL, method: 'POST', data: {} }, okSchema)).resolves.toEqual({ ok: true })

    expect(events).toHaveLength(1)
    expect(events[0]?.level).toBe('warning')
    expect(events[0]?.message).toBe('Saved. Skipped by the cluster: 4,7.')
  })

  it('stays silent on a write that skipped nothing', async () => {
    server.use(http.post(URL, () => HttpResponse.json({ ok: true })))
    useAuthStore.getState().setAuthenticated(buildUser(['home.manage']))

    await apiRequest({ url: URL, method: 'POST', data: {} }, okSchema)

    expect(warn).not.toHaveBeenCalled()
    expect(events).toEqual([])
  })
})
