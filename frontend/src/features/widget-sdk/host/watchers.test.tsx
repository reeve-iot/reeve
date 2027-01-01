import { StrictMode, useEffect, useState } from 'react'
import { renderHook, screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient, tearDownSessionState } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { flushPending, settleQueries } from '../../../test/settle'
import { signInWith } from '../../../test/widgetWatch'
import { useDeviceRealtimeSync } from '../../devices/useDeviceRealtimeSync'
import { noteRealtimeConnected, noteRealtimeLost, noteRealtimeUpToDate, resetRealtimeConnection } from '../../devices/realtimeConnectionStore'
import { BASIC_AVAILABILITY_REFETCH_MS } from '../../devices/typedDevicesQuery'
import type { HostDeviceView } from '../contract/refs'
import type { Snapshot, Stop } from '../contract/sdk'
import { widgetHostFor } from './widgetHost'

function deviceId(index: number): string {
  return `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`
}

function detail(id: string, overrides: Record<string, unknown> = {}) {
  return {
    id,
    sourceId: 'source',
    deviceType: 'Light',
    friendlyName: `Device ${id.slice(-3)}`,
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: null,
    canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: false } },
    isControllable: true,
    state: null,
    capabilities: [],
    recentCommands: [],
    unmappedProperties: [],
    ...overrides,
  }
}

function listed(id: string, silent: boolean, deviceType = 'Sensor') {
  return {
    id,
    sourceId: 'source',
    deviceType,
    friendlyName: 'Listed',
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    isControllable: false,
    capabilities: [],
    unmappedProperties: [],
    silent,
  }
}

const backend = {
  overrides: {} as Record<string, unknown>,
  deleted: new Set<string>(),
  failing: false,
  listing: [] as ReturnType<typeof listed>[],
  listFailing: false,
  bulkRequests: [] as string[][],
  listRequests: 0,
}

const stops: Stop[] = []

function watch(id: string) {
  const seen: Snapshot<HostDeviceView>[] = []
  const stop = widgetHostFor(queryClient).watch({ kind: 'device', id }, (snapshot) => seen.push(snapshot))
  stops.push(stop)
  return { seen, stop, last: () => seen[seen.length - 1] }
}

function value(snapshot: Snapshot<HostDeviceView>): HostDeviceView {
  if (snapshot.status !== 'ready') throw new Error(`Snapshot is ${snapshot.status}`)
  return snapshot.value
}

function stale(snapshot: Snapshot<HostDeviceView>): boolean {
  if (snapshot.status !== 'ready') throw new Error(`Snapshot is ${snapshot.status}`)
  return snapshot.stale
}

async function ready(watched: ReturnType<typeof watch>) {
  await vi.waitFor(() => expect(watched.last().status).toBe('ready'))
  return watched.last()
}

function observers(id: string): number {
  return queryClient.getQueryCache().find({ queryKey: queryKeys.typedDevice(id), exact: true })?.getObserversCount() ?? 0
}

function listObservers(): number {
  return queryClient.getQueryCache().find({ queryKey: queryKeys.typedDevices, exact: true })?.getObserversCount() ?? 0
}

function reread(id: string) {
  return queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(id), exact: true })
}

function push(id: string, on: boolean) {
  queryClient.setQueryData(queryKeys.typedDevice(id), (current: ReturnType<typeof detail>) => ({
    ...current,
    canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: on } },
  }))
}

beforeEach(() => {
  backend.overrides = {}
  backend.deleted = new Set()
  backend.failing = false
  backend.listing = []
  backend.listFailing = false
  backend.bulkRequests = []
  backend.listRequests = 0
  server.use(
    http.get('/api/devices/bulk', ({ request }) => {
      const ids = new URL(request.url).searchParams.getAll('ids')
      backend.bulkRequests.push(ids)
      if (backend.failing) return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(
        ids.filter((id) => !backend.deleted.has(id)).map((id) => detail(id, backend.overrides)),
      )
    }),
    http.get('/api/devices', () => {
      backend.listRequests += 1
      if (backend.listFailing) return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(backend.listing)
    }),
  )
})

afterEach(() => {
  for (const stop of stops.splice(0)) stop()
  resetRealtimeConnection()
  vi.useRealTimers()
})

const first = deviceId(1)
const second = deviceId(2)

