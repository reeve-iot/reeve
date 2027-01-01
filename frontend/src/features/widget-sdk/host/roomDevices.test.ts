import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient, tearDownSessionState } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { observerCount, readyValue, stopWatching, valueOf, watchRef } from '../../../test/widgetWatch'
import { noteRealtimeLost, resetRealtimeConnection } from '../../devices/realtimeConnectionStore'
import { BASIC_AVAILABILITY_REFETCH_MS } from '../../devices/typedDevicesQuery'

function guid(index: number): string {
  return `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`
}

const hall = guid(900)
const attic = guid(901)
const motion = { key: 'sensor.motionDetected', kind: 'Toggle', label: 'Motion', controllable: false }

function listed(id: string, overrides: Record<string, unknown> = {}) {
  return {
    id,
    sourceId: 'source',
    deviceType: 'Light',
    friendlyName: `Device ${id.slice(-3)}`,
    roomId: hall,
    roomName: 'Hall',
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: null,
    canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: false } },
    isControllable: true,
    capabilities: [],
    unmappedProperties: [],
    ...overrides,
  }
}

function sensor(id: string, overrides: Record<string, unknown> = {}) {
  return listed(id, { deviceType: 'Sensor', canonicalState: null, ...overrides })
}

const backend = {
  listing: [] as ReturnType<typeof listed>[],
  listFailing: false,
  listRequests: 0,
  detailRequests: 0,
}

beforeEach(() => {
  backend.listing = []
  backend.listFailing = false
  backend.listRequests = 0
  backend.detailRequests = 0
  server.use(
    http.get('/api/devices/bulk', () => {
      backend.detailRequests += 1
      return HttpResponse.json([])
    }),
    http.get('/api/devices', () => {
      backend.listRequests += 1
      if (backend.listFailing) return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(backend.listing)
    }),
  )
})

afterEach(() => {
  stopWatching()
  resetRealtimeConnection()
  vi.useRealTimers()
})

const first = guid(1)
const second = guid(2)
const third = guid(3)
const elsewhere = guid(4)

const watchHall = () => watchRef({ kind: 'roomDevices', roomId: hall })

type Listed = ReturnType<typeof listed>

function pushList(change: (current: Listed[]) => Listed[]) {
  queryClient.setQueryData(queryKeys.typedDevices, (current: Listed[]) => change(current))
}

function switchedOn(id: string) {
  return (current: Listed[]) => current.map((entry) => (entry.id === id ? { ...entry, canonicalState: on } : entry))
}

function rereadList() {
  return queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, exact: true })
}

const on = { 'light.isOn': { kind: 'Toggle', toggle: true } }

