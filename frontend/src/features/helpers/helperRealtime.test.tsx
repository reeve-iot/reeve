import React from 'react'
import { act, renderHook, screen, waitFor } from '@testing-library/react'
import { HubConnectionBuilder } from '@microsoft/signalr'
import { QueryClientProvider, useQueries, useQuery } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Helper } from '../../contracts/helperContracts'
import { apiClient } from '../../lib/api'
import { queryClient, tearDownSessionState } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { buildUser } from '../../test/fixtures'
import { render } from '../../test/render'
import { useAuthStore } from '../auth/authStore'
import { HelperBooleanWidget } from '../dashboard/widgets/HelperBooleanWidget'
import { HelperCounterWidget } from '../dashboard/widgets/HelperCounterWidget'
import { HelperNumberWidget } from '../dashboard/widgets/HelperNumberWidget'
import { helperQueryOptions, useHelperRealtime } from './helperRealtime'
import { HelpersPage } from './HelpersPage'
import { LinkedHelpersSection } from './LinkedHelpersSection'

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

const showsText = async (value: string) => {
  expect(await screen.findByText(value)).toBeInTheDocument()
}

const showsSwitch = async (value: string) => {
  const toggle = await screen.findByRole('switch')
  await waitFor(() => expect((toggle as HTMLInputElement).checked).toBe(value === 'true'))
}

const screens: {
  name: string
  type: Helper['type']
  before: string
  after: string
  ui: React.ReactElement
  shows: (value: string) => Promise<void>
}[] = [
  { name: 'the helpers page', type: 'Number', before: '41', after: '42', ui: <HelpersPage />, shows: showsText },
  {
    name: 'the linked helpers of a device',
    type: 'Number',
    before: '41',
    after: '42',
    ui: <LinkedHelpersSection deviceId="bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb" deviceName="Kitchen Light" />,
    shows: showsText,
  },
  {
    name: 'the boolean widget',
    type: 'Boolean',
    before: 'false',
    after: 'true',
    ui: <HelperBooleanWidget widget={{ type: 'helperBoolean', helperId: HELPER_ID }} />,
    shows: showsSwitch,
  },
  {
    name: 'the number widget',
    type: 'Number',
    before: '41',
    after: '42',
    ui: <HelperNumberWidget widget={{ type: 'helperNumber', helperId: HELPER_ID }} />,
    shows: showsText,
  },
  {
    name: 'the counter widget',
    type: 'Counter',
    before: '41',
    after: '42',
    ui: <HelperCounterWidget widget={{ type: 'helperCounter', helperId: HELPER_ID }} />,
    shows: showsText,
  },
]

const settle = () => act(async () => { await Promise.resolve() })

const reconnect = () => act(() => (connection()!.onreconnected.mock.calls[0][0] as () => void)())

function holdFirstStart() {
  let open: () => void = () => {}
  const started = new Promise<void>((resolve) => { open = resolve })
  const build = HubConnectionBuilder.prototype.build
  vi.spyOn(HubConnectionBuilder.prototype, 'build').mockImplementationOnce(function (this: HubConnectionBuilder) {
    const built = build.call(this)
    built.start = () => started
    return built
  })
  return () => act(async () => { open(); await started })
}

