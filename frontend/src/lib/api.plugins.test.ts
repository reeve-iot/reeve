import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { server } from '../test/server'
import { apiClient } from './api'

describe('apiClient.plugins.uninstallType', () => {
  it('DELETEs the type at a path whose id is percent-encoded', async () => {
    let method = ''
    let pathname = ''
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', ({ request }) => {
        method = request.method
        pathname = new URL(request.url).pathname
        return new HttpResponse(null, { status: 204 })
      }),
    )

    await apiClient.plugins.uninstallType('acme agent+pro.v1')

    expect(method).toBe('DELETE')
    expect(pathname).toBe('/api/plugins/types/acme%20agent%2Bpro.v1')
  })

  it('asks for the outcome and returns the runs a newer backend names', async () => {
    let prefer: string | null = null
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', ({ request }) => {
        prefer = request.headers.get('prefer')
        return HttpResponse.json({
          blocks: 'kept',
          runs: [{
            executionId: '11111111-1111-4111-8111-111111111111',
            workflowId: '22222222-2222-4222-8222-222222222222',
            workflowName: 'Morning',
            status: 'Running',
          }],
          reason: null,
        })
      }),
    )

    const outcome = await apiClient.plugins.uninstallType('acme-agent')

    expect(prefer).toBe('return=representation')
    expect(outcome?.blocks).toBe('kept')
    expect(outcome?.runs.map((run) => run.workflowName)).toEqual(['Morning'])
  })

  it('accepts an older backend that answers 204 with no body', async () => {
    server.use(
      http.delete('/api/plugins/types/:pluginTypeId', () => new HttpResponse(null, { status: 204 })),
    )

    await expect(apiClient.plugins.uninstallType('acme-agent')).resolves.toBeUndefined()
  })
})
