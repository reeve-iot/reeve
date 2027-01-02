import type { ReactNode } from 'react'
import { QueryObserver, QueryClientProvider, useQuery } from '@tanstack/react-query'
import { act, renderHook, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { server } from '../../test/server'
import { cachedDevice, listedDevices } from '../../test/devices'
import { settleQueries } from '../../test/settle'
import { readyValue, signInWith, stopWatching, watchRef } from '../../test/widgetWatch'
import { useDataHub } from '../realtime/useDataHub'
import { patchDevice } from './deviceStore'
import { useDevices } from './deviceTable'
import { deviceCoreQueryOptions, deviceQueryOptions } from './joinedDeviceRead'
import { deviceListQueryOptions } from './typedDevicesQuery'

const lamp = '00000000-0000-4000-8000-000000000001'
const button = '00000000-0000-4000-8000-000000000002'
const main = '00000000-0000-4000-8000-00000000000a'
const backup = '00000000-0000-4000-8000-00000000000b'

const off = { 'light.isOn': { kind: 'Toggle' as const, toggle: false } }
const on = { 'light.isOn': { kind: 'Toggle' as const, toggle: true } }

function listItem(id: string, overrides: Record<string, unknown> = {}) {
  return {
    id,
    sourceId: 'source',
    deviceType: 'Light',
    friendlyName: 'Lamp',
    availability: 'Online',
    freshness: 'fresh',
    capturedAtUtc: '2026-08-17T10:00:00Z',
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    canonicalState: off,
    isControllable: true,
    unmappedProperties: [],
    ...overrides,
  }
}

function detail(id: string, overrides: Record<string, unknown> = {}) {
  return { ...listItem(id), state: { raw: 'off' }, capabilities: [], recentCommands: [], ...overrides }
}

function held<T>(answer: () => T) {
  let release = () => {}
  const gate = new Promise<void>((resolve) => {
    release = resolve
  })
  return {
    release: () => release(),
    resolve: async () => {
      await gate
      return HttpResponse.json(answer() as Record<string, unknown>[])
    },
  }
}

const backend = {
  list: [] as Record<string, unknown>[],
  details: new Map<string, Record<string, unknown>>(),
  listRequests: 0,
}

beforeEach(() => {
  queryClient.clear()
  backend.list = [listItem(lamp)]
  backend.details = new Map([[lamp, detail(lamp)]])
  backend.listRequests = 0
  signInWith()
  server.use(
    http.get('/api/devices', () => {
      backend.listRequests += 1
      return HttpResponse.json(backend.list)
    }),
    http.get('/api/devices/bulk', ({ request }) =>
      HttpResponse.json(new URL(request.url).searchParams.getAll('ids').flatMap((id) => backend.details.get(id) ?? [])),
    ),
  )
})

afterEach(() => {
  stopWatching()
  queryClient.clear()
})

const wrapper = ({ children }: { children: ReactNode }) => (
  <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
)

function push(event: string, payload: unknown): void {
  const connection = (globalThis as Record<string, unknown>).__lastSignalRConn as { on: ReturnType<typeof vi.fn> }
  const handler = connection.on.mock.calls.find((call) => call[0] === event)![1] as (value: unknown) => void
  act(() => handler(payload))
}

const statePush = (id: string, capturedAtUtc: string) => ({
  deviceId: id,
  state: { raw: 'on' },
  capturedAtUtc,
  lastSeenAtUtc: capturedAtUtc,
  freshness: 'fresh',
  canonicalState: on,
})

describe('one entry per device', () => {
  it('keeps a push that arrives while both the list and the device are being read', async () => {
    await queryClient.query(deviceListQueryOptions)
    await queryClient.query(deviceQueryOptions(lamp))
    const list = held(() => backend.list)
    const single = held(() => [detail(lamp)])
    server.use(http.get('/api/devices', list.resolve), http.get('/api/devices/bulk', single.resolve))
    renderHook(() => useDataHub())
    const reads = [
      queryClient.query({ ...deviceListQueryOptions, staleTime: 0 }),
      queryClient.query({ ...deviceQueryOptions(lamp), staleTime: 0 }),
    ]

    push('deviceStateChanged', statePush(lamp, '2026-08-17T11:00:00Z'))
    single.release()
    await reads[1]
    expect(cachedDevice(queryClient, lamp)?.canonicalState).toEqual(on)
    list.release()
    await reads[0]
    await settleQueries(queryClient)

    expect(cachedDevice(queryClient, lamp)).toMatchObject({ canonicalState: on, details: { state: { raw: 'on' } } })
  })

  const reading = { canonicalState: on, capturedAtUtc: '2026-08-17T11:00:00Z', freshness: 'fresh' }

  it.each([
    { name: 'keeps a later reading of the same source', held: reading, listed: {}, expected: reading },
    {
      name: 'takes the older list reading of another source with the same external id',
      held: reading,
      listed: { activeSourceId: backup },
      expected: { activeSourceId: backup, canonicalState: off, capturedAtUtc: '2026-08-17T10:00:00Z' },
    },
    {
      name: 'takes a list reading later than its own',
      held: reading,
      listed: { capturedAtUtc: '2026-08-17T12:00:00Z' },
      expected: { canonicalState: off, capturedAtUtc: '2026-08-17T12:00:00Z' },
    },
  ])('$name, and everything else from the list', async ({ held: entry, listed, expected }) => {
    await queryClient.query(deviceListQueryOptions)
    backend.details.set(lamp, detail(lamp, entry))
    await queryClient.query(deviceQueryOptions(lamp))
    backend.list = [listItem(lamp, { friendlyName: 'Listed again', ...listed })]

    await queryClient.query({ ...deviceListQueryOptions, staleTime: 0 })

    expect(cachedDevice(queryClient, lamp)).toMatchObject({ friendlyName: 'Listed again', ...expected })
  })

  it.each([
    { name: 'during the read', early: true },
    { name: 'after the read', early: false },
  ])('takes the older reading of the new source, and a push of the old one $name changes nothing', async ({ early }) => {
    backend.details.set(lamp, detail(lamp, { activeSourceId: main, canonicalState: on, capturedAtUtc: '2026-08-17T11:00:00Z' }))
    await queryClient.query(deviceQueryOptions(lamp))
    const single = held(() => [detail(lamp, { activeSourceId: backup, capturedAtUtc: '2026-08-17T09:00:00Z' })])
    server.use(http.get('/api/devices/bulk', single.resolve))
    renderHook(() => useDataHub())
    const read = queryClient.query({ ...deviceQueryOptions(lamp), staleTime: 0 })
    const late = { ...statePush(lamp, '2026-08-17T11:30:00Z'), deviceSourceId: main }

    if (early) push('deviceStateChanged', late)
    single.release()
    await read
    if (!early) push('deviceStateChanged', late)
    await settleQueries(queryClient)

    expect(cachedDevice(queryClient, lamp)).toMatchObject({
      activeSourceId: backup,
      canonicalState: off,
      capturedAtUtc: '2026-08-17T09:00:00Z',
    })
  })

  it('reads a device again for a push of a source its copy does not know, and does not apply the push', async () => {
    backend.details.set(lamp, detail(lamp, { activeSourceId: main }))
    await queryClient.query(deviceQueryOptions(lamp))
    const single = held(() => [detail(lamp, { activeSourceId: backup, canonicalState: on })])
    server.use(http.get('/api/devices/bulk', single.resolve))
    renderHook(() => useDataHub())

    push('deviceStateChanged', { ...statePush(lamp, '2026-08-17T11:00:00Z'), deviceSourceId: backup })
    expect(cachedDevice(queryClient, lamp)).toMatchObject({ activeSourceId: main, canonicalState: off })
    single.release()

    await waitFor(() =>
      expect(cachedDevice(queryClient, lamp)).toMatchObject({ activeSourceId: backup, canonicalState: on }),
    )
  })

  it('reads a device once more when the push of the new source came during a read of the old one', async () => {
    backend.details.set(lamp, detail(lamp, { activeSourceId: main }))
    await queryClient.query(deviceQueryOptions(lamp))
    const answers = [detail(lamp, { activeSourceId: main }), detail(lamp, { activeSourceId: backup, canonicalState: on })]
    let reads = 0
    const first = held(() => [answers[0]])
    server.use(
      http.get('/api/devices/bulk', () => {
        reads += 1
        return reads === 1 ? first.resolve() : HttpResponse.json([answers[1]])
      }),
    )
    renderHook(() => useDataHub())
    const read = queryClient.query({ ...deviceQueryOptions(lamp), staleTime: 0 })

    push('deviceStateChanged', { ...statePush(lamp, '2026-08-17T11:00:00Z'), deviceSourceId: backup })
    first.release()
    await read

    await waitFor(() => expect(cachedDevice(queryClient, lamp)).toMatchObject({ activeSourceId: backup }))
    await settleQueries(queryClient)
    expect(reads).toBe(2)
  })

  it('reads a device whose last read failed again on a push of the new source', async () => {
    backend.details.set(lamp, detail(lamp, { activeSourceId: main }))
    await queryClient.query(deviceQueryOptions(lamp))
    server.use(http.get('/api/devices/bulk', () => new HttpResponse(null, { status: 500 })))
    renderHook(() => useDataHub())
    await queryClient.query({ ...deviceQueryOptions(lamp), staleTime: 0, retry: false }).catch(() => undefined)
    const single = held(() => [detail(lamp, { activeSourceId: backup, canonicalState: on })])
    server.use(http.get('/api/devices/bulk', single.resolve))

    push('deviceStateChanged', { ...statePush(lamp, '2026-08-17T11:00:00Z'), deviceSourceId: backup })
    expect(queryClient.getQueryState(queryKeys.typedDevice(lamp))?.error).not.toBeNull()
    single.release()

    await waitFor(() => expect(cachedDevice(queryClient, lamp)).toMatchObject({ activeSourceId: backup }))
    expect(queryClient.getQueryState(queryKeys.typedDevice(lamp))?.status).toBe('success')
  })

  it('shows a new name while the device keeps pushing', async () => {
    const { result } = renderHook(() => useDevices(), { wrapper })
    await waitFor(() => expect(result.current.data?.[0]?.friendlyName).toBe('Lamp'))
    renderHook(() => useDataHub())
    const list = held(() => [listItem(lamp, { friendlyName: 'Renamed' })])
    server.use(http.get('/api/devices', list.resolve))
    const reread = queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, exact: true })

    push('deviceStateChanged', statePush(lamp, '2026-08-17T11:00:00Z'))
    push('deviceStateChanged', statePush(lamp, '2026-08-17T11:00:01Z'))
    list.release()
    await reread

    await waitFor(() => expect(result.current.data?.[0]?.friendlyName).toBe('Renamed'))
    expect(result.current.data?.[0]?.canonicalState).toEqual(on)
  })

  it('shows a device opened from the list at once, then its details, and a later list read keeps them', async () => {
    await queryClient.query(deviceListQueryOptions)

    const { result } = renderHook(() => useQuery(deviceQueryOptions(lamp)), { wrapper })

    expect(result.current.data?.friendlyName).toBe('Lamp')
    expect(result.current.data?.details).toBeUndefined()
    await waitFor(() => expect(result.current.data?.details?.state).toEqual({ raw: 'off' }))

    backend.list = [listItem(lamp, { friendlyName: 'Listed again' })]
    await queryClient.query({ ...deviceListQueryOptions, staleTime: 0 })

    await waitFor(() => expect(result.current.data?.friendlyName).toBe('Listed again'))
    expect(result.current.data?.details?.state).toEqual({ raw: 'off' })
  })

  it('reads nothing for somebody who needs only what the list sends', async () => {
    await queryClient.query(deviceListQueryOptions)
    server.use(http.get('/api/devices/bulk', () => HttpResponse.error()))

    const observer = new QueryObserver(queryClient, deviceCoreQueryOptions(lamp))
    const stop = observer.subscribe(() => {})

    expect(observer.getCurrentResult()).toMatchObject({ isFetching: false, data: { friendlyName: 'Lamp' } })
    stop()
  })

  it('leaves an entry marked stale after a list read, so that the next screen reads it', async () => {
    await queryClient.query(deviceListQueryOptions)
    await queryClient.query(deviceQueryOptions(lamp))
    await queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(lamp), exact: true })

    await queryClient.query({ ...deviceListQueryOptions, staleTime: 0 })

    expect(queryClient.getQueryState(queryKeys.typedDevice(lamp))?.isInvalidated).toBe(true)
  })

  it('keeps the same array while no listed device changes', async () => {
    const { result } = renderHook(() => useDevices(), { wrapper })
    await waitFor(() => expect(result.current.data).toHaveLength(1))
    const first = result.current.data

    await act(() => queryClient.query({ ...deviceListQueryOptions, staleTime: 0 }))

    expect(result.current.data).toBe(first)
  })

  it('drops a device the list no longer names, unless somebody watches it', async () => {
    const other = '00000000-0000-4000-8000-000000000003'
    backend.list = [listItem(lamp), listItem(other)]
    await queryClient.query(deviceListQueryOptions)
    const stop = new QueryObserver(queryClient, deviceCoreQueryOptions(other)).subscribe(() => {})
    backend.list = []

    await queryClient.query({ ...deviceListQueryOptions, staleTime: 0 })

    expect(listedDevices(queryClient)).toEqual([])
    expect(cachedDevice(queryClient, lamp)).toBeUndefined()
    expect(cachedDevice(queryClient, other)).toBeDefined()
    stop()
  })

  it('shows a removed device as missing in a widget and gone from the list', async () => {
    await queryClient.query(deviceListQueryOptions)
    const watched = watchRef({ kind: 'device', id: lamp })
    await readyValue(watched)
    await settleQueries(queryClient)
    backend.list = []
    backend.details.clear()

    await queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(lamp), exact: true })
    await queryClient.query({ ...deviceListQueryOptions, staleTime: 0 })

    await waitFor(() => expect(watched.last().status).toBe('missing'))
    expect(listedDevices(queryClient)).toEqual([])
  })

  it('asks for no list on a screen with one sensor widget, and takes its silence from the device', async () => {
    backend.details.set(lamp, detail(lamp, { deviceType: 'Sensor', silent: true }))

    const device = await readyValue(watchRef({ kind: 'device', id: lamp }))
    await settleQueries(queryClient)

    expect(device.silent).toBe(true)
    expect(backend.listRequests).toBe(0)
  })

  it('records a press once, and never replaces a later one by an older one', async () => {
    backend.list = [listItem(button, { deviceType: 'SceneController' }), listItem(lamp)]
    await queryClient.query(deviceListQueryOptions)
    renderHook(() => useDataHub())
    const press = (deviceId: string, occurredAtUtc: string, buttonIndex: number) =>
      push('deviceEventOccurred', { deviceId, occurredAtUtc, eventType: 'pressed', payload: { buttonIndex } })

    press(button, '2026-08-17T11:00:00Z', 2)
    press(button, '2026-08-17T10:00:00Z', 1)
    press(lamp, '2026-08-17T11:00:00Z', 1)

    expect(cachedDevice(queryClient, button)?.lastEvent).toEqual({ occurredAtUtc: '2026-08-17T11:00:00Z', buttonIndex: 2 })
    expect(cachedDevice(queryClient, lamp)?.lastEvent).toBeUndefined()
  })

  it('reads details older than half a minute again on opening, although pushes came in between', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-08-17T10:00:00Z'))
    await queryClient.query(deviceQueryOptions(lamp))
    vi.setSystemTime(new Date('2026-08-17T10:00:40Z'))
    patchDevice(queryClient, lamp, (device) => ({ ...device, canonicalState: on }))
    backend.details.set(lamp, detail(lamp, { friendlyName: 'Read again' }))

    const { result } = renderHook(() => useQuery(deviceQueryOptions(lamp)), { wrapper })

    await waitFor(() => expect(result.current.data?.friendlyName).toBe('Read again'))
    vi.useRealTimers()
  })

  it('shows a device again once a push follows a failed read of it', async () => {
    await queryClient.query(deviceQueryOptions(lamp))
    server.use(http.get('/api/devices/bulk', () => new HttpResponse(null, { status: 500 })))
    await queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(lamp), exact: true, refetchType: 'none' })
    await expect(queryClient.query(deviceQueryOptions(lamp))).rejects.toThrow()

    patchDevice(queryClient, lamp, (device) => ({ ...device, canonicalState: on }))

    expect(queryClient.getQueryState(queryKeys.typedDevice(lamp))).toMatchObject({
      status: 'success',
      error: null,
      isInvalidated: true,
    })
  })

  it('keeps the failure of a device that has no details, whatever is pushed', async () => {
    await queryClient.query(deviceListQueryOptions)
    server.use(http.get('/api/devices/bulk', () => new HttpResponse(null, { status: 500 })))
    await expect(queryClient.query(deviceQueryOptions(lamp))).rejects.toThrow()

    patchDevice(queryClient, lamp, (device) => ({ ...device, canonicalState: on }))

    expect(queryClient.getQueryState(queryKeys.typedDevice(lamp))?.status).toBe('error')
  })

  it('keeps a push over an older single read that was under way when the list created the entry', async () => {
    const single = held(() => [detail(lamp)])
    server.use(http.get('/api/devices/bulk', single.resolve))
    renderHook(() => useDataHub())
    const read = queryClient.query(deviceQueryOptions(lamp))
    await queryClient.query(deviceListQueryOptions)

    push('deviceStateChanged', statePush(lamp, '2026-08-17T11:00:00Z'))
    single.release()
    await read
    await settleQueries(queryClient)

    expect(cachedDevice(queryClient, lamp)).toMatchObject({ canonicalState: on, details: { state: { raw: 'on' } } })
  })

  it('applies a patch again after a read under way of the device', async () => {
    const single = held(() => [detail(lamp)])
    server.use(http.get('/api/devices/bulk', single.resolve))
    const read = queryClient.query(deviceQueryOptions(lamp))

    patchDevice(queryClient, lamp, (device) => ({ ...device, excludeFromAverageTemperature: true }))
    single.release()
    await read
    await settleQueries(queryClient)

    expect(cachedDevice(queryClient, lamp)?.excludeFromAverageTemperature).toBe(true)
  })
})
