import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { apiClient } from '../lib/api'
import { queryClient } from '../lib/queryClient'
import { typedDevicesQueryOptions } from '../features/devices/typedDevicesQuery'
import { server } from './server'

type Json = null | boolean | number | string | Json[] | { [key: string]: Json }

function nullPropertyPaths(node: Json, path: string): string[] {
  if (Array.isArray(node)) return node.flatMap((child, i) => nullPropertyPaths(child, `${path}[${i}]`))
  if (node === null || typeof node !== 'object') return []
  return Object.entries(node).flatMap(([key, value]) => {
    if (value === null) return path.endsWith('.canonicalState') ? [] : [`${path}.${key}`]
    return nullPropertyPaths(value, `${path}.${key}`)
  })
}

describe('device list MSW handler', () => {
  it('serves the lean view like the backend: no capability rows, empty raw properties, no null members', async () => {
    const body = (await (await fetch('/api/devices?view=lean')).json()) as Json[]

    expect(body.length).toBeGreaterThan(0)
    for (const item of body as { [key: string]: Json }[]) {
      expect('capabilities' in item).toBe(false)
      expect(item.unmappedProperties).toEqual([])
    }
    expect(nullPropertyPaths(body, '$')).toEqual([])
  })

  it('serves the full shape, null members included, without the lean view', async () => {
    const body = (await (await fetch('/api/devices')).json()) as Json[]

    expect(nullPropertyPaths(body, '$').length).toBeGreaterThan(0)
  })
})

describe('the SPA device list query', () => {
  it('asks for the lean view, so a client that does not ask for it keeps getting the full list', async () => {
    let requested: URL | undefined
    server.use(
      http.get('/api/devices', ({ request }) => {
        requested = new URL(request.url)
        return HttpResponse.json([])
      }),
    )

    await queryClient.fetchQuery({ ...typedDevicesQueryOptions, staleTime: 0 })

    expect(requested?.searchParams.get('view')).toBe('lean')
    queryClient.clear()
  })

  it('parses the lean list the handler serves', async () => {
    await expect(apiClient.devices.getTypedDevices()).resolves.not.toHaveLength(0)
  })
})