describe('device watchers', () => {
  it('answers loading at once and then the view of the device', async () => {
    backend.overrides = {
      roomId: deviceId(900),
      roomName: 'Hall',
      canonicalState: {
        'light.isOn': { kind: 'Toggle', toggle: true },
        'light.brightness': { kind: 'Number', number: 40 },
        'light.effect': { kind: 'OpenEnum', text: 'blink' },
        'light.color': { kind: 'Color', color: { red: 1, green: 2, blue: 3, model: 0 } },
        'light.modes': { kind: 'TokenSet', tokens: ['a'] },
        'light.transition': null,
      },
    }

    const watched = watch(first)

    expect(watched.seen).toEqual([{ status: 'loading' }])
    const view = value(await ready(watched))
    expect(view).toMatchObject({ id: first, name: 'Device 001', roomId: deviceId(900), roomName: 'Hall', type: 'Light', canControl: true, silent: false, descriptor: null })
    expect(view.values).toMatchObject({ 'light.isOn': true, 'light.brightness': 40, 'light.effect': 'blink', 'light.color': { red: 1, green: 2, blue: 3 } })
    expect(Object.keys(view.values)).not.toContain('light.modes')
    expect(Object.keys(view.values)).not.toContain('light.transition')
    expect(view.model).toMatchObject({ id: first, friendlyName: 'Device 001', silent: false })
    expect(backend.listRequests).toBe(0)
  })

  it('reads twenty watched devices in one request', async () => {
    const ids = Array.from({ length: 20 }, (_, index) => deviceId(index + 1))

    const watched = ids.map(watch)

    await Promise.all(watched.map(ready))
    expect(backend.bulkRequests).toEqual([ids])
  })

  it('gives a later listener the current snapshot at once without another request', async () => {
    const early = watch(first)
    const snapshot = await ready(early)

    const late = watch(first)

    expect(late.seen).toHaveLength(1)
    expect(late.last()).toBe(snapshot)
    expect(observers(first)).toBe(1)
    expect(backend.bulkRequests).toHaveLength(1)
  })

  it('keeps reading until the last listener leaves, however often one stops', async () => {
    const one = watch(first)
    const other = watch(first)
    await ready(one)

    one.stop()
    one.stop()
    push(first, true)
    await vi.waitFor(() => expect(value(other.last()).values['light.isOn']).toBe(true))
    expect(value(one.last()).values['light.isOn']).toBe(false)
    expect(observers(first)).toBe(1)

    other.stop()
    expect(observers(first)).toBe(0)
    const heard = other.seen.length
    noteRealtimeLost()
    expect(other.seen).toHaveLength(heard)
  })

  it('answers from the cache at once when a device is watched again', async () => {
    const before = watch(first)
    await ready(before)
    before.stop()

    const again = watch(first)

    expect(value(again.seen[0]).name).toBe('Device 001')
    expect(backend.bulkRequests).toHaveLength(1)
  })

  it('keeps the same snapshot while nothing changes and replaces it on a push', async () => {
    const watched = watch(first)
    const neighbour = watch(second)
    const snapshot = await ready(watched)
    await ready(neighbour)
    const heard = watched.seen.length

    push(second, true)
    await vi.waitFor(() => expect(value(neighbour.last()).values['light.isOn']).toBe(true))
    await reread(first)
    await settleQueries(queryClient)

    expect(watched.seen).toHaveLength(heard)
    expect(watch(first).last()).toBe(snapshot)

    push(first, true)

    await vi.waitFor(() => expect(value(watched.last()).values['light.isOn']).toBe(true))
    expect(watched.last()).not.toBe(snapshot)
  })

  it('is stale from the lost connection until the reread after it has finished', async () => {
    const watched = watch(first)
    expect(stale(await ready(watched))).toBe(false)

    noteRealtimeLost()
    expect(stale(watched.last())).toBe(true)

    const heard = watched.seen.length
    noteRealtimeConnected()
    expect(watched.seen).toHaveLength(heard)

    noteRealtimeUpToDate()
    expect(stale(watched.last())).toBe(false)
  })

  it('is stale from the first value when the device is read with the connection lost', async () => {
    noteRealtimeLost()

    const watched = watch(first)

    expect(watched.seen).toEqual([{ status: 'loading' }])
    expect(stale(await ready(watched))).toBe(true)
  })

  it('is missing when the server does not know the device', async () => {
    backend.deleted.add(first)

    const watched = watch(first)

    await vi.waitFor(() => expect(watched.last()).toEqual({ status: 'missing' }))
    noteRealtimeLost()
    expect(watched.seen).toEqual([{ status: 'loading' }, { status: 'missing' }])
  })

  it('is failed when the read fails', async () => {
    backend.failing = true

    const watched = watch(first)

    await vi.waitFor(() => expect(watched.last().status).toBe('failed'))
    expect(watched.last()).toMatchObject({ message: expect.stringMatching(/.+/) })
  })

  it('is failed over old data and ready again after a good read', async () => {
    const watched = watch(first)
    await ready(watched)

    backend.failing = true
    await reread(first)
    await vi.waitFor(() => expect(watched.last().status).toBe('failed'))

    backend.failing = false
    await reread(first)
    await ready(watched)
  })

  it('is missing when the device is deleted while watched', async () => {
    const watched = watch(first)
    await ready(watched)

    backend.deleted.add(first)
    queryClient.removeQueries({ queryKey: queryKeys.typedDevice(first), exact: true })

    await vi.waitFor(() => expect(watched.last()).toEqual({ status: 'missing' }))
    expect(watched.seen.map((snapshot) => snapshot.status)).toEqual(['loading', 'ready', 'loading', 'missing'])
    expect(observers(first)).toBe(1)
  })

  it('asks the server nothing after a sign-out and keeps the last snapshot', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    backend.overrides = { deviceType: 'Sensor' }
    backend.listing = [listed(first, false)]
    const watched = watch(first)
    await vi.waitFor(() => expect(value(watched.last()).silent).toBe(false))
    await vi.advanceTimersByTimeAsync(BASIC_AVAILABILITY_REFETCH_MS)
    await vi.waitFor(() => expect(backend.listRequests).toBe(2))
    await settleQueries(queryClient)
    const snapshot = watched.last()

    tearDownSessionState()
    await vi.advanceTimersByTimeAsync(3 * BASIC_AVAILABILITY_REFETCH_MS)

    expect(backend.bulkRequests).toHaveLength(1)
    expect(backend.listRequests).toBe(2)
    expect(queryClient.getQueryCache().getAll()).toEqual([])
    expect(watched.last()).toBe(snapshot)
  })

  it('reads afresh for a watch started after a sign-out, unmoved by the old listener leaving', async () => {
    const before = watch(first)
    await ready(before)
    tearDownSessionState()

    const after = watch(first)
    before.stop()

    await ready(after)
    expect(backend.bulkRequests).toHaveLength(2)
    expect(observers(first)).toBe(1)
  })

  it('survives a subscribe, unsubscribe and subscribe in one breath with one request', async () => {
    function Name() {
      const [name, setName] = useState('…')
      useEffect(
        () =>
          widgetHostFor(queryClient).watch({ kind: 'device', id: first }, (snapshot) => {
            if (snapshot.status === 'ready') setName(snapshot.value.name)
          }),
        [],
      )
      return <p>{name}</p>
    }

    const { unmount } = render(
      <StrictMode>
        <Name />
      </StrictMode>,
    )

    expect(await screen.findByText('Device 001')).toBeInTheDocument()
    expect(backend.bulkRequests).toEqual([[first]])
    expect(observers(first)).toBe(1)
    unmount()
    expect(observers(first)).toBe(0)
  })
})

