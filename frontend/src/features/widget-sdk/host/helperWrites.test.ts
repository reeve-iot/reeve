import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient, tearDownSessionState } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { readyValue, signInWith, stopWatching, watchRef } from '../../../test/widgetWatch'
import { resetAuthStore } from '../../auth/authStore'
import { widgetHostFor } from './widgetHost'

const id = '00000000-0000-4000-8000-000000000001'

function helper(valueJson: string, version = 10) {
  return {
    id,
    type: 'Number',
    name: 'helper_001',
    displayName: 'Helper',
    valueJson,
    configJson: '{}',
    attachedToLogicalDeviceId: null,
    createdAtUtc: '2026-05-21T10:00:00Z',
    updatedAtUtc: '2026-05-21T10:00:00Z',
    version,
  }
}

type Write = { url: string; body: unknown; respond: (ok: boolean) => void }

const backend = {
  value: '1',
  writes: [] as Write[],
  listRequests: 0,
}

beforeEach(() => {
  backend.value = '1'
  backend.writes = []
  backend.listRequests = 0
  signInWith('helpers.manage')
  const write = async ({ request }: { request: Request }) => {
    const body = await request.json()
    const ok = await new Promise<boolean>((respond) => {
      backend.writes.push({ url: new URL(request.url).pathname, body, respond })
    })
    return ok ? HttpResponse.json(helper(backend.value, 11)) : new HttpResponse(null, { status: 500 })
  }
  server.use(
    http.get('/api/helpers', () => {
      backend.listRequests += 1
      return HttpResponse.json([helper(backend.value)])
    }),
    http.post('/api/helpers/:id/value', write),
    http.post('/api/helpers/:id/increment', write),
  )
})

afterEach(() => {
  stopWatching()
  resetAuthStore()
})

const set = (valueJson: string) => widgetHostFor(queryClient).act({ kind: 'setHelper', helperId: id, valueJson })

const increment = (delta: number) => widgetHostFor(queryClient).act({ kind: 'incrementHelper', helperId: id, delta })

const listed = () => queryClient.getQueryData<ReturnType<typeof helper>[]>(queryKeys.helpers(null))?.[0].valueJson

const single = () => queryClient.getQueryData<ReturnType<typeof helper>>(queryKeys.helper(id))?.valueJson

async function watched() {
  const watch = watchRef({ kind: 'helper', id })
  await readyValue(watch)
  return watch
}

async function sent(count: number) {
  await vi.waitFor(() => expect(backend.writes).toHaveLength(count))
  return backend.writes[count - 1]
}

function failure(promise: Promise<unknown>) {
  return promise.then(
    () => null,
    (error: unknown) => error,
  )
}

function push(valueJson: string, version: number) {
  const connection = (globalThis as Record<string, unknown>).__lastSignalRConn as { on: ReturnType<typeof vi.fn> }
  const handler = connection.on.mock.calls.find((call) => call[0] === 'HelperValueChanged')![1] as (
    payload: unknown,
  ) => void
  handler({
    id,
    valueJson,
    lastEvaluationStatus: 'Ok',
    lastEvaluationDetail: null,
    updatedAtUtc: '2026-05-21T11:00:00Z',
    lastEvaluationStatusChangedAtUtc: '2026-05-21T11:00:00Z',
    version,
  })
}

describe('writing a helper', () => {
  it('shows the new value at once and reads the list again afterwards', async () => {
    const watch = await watched()
    queryClient.setQueryData(queryKeys.helper(id), helper('1'))

    const done = set('5')
    const write = await sent(1)

    expect(write).toMatchObject({ url: `/api/helpers/${id}/value`, body: { valueJson: '5' } })
    expect([listed(), single()]).toEqual(['5', '5'])
    await vi.waitFor(() => expect(watch.last()).toMatchObject({ value: { valueJson: '5' } }))
    expect(backend.listRequests).toBe(1)
    backend.value = '5'
    write.respond(true)
    await expect(done).resolves.toBeUndefined()
    await vi.waitFor(() => expect(backend.listRequests).toBe(2))
    await settleQueries(queryClient)
  })

  it('counts up from the cached value', async () => {
    await watched()

    const done = increment(2)
    const write = await sent(1)

    expect(write).toMatchObject({ url: `/api/helpers/${id}/increment`, body: { delta: 2 } })
    expect(listed()).toBe('3')
    write.respond(true)
    await done
  })

  it('puts the value back when the write fails and rejects with the error of the request', async () => {
    await watched()
    queryClient.setQueryData(queryKeys.helper(id), helper('1'))

    const error = failure(set('5'))
    ;(await sent(1)).respond(false)

    expect(await error).toMatchObject({ name: 'ApiError', status: 500 })
    expect([listed(), single()]).toEqual(['1', '1'])
    await vi.waitFor(() => expect(backend.listRequests).toBe(2))
  })

  it('keeps a value pushed during the write when the write fails', async () => {
    const watch = await watched()

    const error = failure(set('5'))
    const write = await sent(1)
    backend.value = '8'
    push('8', 11)
    write.respond(false)
    await error

    expect(listed()).toBe('8')
    await settleQueries(queryClient)
    expect(watch.last()).toMatchObject({ value: { valueJson: '8' } })
  })

  it('leaves the value of a second write alone when the first one fails', async () => {
    await watched()

    const first = failure(increment(1))
    const firstWrite = await sent(1)
    const second = increment(1)
    const secondWrite = await sent(2)
    expect(listed()).toBe('3')
    backend.value = '3'
    firstWrite.respond(false)
    await first

    expect(listed()).toBe('3')
    secondWrite.respond(true)
    await second
    await settleQueries(queryClient)
  })

  it('goes back to the value of the first write when the second one fails', async () => {
    await watched()
    stopWatching()

    const first = set('5')
    const firstWrite = await sent(1)
    const second = failure(set('9'))
    const secondWrite = await sent(2)
    secondWrite.respond(false)
    await second

    expect(listed()).toBe('5')
    firstWrite.respond(true)
    await first
  })

  it.each([
    ['succeeds', true],
    ['fails', false],
  ])('does not touch the cache of the next session when the write %s', async (_name, ok) => {
    await watched()
    const done = failure(set('5'))
    const write = await sent(1)
    stopWatching()

    tearDownSessionState()
    queryClient.setQueryData(queryKeys.helpers(null), [helper('5')])
    write.respond(ok)
    await done

    expect(listed()).toBe('5')
    expect(queryClient.getQueryState(queryKeys.helpers(null))?.isInvalidated).toBe(false)
  })

  it('writes nothing optimistic into a session that began before the write was sent', async () => {
    queryClient.setQueryData(queryKeys.helpers(null), [helper('1')])

    const done = set('5')
    tearDownSessionState()
    queryClient.setQueryData(queryKeys.helpers(null), [helper('1')])
    const write = await sent(1)

    expect(listed()).toBe('1')
    write.respond(true)
    await done
  })
})
