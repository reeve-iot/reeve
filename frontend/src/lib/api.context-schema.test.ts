import { describe, it, expect, beforeAll, afterAll } from 'vitest'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { apiClient } from './api'
import { ApiError } from './http'

const server = setupServer(
  http.get('/api/expressions/context-schema', () =>
    HttpResponse.json({
      namespaces: [
        { name: 'device', type: 'namespace', children: null },
        {
          name: 'trigger',
          type: 'namespace',
          children: [
            { name: 'zone', type: 'String', children: null, description: 'Zone the object was seen in.' },
            { name: 'id', type: 'String', children: null },
          ],
        },
      ],
    }),
  ),
)

beforeAll(() => server.listen({ onUnhandledFrame: 'error' }))
afterAll(() => server.close())

describe('apiClient.expressions.getContextSchema', () => {
  it('parses nested children as typed nodes rather than unknown', async () => {
    const result = await apiClient.expressions.getContextSchema('workflow:0b3f0a5c-1f2f-4a2e-9d0c-2f2b7e0a11aa')

    const trigger = result.namespaces.find((n) => n.name === 'trigger')
    expect(trigger).toBeDefined()

    expect(trigger!.children?.map((c) => c.name)).toEqual(['zone', 'id'])
    expect(trigger!.children?.[0].type).toBe('String')
  })

  it('keeps the description the backend declared for a leaf', async () => {
    const result = await apiClient.expressions.getContextSchema('global')

    const trigger = result.namespaces.find((n) => n.name === 'trigger')
    expect(trigger!.children?.[0].description).toBe('Zone the object was seen in.')
    expect(trigger!.children?.[1].description ?? null).toBeNull()
  })

  it('rejects a child that is not a schema node instead of passing it through', async () => {
    server.use(
      http.get('/api/expressions/context-schema', () =>
        HttpResponse.json({ namespaces: [{ name: 'trigger', type: 'namespace', children: [{ nope: 1 }] }] }),
      ),
    )

    const error = await apiClient.expressions.getContextSchema('global').catch((e: unknown) => e)

    expect(error).toBeInstanceOf(ApiError)
    expect((error as ApiError).status).toBeUndefined()
    expect((error as ApiError).message).toMatch(/expected string, received undefined/i)
  })
})