describe('a listener that changes the watches from its own callback', () => {
  it('can stop itself, stop another watch and start new ones', async () => {
    const neighbour = watch(second)
    const third = deviceId(3)
    const heard: string[] = []
    const started: ReturnType<typeof watch>[] = []
    let heardByNeighbour = 0
    let stop: Stop = () => {}
    stop = widgetHostFor(queryClient).watch({ kind: 'device', id: first }, (snapshot) => {
      heard.push(snapshot.status)
      if (snapshot.status !== 'ready') return
      stop()
      neighbour.stop()
      heardByNeighbour = neighbour.seen.length
      started.push(watch(first), watch(third))
    })

    await vi.waitFor(() => expect(started).toHaveLength(2))
    await ready(started[1])
    push(first, true)
    await vi.waitFor(() => expect(value(started[0].last()).values['light.isOn']).toBe(true))
    noteRealtimeLost()

    expect(heard).toEqual(['loading', 'ready'])
    expect(neighbour.seen).toHaveLength(heardByNeighbour)
    expect(started.map((watched) => stale(watched.last()))).toEqual([true, true])
    expect([observers(first), observers(second), observers(third)]).toEqual([1, 0, 1])
  })
})

describe('listeners of one watch that change while it is told', () => {
  it('lets one stop itself and another, and gives a new one the snapshot once', async () => {
    const host = widgetHostFor(queryClient)
    const ref = { kind: 'device', id: first } as const
    const own: string[] = []
    const dropped: string[] = []
    const late: string[] = []
    const kept: string[] = []
    let stopOwn: Stop = () => {}
    let stopDropped: Stop = () => {}
    stopOwn = host.watch(ref, (snapshot) => {
      own.push(snapshot.status)
      if (snapshot.status !== 'ready') return
      stopOwn()
      stopDropped()
      stops.push(host.watch(ref, (later) => late.push(later.status)))
    })
    stopDropped = host.watch(ref, (snapshot) => dropped.push(snapshot.status))
    stops.push(host.watch(ref, (snapshot) => kept.push(snapshot.status)))

    await vi.waitFor(() => expect(kept).toContain('ready'))

    expect(own).toEqual(['loading', 'ready'])
    expect(dropped).toEqual(['loading'])
    expect(late).toEqual(['ready'])
    expect(kept).toEqual(['loading', 'ready'])
  })
})

