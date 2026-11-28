import { describe, it, expect, beforeAll, afterAll } from 'vitest'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { apiClient } from './api'

let capturedDiagnosticsHeaders: Headers | null = null
let capturedExportHeaders: Headers | null = null

const server = setupServer(
  http.get('/api/plugins/instances/:instanceId/diagnostics', ({ request }) => {
    capturedDiagnosticsHeaders = request.headers
    return new HttpResponse(JSON.stringify({ ok: true }), {
      headers: {
        'Content-Type': 'application/json',
        'Content-Disposition': 'attachment; filename="diagnostics-test-id.json"',
      },
    })
  }),

  http.get('/api/workflows/bundle/export', ({ request }) => {
    capturedExportHeaders = request.headers
    return new HttpResponse('bundle-data', {
      headers: { 'Content-Type': 'application/octet-stream' },
    })
  }),
)

beforeAll(() => server.listen({ onUnhandledFrame: 'error' }))
afterAll(() => server.close())

describe('cookie-auth endpoints must not carry a Bearer token', () => {
  it('downloadDiagnostics does not send an Authorization header', async () => {
    capturedDiagnosticsHeaders = null

    await apiClient.plugins.downloadDiagnostics('test-id')

    expect(capturedDiagnosticsHeaders).not.toBeNull()
    expect(
      (capturedDiagnosticsHeaders as Headers).get('Authorization'),
    ).toBeNull()
  })

  it('exportBundle does not send an Authorization header', async () => {
    capturedExportHeaders = null

    await apiClient.workflows.exportBundle(['workflow-1'])

    expect(capturedExportHeaders).not.toBeNull()
    expect(
      (capturedExportHeaders as Headers).get('Authorization'),
    ).toBeNull()
  })
})
