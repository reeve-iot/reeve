import type { ReactNode } from 'react'
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query'
import { act, renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { BASIC_AVAILABILITY_REFETCH_MS, basicTypedDevicesQueryOptions } from './typedDevicesQuery'

describe('basicTypedDevicesQueryOptions', () => {
  const PUSH_EVERY_MS = 20_000
  const PUSHES_PER_INTERVAL = BASIC_AVAILABILITY_REFETCH_MS / PUSH_EVERY_MS

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] })
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.restoreAllMocks()
  })

  function watchList() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>
    renderHook(() => useQuery(basicTypedDevicesQueryOptions), { wrapper })
    const pushFor = async (count: number, everyMs = PUSH_EVERY_MS) => {
      for (let sent = 0; sent < count; sent += 1) {
        await act(() => vi.advanceTimersByTimeAsync(everyMs))
        act(() => {
          client.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) => current && [...current])
        })
      }
    }
    return { pushFor }
  }

  it('re-reads the list in its rhythm in a home whose devices keep pushing', async () => {
    const read = vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    const { pushFor } = watchList()
    await act(() => vi.advanceTimersByTimeAsync(0))
    expect(read).toHaveBeenCalledTimes(1)

    await pushFor(PUSHES_PER_INTERVAL - 1)
    expect(read).toHaveBeenCalledTimes(1)

    await pushFor(2)
    expect(read).toHaveBeenCalledTimes(2)

    await pushFor(PUSHES_PER_INTERVAL)
    expect(read).toHaveBeenCalledTimes(3)
  })

  it('re-reads the list in its rhythm when pushes come twice a second', async () => {
    const read = vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    const { pushFor } = watchList()
    await act(() => vi.advanceTimersByTimeAsync(0))

    await pushFor(BASIC_AVAILABILITY_REFETCH_MS / 500 + 1, 500)
    expect(read).toHaveBeenCalledTimes(2)
  })

  it('waits a whole interval after a failed re-read', async () => {
    const read = vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValueOnce([]).mockRejectedValue(new Error('no answer'))
    const { pushFor } = watchList()
    await act(() => vi.advanceTimersByTimeAsync(0))

    await pushFor(PUSHES_PER_INTERVAL + 1)
    expect(read).toHaveBeenCalledTimes(2)

    await pushFor(PUSHES_PER_INTERVAL - 2)
    expect(read).toHaveBeenCalledTimes(2)
  })
})
