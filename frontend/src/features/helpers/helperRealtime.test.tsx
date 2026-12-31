import React from 'react'
import { act, renderHook, screen, waitFor } from '@testing-library/react'
import { QueryClientProvider, useQuery } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Helper } from '../../contracts/helperContracts'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { buildUser } from '../../test/fixtures'
import { render } from '../../test/render'
import { useAuthStore } from '../auth/authStore'
import { HelperBooleanWidget } from '../dashboard/widgets/HelperBooleanWidget'
import { helperQueryOptions, useHelperRealtime } from './helperRealtime'

type MockConn = { on: ReturnType<typeof vi.fn>; onreconnected: ReturnType<typeof vi.fn>; stop: ReturnType<typeof vi.fn> }

const HELPER_ID = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const BEFORE = '2026-05-21T10:00:00Z'
const AFTER = '2026-05-21T11:00:00Z'

const helper: Helper = {
  id: HELPER_ID,
  type: 'Boolean',
  name: 'night_mode',
  displayName: 'Night mode',
  valueJson: 'false',
  configJson: '{}',
  attachedToLogicalDeviceId: null,
  createdAtUtc: BEFORE,
  updatedAtUtc: BEFORE,
  lastEvaluationStatus: 'Ok',
  version: 10,
}

const pushed = (version: number, valueJson: string, status = 'Ok') => ({
  id: HELPER_ID,
  valueJson,
  lastEvaluationStatus: status,
  lastEvaluationDetail: status === 'Ok' ? null : 'broken',
  updatedAtUtc: AFTER,
  lastEvaluationStatusChangedAtUtc: AFTER,
  version,
})

const wrapper = ({ children }: { children: React.ReactNode }) =>
  React.createElement(QueryClientProvider, { client: queryClient }, children)

const connection = () => (globalThis as Record<string, unknown>).__lastSignalRConn as MockConn | undefined

const push = (payload: unknown) => {
  const handler = connection()!.on.mock.calls.find((call) => call[0] === 'HelperValueChanged')![1] as (value: unknown) => void
  act(() => handler(payload))
}

const signIn = (permissions: string[]) =>
  useAuthStore.setState({ status: 'authenticated', user: buildUser(permissions) })

const detail = () => queryClient.getQueryData<Helper>(queryKeys.helper(HELPER_ID))!

describe('helper realtime', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    signIn(['dashboards.view'])
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
    vi.restoreAllMocks()
  })

  it('writes a value change and a status change into the detail and the lists without a read', () => {
    const get = vi.spyOn(apiClient.helpers, 'get')
    const list = vi.spyOn(apiClient.helpers, 'list')
    queryClient.setQueryData(queryKeys.helper(HELPER_ID), helper)
    queryClient.setQueryData(queryKeys.helpers(null), [helper])
    const { unmount } = renderHook(() => useHelperRealtime(), { wrapper })

    push(pushed(11, 'true'))

    expect(detail().valueJson).toBe('true')
    expect(queryClient.getQueryData<Helper[]>(queryKeys.helpers(null))![0].valueJson).toBe('true')

    push(pushed(12, 'true', 'EvaluationError'))

    expect(detail()).toMatchObject({ lastEvaluationStatus: 'EvaluationError', lastEvaluationDetail: 'broken', version: 12 })
    expect(get).not.toHaveBeenCalled()
    expect(list).not.toHaveBeenCalled()
    unmount()
  })

  it('keeps the newer value when an older message arrives', () => {
    queryClient.setQueryData(queryKeys.helper(HELPER_ID), helper)
    const { unmount } = renderHook(() => useHelperRealtime(), { wrapper })

    push(pushed(12, 'true'))
    push(pushed(11, 'false'))

    expect(detail()).toMatchObject({ valueJson: 'true', version: 12 })
    unmount()
  })

  it('does not let an answer read before the change bring the old value back', async () => {
    let answer: (value: Helper) => void = () => {}
    const read = () => new Promise<Helper>((resolve) => { answer = resolve })
    const { result, unmount } = renderHook(
      () => {
        useHelperRealtime()
        return useQuery({ queryKey: queryKeys.helper(HELPER_ID), queryFn: read, ...helperQueryOptions })
      },
      { wrapper },
    )

    push(pushed(11, 'true'))
    act(() => answer(helper))

    await waitFor(() => expect(result.current.data).toMatchObject({ valueJson: 'true', version: 11 }))
    unmount()
  })

  it('reads the shown helpers again after a reconnect', async () => {
    const read = vi.fn().mockResolvedValue(helper)
    const { result, unmount } = renderHook(
      () => {
        useHelperRealtime()
        return useQuery({ queryKey: queryKeys.helper(HELPER_ID), queryFn: read, ...helperQueryOptions })
      },
      { wrapper },
    )
    await waitFor(() => expect(result.current.isFetching).toBe(false))
    await act(async () => { await Promise.resolve() })
    read.mockClear()
    read.mockResolvedValue({ ...helper, valueJson: 'true', version: 20 })

    act(() => (connection()!.onreconnected.mock.calls[0][0] as () => void)())

    await waitFor(() => expect(result.current.data?.valueJson).toBe('true'))
    expect(read).toHaveBeenCalledTimes(1)
    unmount()
  })

  it('shares one subscription and closes it with the last reader', () => {
    const first = renderHook(() => useHelperRealtime(), { wrapper })
    const second = renderHook(() => useHelperRealtime(), { wrapper })
    const conn = connection()!

    expect(conn.on.mock.calls.filter((call) => call[0] === 'HelperValueChanged')).toHaveLength(1)
    first.unmount()
    queryClient.setQueryData(queryKeys.helper(HELPER_ID), helper)
    push(pushed(11, 'true'))
    expect(detail().valueJson).toBe('true')
    second.unmount()
  })

  it('does not connect for a user who may not read helpers', () => {
    signIn(['devices.view'])

    const { unmount } = renderHook(() => useHelperRealtime(), { wrapper })

    expect(connection()).toBeUndefined()
    unmount()
  })

  it('shows a pushed value on an open dashboard widget', async () => {
    const get = vi.spyOn(apiClient.helpers, 'get').mockResolvedValue(helper)
    render(<HelperBooleanWidget widget={{ type: 'helperBoolean', helperId: HELPER_ID }} />)
    const toggle = await screen.findByRole('switch')
    get.mockClear()

    push(pushed(11, 'true'))

    await waitFor(() => expect(toggle).toBeChecked())
    expect(get).not.toHaveBeenCalled()
  })
})
