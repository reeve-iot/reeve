import React from 'react'
import { renderHook } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { useSaveDashboard } from './useSaveDashboard'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import type { DashboardDefinition } from '../types'

function wrapper(client: QueryClient) {
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return React.createElement(QueryClientProvider, { client }, children)
  }
}

const draft = { version: 1, root: { id: 'root', type: 'container', children: [] } } as unknown as DashboardDefinition

describe('useSaveDashboard', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('seeds the personal cache from the write response so a just-saved widget survives Exit', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.dashboards.personal, [
      { id: 'dash-1', name: 'My Dashboard', sortOrder: 0, definitionJson: '{"old":true}' },
    ])

    const persisted = { id: 'dash-1', name: 'My Dashboard', sortOrder: 0, definitionJson: '{"new":true}' }
    vi.spyOn(apiClient.dashboards, 'updatePersonal').mockResolvedValue(persisted as never)

    const { result } = renderHook(() => useSaveDashboard('dash-1', 'personal'), { wrapper: wrapper(client) })

    await result.current.save(draft)

    const cached = client.getQueryData(queryKeys.dashboards.personal) as Array<{ id: string; definitionJson: string }>
    expect(cached[0].definitionJson).toBe('{"new":true}')
  })

  it('does NOT trigger an immediate personal refetch that could clobber the fresh cache', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.dashboards.personal, [
      { id: 'dash-1', name: 'My Dashboard', sortOrder: 0, definitionJson: '{"old":true}' },
    ])
    vi.spyOn(apiClient.dashboards, 'updatePersonal').mockResolvedValue(
      { id: 'dash-1', name: 'My Dashboard', sortOrder: 0, definitionJson: '{"new":true}' } as never,
    )

    const refetchSpy = vi.spyOn(client, 'refetchQueries')
    const { result } = renderHook(() => useSaveDashboard('dash-1', 'personal'), { wrapper: wrapper(client) })

    await result.current.save(draft)

    expect(refetchSpy).not.toHaveBeenCalled()
  })

  it.each([
    ['replaces them with what the response names', [{ location: 'widget:root/b', kind: 'device', targetId: 'b' }], ['widget:root/b']],
    ['keeps them when the response omits the field', undefined, ['widget:root/a']],
  ])('on the missing references, %s', async (_name, returned, expected) => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.dashboards.shared, [
      { id: 'dash-1', name: 'Board', isDefault: false, definitionJson: '{}', missingReferences: [{ location: 'widget:root/a', kind: 'device', targetId: 'a' }] },
    ])
    vi.spyOn(apiClient.dashboards, 'updateShared').mockResolvedValue(
      { id: 'dash-1', name: 'Board', isDefault: false, definitionJson: '{}', ...(returned ? { missingReferences: returned } : {}) } as never,
    )
    const { result } = renderHook(() => useSaveDashboard('dash-1', 'shared'), { wrapper: wrapper(client) })

    await result.current.save(draft)

    const cached = client.getQueryData(queryKeys.dashboards.shared) as Array<{ missingReferences: Array<{ location: string }> }>
    expect(cached[0].missingReferences.map((reference) => reference.location)).toEqual(expected)
  })
})