describe('watching the devices of a room', () => {
  it('answers with the views of the devices of that room only', async () => {
    backend.listing = [listed(first, { canonicalState: on }), listed(elsewhere, { roomId: attic })]

    const watched = watchHall()

    expect(watched.seen).toEqual([{ status: 'loading' }])
    const devices = await readyValue(watched)
    expect(devices).toHaveLength(1)
    expect(devices[0]).toMatchObject({
      id: first,
      name: 'Device 001',
      roomId: hall,
      type: 'Light',
      canControl: true,
      silent: false,
      values: { 'light.isOn': true },
      model: { id: first, friendlyName: 'Device 001' },
    })
    expect(backend.listRequests).toBe(1)
    expect(backend.detailRequests).toBe(0)
  })

  it('takes silence from the list entry', async () => {
    backend.listing = [
      sensor(first, { silent: true, availabilityDescriptor: { deviceType: 'Sensor', capabilities: [] } }),
      listed(second, { deviceType: 'GasDetector', silent: true }),
      listed(third, { silent: true }),
    ]

    const devices = await readyValue(watchHall())

    expect(devices.map((device) => device.silent)).toEqual([true, true, false])
  })

  it('is ready and empty for a room without devices', async () => {
    backend.listing = [listed(first, { roomId: attic })]

    expect(await readyValue(watchHall())).toEqual([])
  })

  it('shares one list read between rooms', async () => {
    backend.listing = [listed(first), listed(second, { roomId: attic })]

    const inHall = watchHall()
    const inAttic = watchRef({ kind: 'roomDevices', roomId: attic })

    expect((await readyValue(inHall)).map((device) => device.id)).toEqual([first])
    expect((await readyValue(inAttic)).map((device) => device.id)).toEqual([second])
    expect(backend.listRequests).toBe(1)
  })

  it('shows what an offline sensor can do without reading it one by one', async () => {
    const descriptor = { deviceType: 'Sensor', capabilities: [motion] }
    backend.listing = [sensor(first, { availability: 'Offline', availabilityDescriptor: descriptor })]

    const [device] = await readyValue(watchHall())
    await settleQueries(queryClient)

    expect(device.availability).toBe('Offline')
    expect(device.descriptor?.capabilities.map((capability) => capability.key)).toEqual(['sensor.motionDetected'])
    expect(device.values).toEqual({})
    expect(backend.detailRequests).toBe(0)
  })

  it('keeps the snapshot when only another room changes', async () => {
    backend.listing = [listed(first), listed(elsewhere, { roomId: attic })]
    const watched = watchHall()
    const attics = watchRef({ kind: 'roomDevices', roomId: attic })
    await readyValue(watched)
    await readyValue(attics)
    const heard = watched.seen.length
    const snapshot = watched.last()

    pushList(switchedOn(elsewhere))
    await vi.waitFor(() => expect(valueOf(attics.last())[0].values['light.isOn']).toBe(true))
    await rereadList()
    await settleQueries(queryClient)

    expect(watched.seen).toHaveLength(heard)
    expect(watchHall().last()).toBe(snapshot)
  })

  it('keeps the objects of the devices that did not change', async () => {
    backend.listing = [listed(first), listed(second), listed(third)]
    const watched = watchHall()
    const before = await readyValue(watched)

    pushList(switchedOn(second))
    await vi.waitFor(() => expect(valueOf(watched.last())[1].values['light.isOn']).toBe(true))
    const pushed = valueOf(watched.last())
    expect(pushed[0]).toBe(before[0])
    expect(pushed[2]).toBe(before[2])
    expect(pushed[1]).not.toBe(before[1])

    pushList((current) => current.filter((entry) => entry.id !== second))
    await vi.waitFor(() => expect(valueOf(watched.last())).toHaveLength(2))
    expect(valueOf(watched.last())[1]).toBe(before[2])
  })

  it('is failed without a list and over an old one, and ready again after a good read', async () => {
    backend.listFailing = true
    const watched = watchHall()
    await vi.waitFor(() => expect(watched.last().status).toBe('failed'))

    backend.listFailing = false
    backend.listing = [listed(first)]
    await rereadList()
    await readyValue(watched)

    backend.listFailing = true
    await rereadList()
    await vi.waitFor(() => expect(watched.last().status).toBe('failed'))

    backend.listFailing = false
    await rereadList()
    await readyValue(watched)
  })

  it('is stale while the connection is lost', async () => {
    backend.listing = [listed(first)]
    const watched = watchHall()
    await readyValue(watched)

    noteRealtimeLost()

    expect(watched.last()).toMatchObject({ status: 'ready', stale: true })
  })

  it('reads the list again when it is removed from the cache', async () => {
    backend.listing = [listed(first)]
    const watched = watchHall()
    await readyValue(watched)

    queryClient.removeQueries({ queryKey: queryKeys.typedDevices, exact: true })
    await vi.waitFor(() => expect(backend.listRequests).toBe(2))
    await readyValue(watched)
    expect(observerCount(queryKeys.typedDevices)).toBe(1)
  })

  it('lets go of the list when the last listener leaves', async () => {
    backend.listing = [listed(first)]
    const watched = watchHall()
    await readyValue(watched)

    watched.stop()

    expect(observerCount(queryKeys.typedDevices)).toBe(0)
  })

  it('asks nothing after a sign-out', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    backend.listing = [sensor(first)]
    const watched = watchHall()
    await readyValue(watched)
    await settleQueries(queryClient)

    tearDownSessionState()
    await vi.advanceTimersByTimeAsync(3 * BASIC_AVAILABILITY_REFETCH_MS)

    expect(backend.listRequests).toBe(1)
    expect(queryClient.getQueryCache().getAll()).toEqual([])
    expect(watched.last().status).toBe('ready')
  })
})
