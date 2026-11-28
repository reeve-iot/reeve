import { beforeEach, describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { z } from 'zod'
import { server } from '../test/server'
import { apiRequest } from './http'
import { apiClient } from './api'
import { useAuthStore } from '../features/auth/authStore'
import { buildUser } from '../test/fixtures'

const URL = '/api/credential-recheck-test'

function signIn() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
}

describe('http.ts — a credential re-check 401 is not a session verdict', () => {
  beforeEach(() => {
    signIn()
  })

  it('keeps the session when a flagged route refuses the credential', async () => {
    server.use(
      http.post(URL, () =>
        HttpResponse.json({ title: 'Unauthorized', detail: 'Invalid password', status: 401 }, { status: 401 })),
    )

    const error = await apiRequest(
      { url: URL, method: 'POST', credentialRecheck: true },
      z.any(),
    ).catch((e: unknown) => e)

    expect((error as { status?: number }).status).toBe(401)
    expect(useAuthStore.getState().status).toBe('authenticated')
  })

  it('still ends the session when a flagged route says there is no principal', async () => {
    server.use(
      http.post(URL, () =>
        HttpResponse.json({ title: 'Unauthorized', detail: 'Unauthenticated', status: 401 }, { status: 401 })),
    )

    await apiRequest({ url: URL, method: 'POST', credentialRecheck: true }, z.any()).catch(() => undefined)

    expect(useAuthStore.getState().status).toBe('anonymous')
  })

  it('still ends the session on a bare 401 with no ProblemDetails body', async () => {
    signIn()
    server.use(http.post(URL, () => new HttpResponse(null, { status: 401 })))

    await apiRequest({ url: URL, method: 'POST', credentialRecheck: true }, z.any()).catch(() => undefined)

    expect(useAuthStore.getState().status).toBe('anonymous')
  })

  it('keeps the session when the change-password form is told the current password is wrong', async () => {
    signIn()
    server.use(
      http.post('/api/users/me/password', () =>
        HttpResponse.json(
          { title: 'Unauthorized', detail: 'Current password is incorrect.', status: 401 },
          { status: 401 },
        )),
    )

    await apiClient.auth
      .changePassword({ currentPassword: 'wrong', newPassword: 'x', confirmNewPassword: 'x' })
      .catch(() => undefined)

    expect(useAuthStore.getState().status).toBe('authenticated')
  })

  it('still ends the session on an unflagged 401', async () => {
    signIn()
    server.use(
      http.post(URL, () =>
        HttpResponse.json({ title: 'Unauthorized', detail: 'Invalid password', status: 401 }, { status: 401 })),
    )

    await apiRequest({ url: URL, method: 'POST' }, z.any()).catch(() => undefined)

    expect(useAuthStore.getState().status).toBe('anonymous')
  })
})
