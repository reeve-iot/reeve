import { act } from '@testing-library/react'
import type { HubConnection } from '@microsoft/signalr'
import type { QueryClient } from '@tanstack/react-query'
import type { ChangeKind } from '../contracts/generated/ops'
import { followChanges } from '../features/realtime/followChanges'
import { queryClient } from '../lib/queryClient'

export function changesFrom(client: QueryClient = queryClient) {
  const handlers = new Map<string, (payload: unknown) => void>()
  const connection = { on: (name: string, handler: (payload: unknown) => void) => handlers.set(name, handler) }
  followChanges(connection as unknown as HubConnection, client)
  return (kind: ChangeKind, ids?: string[]) => act(() => handlers.get('changed')!({ kind, ids }))
}
