import type { ReactNode } from 'react'
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query'
import { act, renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { patchDevice } from './deviceStore'
import { BASIC_AVAILABILITY_REFETCH_MS, basicDeviceListQueryOptions } from './typedDevicesQuery'

describe('basicDeviceListQueryOptions', () => {
  const PUSH_EVERY_MS = 20_000
  const PUSHES_PER_INTERVAL = BASIC_AVAILABILITY_REFETCH_MS / PUSH_EVERY_MS

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] })
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.restoreAllMocks()
  })

  it('reads the list again after five minutes while devices keep pushing', async () => {
    const id = '00000000-0000-4000-8000-000000000001'
    const read = vi
      .spyOn(apiClient.devices, 'getTypedDevices')
      .mockResolvedValue([{ id, deviceType: 'Light' }] as unknown as TypedDeviceSummary[])
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>
    renderHook(() => useQuery(basicDeviceListQueryOptions), { wrapper })
    await act(() => vi.advanceTimersByTimeAsync(0))

    for (let sent = 1; sent < PUSHES_PER_INTERVAL; sent += 1) {
      await act(() => vi.advanceTimersByTimeAsync(PUSH_EVERY_MS))
      act(() => patchDevice(client, id, (device) => ({ ...device, capturedAtUtc: new Date().toISOString() })))
    }
    expect(read).toHaveBeenCalledTimes(1)

    await act(() => vi.advanceTimersByTimeAsync(PUSH_EVERY_MS))

    expect(read).toHaveBeenCalledTimes(2)
  })
})
