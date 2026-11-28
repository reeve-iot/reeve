import type { QueryClient } from '@tanstack/react-query'
import { act, waitFor } from '@testing-library/react'
import { expect } from 'vitest'

export function yieldMacrotask(): Promise<void> {
  return new Promise<void>((resolve) => {
    setTimeout(resolve, 0)
  })
}

export async function flushPending(): Promise<void> {
  await act(async () => {
    await yieldMacrotask()
  })
}

export async function settleQueries(client: QueryClient): Promise<void> {
  await waitFor(() => expect(client.isFetching() + client.isMutating()).toBe(0))
  await flushPending()
}

export function fakeClockDeadline(ms: number): { passed: () => boolean } {
  let fired = false
  setTimeout(() => {
    fired = true
  }, ms)
  return { passed: () => fired }
}
