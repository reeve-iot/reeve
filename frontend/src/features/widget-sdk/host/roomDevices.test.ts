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

function detail(id: string, keys: string[]) {
  return {
    ...sensor(id),
    state: null,
    recentCommands: [],
    capabilities: keys.map((capabilityKey) => ({
      capabilityKey,
      displayName: capabilityKey,
      friendlyName: null,
      isControllable: false,
      unit: null,
      allowedValues: null,
    })),
  }
}

const backend = {
  listing: [] as ReturnType<typeof listed>[],
  listFailing: false,
  listRequests: 0,
  bulkRequests: [] as string[][],
  bulkFailing: false,
  declared: ['sensor.motionDetected'],
}

beforeEach(() => {
  backend.listing = []
  backend.listFailing = false
  backend.listRequests = 0
  backend.bulkRequests = []
  backend.bulkFailing = false
  backend.declared = ['sensor.motionDetected']
  server.use(
    http.get('/api/devices/bulk', ({ request }) => {
      const ids = new URL(request.url).searchParams.getAll('ids')
      backend.bulkRequests.push(ids)
      if (backend.bulkFailing) return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(ids.map((id) => detail(id, backend.declared)))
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
      declaredKeys: null,
      values: { 'light.isOn': true },
      model: { id: first, friendlyName: 'Device 001' },
    })
    expect(backend.listRequests).toBe(1)
    expect(backend.bulkRequests).toEqual([])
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

  it('reads the undescribed sensors of the room in one request', async () => {
    backend.listing = [
      sensor(first),
      sensor(second),
      sensor(third, { availabilityDescriptor: { deviceType: 'Sensor', capabilities: [] } }),
      sensor(elsewhere, { roomId: attic }),
    ]

    const watched = watchHall()

    await vi.waitFor(() =>
      expect(valueOf(watched.last()).map((device) => device.declaredKeys)).toEqual([
        ['sensor.motionDetected'],
        ['sensor.motionDetected'],
        null,
      ]),
    )
    expect(backend.bulkRequests).toEqual([[first, second]])
    const unknown = watched.seen.find((snapshot) => snapshot.status === 'ready')
    expect(valueOf(unknown!)[0].declaredKeys).toBeNull()
  })

  it('starts and stops the read of a sensor as the list changes', async () => {
    backend.listing = [sensor(first)]
    const watched = watchHall()
    await vi.waitFor(() => expect(valueOf(watched.last())[0].declaredKeys).not.toBeNull())
    expect(observerCount(queryKeys.typedDevice(first))).toBe(1)

    pushList(() => [sensor(first, { roomId: attic }), sensor(second)])
    await vi.waitFor(() =>
      expect(valueOf(watched.last())).toMatchObject([{ id: second, declaredKeys: ['sensor.motionDetected'] }]),
    )
    expect(observerCount(queryKeys.typedDevice(first))).toBe(0)
    expect(observerCount(queryKeys.typedDevice(second))).toBe(1)

    pushList(() => [sensor(second, { availabilityDescriptor: { deviceType: 'Sensor', capabilities: [] } })])
    await vi.waitFor(() => expect(observerCount(queryKeys.typedDevice(second))).toBe(0))
    expect(valueOf(watched.last())[0].declaredKeys).toBeNull()
    expect(backend.bulkRequests).toEqual([[first], [second]])
  })

  it('reads the sensors again five minutes after a failure and not after a success', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    backend.listing = [sensor(first), sensor(second)]
    backend.bulkFailing = true
    const watched = watchHall()
    await vi.waitFor(() => expect(backend.bulkRequests).toHaveLength(1))
    await settleQueries(queryClient)
    expect(valueOf(watched.last()).map((device) => device.declaredKeys)).toEqual([null, null])

    await vi.advanceTimersByTimeAsync(BASIC_AVAILABILITY_REFETCH_MS - 10_000)
    expect(backend.bulkRequests).toHaveLength(1)
    backend.bulkFailing = false
    await vi.advanceTimersByTimeAsync(10_000)

    await vi.waitFor(() => expect(valueOf(watched.last())[1].declaredKeys).toEqual(['sensor.motionDetected']))
    expect(backend.bulkRequests).toEqual([
      [first, second],
      [first, second],
    ])
    await vi.advanceTimersByTimeAsync(2 * BASIC_AVAILABILITY_REFETCH_MS)
    expect(backend.bulkRequests).toHaveLength(2)
  })

  it('follows a push to the details of a sensor', async () => {
    backend.listing = [sensor(first)]
    const watched = watchHall()
    await vi.waitFor(() => expect(valueOf(watched.last())[0].declaredKeys).not.toBeNull())

    queryClient.setQueryData(queryKeys.typedDevice(first), detail(first, ['sensor.leakDetected']))

    await vi.waitFor(() => expect(valueOf(watched.last())[0].declaredKeys).toEqual(['sensor.leakDetected']))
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

  it('reads the list and the details again when they are removed from the cache', async () => {
    backend.listing = [sensor(first)]
    const watched = watchHall()
    await vi.waitFor(() => expect(valueOf(watched.last())[0].declaredKeys).not.toBeNull())

    backend.declared = ['sensor.leakDetected']
    queryClient.removeQueries({ queryKey: queryKeys.typedDevice(first), exact: true })
    await vi.waitFor(() => expect(valueOf(watched.last())[0].declaredKeys).toEqual(['sensor.leakDetected']))

    queryClient.removeQueries({ queryKey: queryKeys.typedDevices, exact: true })
    await vi.waitFor(() => expect(backend.listRequests).toBe(2))
    await readyValue(watched)
    expect(observerCount(queryKeys.typedDevices)).toBe(1)
    expect(observerCount(queryKeys.typedDevice(first))).toBe(1)
  })

  it('lets go of the list and the details when the last listener leaves', async () => {
    backend.listing = [sensor(first)]
    const watched = watchHall()
    await vi.waitFor(() => expect(valueOf(watched.last())[0].declaredKeys).not.toBeNull())

    watched.stop()

    expect(observerCount(queryKeys.typedDevices)).toBe(0)
    expect(observerCount(queryKeys.typedDevice(first))).toBe(0)
  })

  it('asks nothing after a sign-out', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    backend.listing = [sensor(first)]
    backend.bulkFailing = true
    const watched = watchHall()
    await vi.waitFor(() => expect(backend.bulkRequests).toHaveLength(1))
    await settleQueries(queryClient)

    tearDownSessionState()
    await vi.advanceTimersByTimeAsync(3 * BASIC_AVAILABILITY_REFETCH_MS)

    expect(backend.listRequests).toBe(1)
    expect(backend.bulkRequests).toHaveLength(1)
    expect(queryClient.getQueryCache().getAll()).toEqual([])
    expect(watched.last().status).toBe('ready')
  })
})
