import { beforeEach, describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { z } from 'zod'
import { server } from '../test/server'
import { ApiError, apiRequest, isProviderUnavailable } from './http'
import { useAuthStore } from '../features/auth/authStore'
import { buildUser } from '../test/fixtures'

const URL = '/api/provider-unavailable-test'

function signIn() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
}

describe('http.ts — a provider outage is not a session verdict', () => {
  beforeEach(() => {
    signIn()
  })

  it('keeps the session when the server could not reach the provider', async () => {
    server.use(
      http.get(URL, () => new HttpResponse(null, { status: 503, headers: { 'Retry-After': '5' } })),
    )

    const error = await apiRequest({ url: URL, method: 'GET' }, z.any()).catch((thrown: unknown) => thrown)

    expect(isProviderUnavailable(error)).toBe(true)
    expect(useAuthStore.getState().status).toBe('authenticated')
    expect(useAuthStore.getState().user).not.toBeNull()
  })

  it.each([500, 502, 503, 504])('keeps the session on a %i without a problem body', async (status) => {
    server.use(http.get(URL, () => new HttpResponse('<html></html>', { status })))

    await expect(apiRequest({ url: URL, method: 'GET' }, z.any())).rejects.toMatchObject({ status })

    expect(useAuthStore.getState().status).toBe('authenticated')
  })

  it('keeps the session when nothing answers at all', async () => {
    server.use(http.get(URL, () => HttpResponse.error()))

    await expect(apiRequest({ url: URL, method: 'GET' }, z.any())).rejects.toBeInstanceOf(ApiError)

    expect(useAuthStore.getState().status).toBe('authenticated')
  })

  it('says in plain words that the database is not answering, and sends the failed write once', async () => {
    let writes = 0
    server.use(
      http.post(URL, () => {
        writes += 1
        return HttpResponse.json(
          { title: 'Service Unavailable', detail: 'Npgsql: connection refused', status: 503, errorCode: 'database_unavailable' },
          { status: 503 },
        )
      }),
    )

    await expect(apiRequest({ url: URL, method: 'POST' }, z.any())).rejects.toThrow(
      'The database is not answering. Try again in a moment.',
    )

    expect(writes).toBe(1)
    expect(useAuthStore.getState().status).toBe('authenticated')
  })

  it('still ends the session on the 401 a real session end answers with', async () => {
    server.use(
      http.get(URL, () =>
        HttpResponse.json({ title: 'Unauthorized', detail: 'OIDC session ended.', status: 401 }, { status: 401 })),
    )

    const error = await apiRequest({ url: URL, method: 'GET' }, z.any()).catch((thrown: unknown) => thrown)

    expect(isProviderUnavailable(error)).toBe(false)
    expect(useAuthStore.getState().status).toBe('anonymous')
  })
})