describe('a push while the device is being read', () => {
  function holdReads() {
    const waiting: (() => void)[] = []
    server.use(
      http.get('/api/devices/bulk', async ({ request }) => {
        const ids = new URL(request.url).searchParams.getAll('ids')
        backend.bulkRequests.push(ids)
        await new Promise<void>((resolve) => waiting.push(resolve))
        return HttpResponse.json(ids.map((id) => detail(id, { capturedAtUtc: '2026-05-21T10:00:00Z' })))
      }),
    )
    return {
      release: async (count: number) => {
        await vi.waitFor(() => expect(waiting).toHaveLength(count))
        waiting[count - 1]()
      },
      asked: (count: number) => vi.waitFor(() => expect(waiting).toHaveLength(count)),
    }
  }

  async function connectHub() {
    signInWith()
    renderHook(() => useDeviceRealtimeSync())
    await flushPending()
    const connection = (globalThis as Record<string, unknown>).__lastSignalRConn as { on: ReturnType<typeof vi.fn> }
    return connection.on.mock.calls.find((call) => call[0] === 'deviceStateChanged')![1] as (event: unknown) => void
  }

  const pushed = (id: string) => ({
    deviceId: id,
    state: {},
    canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: true } },
    capturedAtUtc: '2026-05-21T11:00:00Z',
    lastSeenAtUtc: '2026-05-21T11:00:00Z',
    freshness: 'fresh',
  })

  it('is in the value of the first read', async () => {
    const emit = await connectHub()
    const reads = holdReads()
    const watched = watch(first)
    await reads.asked(1)

    emit(pushed(first))
    await reads.release(1)

    await ready(watched)
    await settleQueries(queryClient)
    expect(value(watched.last()).values['light.isOn']).toBe(true)
  })

  it('is kept over the older answer of a later read', async () => {
    const emit = await connectHub()
    const reads = holdReads()
    const watched = watch(first)
    await reads.release(1)
    await ready(watched)
    await settleQueries(queryClient)

    const again = reread(first)
    await reads.asked(2)
    emit(pushed(first))
    await reads.release(2)
    await again
    await settleQueries(queryClient)

    expect(value(watched.last()).values['light.isOn']).toBe(true)
  })
})

describe('silence of a watched device', () => {
  it('reads the list once for several sensors and lets the list decide', async () => {
    backend.overrides = { deviceType: 'Sensor' }
    backend.listing = [listed(first, false), listed(second, true)]

    const reporting = watch(first)
    const quiet = watch(second)
    const unlisted = watch(deviceId(3))

    await vi.waitFor(() => expect(value(reporting.last()).silent).toBe(false))
    expect(value(quiet.last()).silent).toBe(true)
    expect(value(quiet.last()).model.silent).toBe(true)
    expect(value(unlisted.last()).silent).toBe(true)
    expect(backend.listRequests).toBe(1)
  })

  it.each(['SmokeCoDetector', 'GasDetector'])('calls a %s silent only when the list says so', async (deviceType) => {
    backend.overrides = { deviceType }
    backend.listing = [listed(second, true, deviceType)]

    const unlisted = watch(first)
    const quiet = watch(second)

    await vi.waitFor(() => expect(value(quiet.last()).silent).toBe(true))
    expect(value(unlisted.last()).silent).toBe(false)
  })

  it('follows a push to the list', async () => {
    backend.overrides = { deviceType: 'Sensor' }
    backend.listing = [listed(first, false)]
    const watched = watch(first)
    await vi.waitFor(() => expect(value(watched.last()).silent).toBe(false))

    queryClient.setQueryData(queryKeys.typedDevices, [listed(first, true)])

    await vi.waitFor(() => expect(value(watched.last()).silent).toBe(true))
  })

  it('stays ready when only the list cannot be read', async () => {
    backend.overrides = { deviceType: 'Sensor' }
    backend.listFailing = true

    const watched = watch(first)

    await ready(watched)
    await vi.waitFor(() => expect(backend.listRequests).toBe(1))
    await settleQueries(queryClient)
    expect(value(watched.last()).silent).toBe(true)
  })

  it('reads a list again that was removed from the cache, and lets go of it at the end', async () => {
    backend.overrides = { deviceType: 'Sensor' }
    backend.listing = [listed(first, false)]
    const watched = watch(first)
    await vi.waitFor(() => expect(value(watched.last()).silent).toBe(false))

    queryClient.removeQueries({ queryKey: queryKeys.typedDevices, exact: true })

    await vi.waitFor(() => expect(backend.listRequests).toBe(2))
    await vi.waitFor(() => expect(value(watched.last()).silent).toBe(false))
    expect(listObservers()).toBe(1)
    watched.stop()
    expect(listObservers()).toBe(0)
    expect(observers(first)).toBe(0)
  })
})
