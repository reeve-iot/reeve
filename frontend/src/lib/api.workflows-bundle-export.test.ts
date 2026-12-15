import { beforeEach, describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { server } from '../test/server'
import { apiClient } from './api'
import { ApiError } from './http'
import { useAuthStore } from '../features/auth/authStore'
import { buildUser } from '../test/fixtures'

describe('GET /api/workflows/bundle/export', () => {
  beforeEach(() => {
    useAuthStore.getState().setAuthenticated(buildUser(['workflows.manage']))
  })

  it('keeps a successful ZIP answer as a Blob of the same type', async () => {
    server.use(http.get('*/api/workflows/bundle/export', () =>
      new HttpResponse(new Uint8Array([80, 75, 3, 4]), { headers: { 'Content-Type': 'application/zip' } })))

    const blob = await apiClient.workflows.exportBundle(['a'])

    expect(blob).toBeInstanceOf(Blob)
    expect(blob.type).toBe('application/zip')
    expect(blob.size).toBe(4)
  })

  it('reads the server reason from a JSON problem answered to the Blob request', async () => {
    server.use(http.get('*/api/workflows/bundle/export', () =>
      HttpResponse.json({ title: 'Payload Too Large', detail: 'The bundle is too large.', status: 413 }, {
        status: 413,
        headers: { 'Content-Type': 'application/problem+json' },
      })))

    const error = await apiClient.workflows.exportBundle(['a']).catch((thrown: unknown) => thrown)

    expect(error).toBeInstanceOf(ApiError)
    expect((error as ApiError).message).toBe('The bundle is too large.')
    expect((error as ApiError).status).toBe(413)
  })

  it('falls back to the generic message when the failure body is not JSON', async () => {
    server.use(http.get('*/api/workflows/bundle/export', () =>
      new HttpResponse('upstream down', { status: 502, headers: { 'Content-Type': 'text/plain' } })))

    const error = await apiClient.workflows.exportBundle(['a']).catch((thrown: unknown) => thrown)

    expect(error).toBeInstanceOf(ApiError)
    expect((error as ApiError).status).toBe(502)
  })
})