const useDetail = (read: () => Promise<Helper>) => {
  useHelperRealtime()
  return useQuery({ queryKey: queryKeys.helper(HELPER_ID), queryFn: read, ...helperQueryOptions })
}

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
    const { result, unmount } = renderHook(() => useDetail(read), { wrapper })
    await settle()

    push(pushed(11, 'true'))
    act(() => answer(helper))

    await waitFor(() => expect(result.current.data).toMatchObject({ valueJson: 'true', version: 11 }))
    unmount()
  })

  it('reads the shown helpers again after a reconnect', async () => {
    const read = vi.fn().mockResolvedValue(helper)
    const { result, unmount } = renderHook(() => useDetail(read), { wrapper })
    await waitFor(() => expect(result.current.isFetching).toBe(false))
    await settle()
    expect(read).toHaveBeenCalledTimes(1)
    read.mockResolvedValue({ ...helper, valueJson: 'true', version: 20 })

    reconnect()

    await waitFor(() => expect(result.current.data?.valueJson).toBe('true'))
    expect(read).toHaveBeenCalledTimes(2)
    unmount()
  })

  it('does not read again what was answered before the first connection came up', async () => {
    const connect = holdFirstStart()
    const read = vi.fn().mockResolvedValue(helper)
    const ids = Array.from({ length: 20 }, (_, index) => `helper-${index}`)
    const { result, unmount } = renderHook(
      () => {
        useHelperRealtime()
        return useQueries({
          queries: ids.map((id) => ({ queryKey: queryKeys.helper(id), queryFn: read, ...helperQueryOptions })),
        })
      },
      { wrapper },
    )
    await waitFor(() => expect(result.current.every((query) => query.isSuccess)).toBe(true))

    await connect()

    expect(read).toHaveBeenCalledTimes(20)
    unmount()
  })

  it('reads again on the first connection what failed or was cached before the subscription', async () => {
    const connect = holdFirstStart()
    const failed = vi.fn().mockRejectedValue(new Error('offline'))
    const cached = vi.fn().mockResolvedValue(helper)
    queryClient.setQueryData(queryKeys.helper('cached'), helper, { updatedAt: Date.now() - 1_000 })
    const { result, unmount } = renderHook(
      () => {
        useHelperRealtime()
        return useQueries({
          queries: [
            { queryKey: queryKeys.helper('failed'), queryFn: failed, retry: false, ...helperQueryOptions },
            { queryKey: queryKeys.helper('cached'), queryFn: cached, ...helperQueryOptions },
          ],
        })
      },
      { wrapper },
    )
    await waitFor(() => expect(result.current[0].isError).toBe(true))
    expect(cached).not.toHaveBeenCalled()

    await connect()

    expect(failed).toHaveBeenCalledTimes(2)
    expect(cached).toHaveBeenCalledTimes(1)
    unmount()
  })

  it('takes the lower version a read answers after a reconnect and compares later messages with it', async () => {
    const read = vi.fn().mockResolvedValue(helper)
    const { result, unmount } = renderHook(() => useDetail(read), { wrapper })
    await waitFor(() => expect(result.current.isSuccess).toBe(true))
    push(pushed(100, 'true'))
    read.mockResolvedValue({ ...helper, valueJson: 'false', version: 50 })

    reconnect()

    await waitFor(() => expect(result.current.data).toMatchObject({ valueJson: 'false', version: 50 }))
    push(pushed(51, 'true'))
    await waitFor(() => expect(result.current.data).toMatchObject({ valueJson: 'true', version: 51 }))
    unmount()
  })

  it('forgets the pushed values when the session is torn down', async () => {
    const { unmount } = renderHook(() => useHelperRealtime(), { wrapper })
    await settle()
    push(pushed(11, 'true'))

    act(() => tearDownSessionState())
    const next = await queryClient.fetchQuery({
      queryKey: queryKeys.helper(HELPER_ID),
      queryFn: () => Promise.resolve(helper),
      ...helperQueryOptions,
    })

    expect(next).toMatchObject({ valueJson: 'false', version: 10 })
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

  it.each(screens)('shows a pushed value on $name without a read', async ({ type, before, after, ui, shows }) => {
    const shown = { ...helper, type, valueJson: before }
    const get = vi.spyOn(apiClient.helpers, 'get').mockResolvedValue(shown)
    const list = vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([shown])
    render(ui)
    await shows(before)
    get.mockClear()
    list.mockClear()

    push(pushed(11, after))

    await shows(after)
    expect(get).not.toHaveBeenCalled()
    expect(list).not.toHaveBeenCalled()
  })
})
