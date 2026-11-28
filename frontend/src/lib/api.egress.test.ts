import { describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { server } from '../test/server'
import { apiClient } from './api'

describe('apiClient.egress', () => {
  it('listAllowlist GETs the allowlist and parses entries', async () => {
    server.use(
      http.get('/api/admin/egress/allowlist', () =>
        HttpResponse.json([
          {
            id: '11111111-1111-1111-1111-111111111111',
            kind: 'Host',
            pattern: 'a.example.com',
            enabled: true,
            note: null,
            source: 'config',
            createdByUserId: null,
            createdAtUtc: '2026-01-01T00:00:00.000Z',
          },
        ]),
      ),
    )
    const entries = await apiClient.egress.listAllowlist()
    expect(entries).toHaveLength(1)
    expect(entries[0].source).toBe('config')
  })

  it('addAllowlist POSTs the entries array', async () => {
    let body: unknown
    server.use(
      http.post('/api/admin/egress/allowlist', async ({ request }) => {
        body = await request.json()
        return HttpResponse.json(
          [
            {
              id: '22222222-2222-2222-2222-222222222222',
              kind: 'Host',
              pattern: 'b.example.com',
              enabled: true,
              note: null,
              source: 'db',
              createdByUserId: null,
              createdAtUtc: '2026-01-01T00:00:00.000Z',
            },
          ],
          { status: 201 },
        )
      }),
    )
    const created = await apiClient.egress.addAllowlist({
      entries: [{ kind: 'Host', pattern: 'b.example.com', note: null }],
    })
    expect(created).toHaveLength(1)
    expect(body).toEqual({ entries: [{ kind: 'Host', pattern: 'b.example.com', note: null }] })
  })

  it('getBlocked builds a URLSearchParams query string', async () => {
    let search = ''
    server.use(
      http.get('/api/admin/egress/blocked', ({ request }) => {
        search = new URL(request.url).search
        return HttpResponse.json({ entries: [], page: 2, pageSize: 10, totalCount: 0 })
      }),
    )
    await apiClient.egress.getBlocked({ host: 'evil.test', reason: 'BlockedPrivateIp', page: 2, pageSize: 10 })
    expect(search).toContain('host=evil.test')
    expect(search).toContain('reason=BlockedPrivateIp')
    expect(search).toContain('page=2')
    expect(search).toContain('pageSize=10')
  })

  it('unblock POSTs the blocked event id', async () => {
    let body: unknown
    server.use(
      http.post('/api/admin/egress/allowlist/unblock', async ({ request }) => {
        body = await request.json()
        return HttpResponse.json(
          {
            id: '44444444-4444-4444-4444-444444444444',
            kind: 'Host',
            pattern: 'evil.test',
            enabled: true,
            note: 'Unblocked',
            source: 'db',
            createdByUserId: null,
            createdAtUtc: '2026-01-01T00:00:00.000Z',
          },
          { status: 201 },
        )
      }),
    )
    const entry = await apiClient.egress.unblock({ blockedEgressEventId: '55555555-5555-5555-5555-555555555555' })
    expect(entry.pattern).toBe('evil.test')
    expect(body).toEqual({ blockedEgressEventId: '55555555-5555-5555-5555-555555555555' })
  })

  it('exportBlockedCsv fetches a blob and triggers a download', async () => {
    server.use(
      http.get('/api/admin/egress/blocked/export.csv', ({ request }) => {
        expect(new URL(request.url).search).toContain('host=evil.test')
        return new HttpResponse('host,reason\nevil.test,HostNotAllowlisted\n', {
          status: 200,
          headers: { 'Content-Type': 'text/csv' },
        })
      }),
    )
    const createObjectURL = vi.fn(() => 'blob:mock')
    ;(URL as unknown as { createObjectURL: unknown }).createObjectURL = createObjectURL
    ;(URL as unknown as { revokeObjectURL: unknown }).revokeObjectURL = vi.fn()
    const clickSpy = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {})

    await apiClient.egress.exportBlockedCsv({ host: 'evil.test' })

    expect(createObjectURL).toHaveBeenCalledTimes(1)
    expect(createObjectURL.mock.calls[0][0]).toBeInstanceOf(Blob)
    expect(clickSpy).toHaveBeenCalledTimes(1)

    clickSpy.mockRestore()
  })
})
