import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient, tearDownSessionState } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { observerCount, readyValue, signInWith, stopWatching, valueOf, watchRef } from '../../../test/widgetWatch'
import { resetAuthStore, useAuthStore } from '../../auth/authStore'
import { noteRealtimeLost, resetRealtimeConnection } from '../../devices/realtimeConnectionStore'

function guid(index: number): string {
  return `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`
}

const room = (id: string, name: string) => ({ id, name, sortOrder: 0, icon: null, deviceCount: 0, utilityMeterCount: 0 })

const scene = (id: string, name: string) => ({
  id,
  name,
  description: null,
  lastActivatedAtUtc: null,
  icon: 'sun',
  color: '#123456',
  isEnabled: true,
  isFavorite: false,
  actionCount: 1,
  deviceIds: [guid(1)],
  createdAtUtc: '2026-05-21T10:00:00Z',
  updatedAtUtc: '2026-05-21T10:00:00Z',
})

const home = (overrides: Record<string, unknown> = {}) => ({
  id: guid(500),
  name: 'Home',
  latitude: null,
  longitude: null,
  radiusMeters: 100,
  timeZoneId: 'Europe/Warsaw',
  createdAtUtc: '2026-05-21T10:00:00Z',
  currency: 'PLN',
  ...overrides,
})

const backend = {
  rooms: [] as ReturnType<typeof room>[],
  scenes: [] as ReturnType<typeof scene>[],
  home: home(),
  failing: false,
  requests: { rooms: 0, scenes: 0, home: 0 },
}

function answer<T>(name: keyof typeof backend.requests, body: () => T) {
  backend.requests[name] += 1
  return backend.failing ? new HttpResponse(null, { status: 500 }) : HttpResponse.json(body() as object)
}

beforeEach(() => {
  backend.rooms = [room(guid(1), 'Hall'), room(guid(2), 'Attic')]
  backend.scenes = [scene(guid(10), 'Evening'), scene(guid(11), 'Night')]
  backend.home = home()
  backend.failing = false
  backend.requests = { rooms: 0, scenes: 0, home: 0 }
  signInWith('scenes.control')
  server.use(
    http.get('/api/rooms', () => answer('rooms', () => backend.rooms)),
    http.get('/api/scenes', () => answer('scenes', () => backend.scenes)),
    http.get('/api/home', () => answer('home', () => backend.home)),
  )
})

afterEach(() => {
  stopWatching()
  resetAuthStore()
  resetRealtimeConnection()
})

const reread = (queryKey: readonly unknown[]) => queryClient.invalidateQueries({ queryKey, exact: true })

const cases = [
  { name: 'rooms', queryKey: queryKeys.rooms, watch: () => watchRef({ kind: 'rooms' }) },
  { name: 'scenes', queryKey: queryKeys.scenes, watch: () => watchRef({ kind: 'scenes' }) },
  { name: 'home', queryKey: queryKeys.home, watch: () => watchRef({ kind: 'home' }) },
] as const

describe.each(cases)('watching $name', ({ name, queryKey, watch }) => {
  it('shares one request between watchers and answers a later one at once', async () => {
    const one = watch()
    const other = watch()
    await readyValue(one)

    const late = watch()

    expect(late.last()).toBe(one.last())
    expect(other.last()).toBe(one.last())
    expect(backend.requests[name]).toBe(1)
    expect(observerCount(queryKey)).toBe(1)
  })

  it('is failed without data and ready after a good read', async () => {
    backend.failing = true
    const watched = watch()
    await vi.waitFor(() => expect(watched.last().status).toBe('failed'))

    backend.failing = false
    await reread(queryKey)

    await readyValue(watched)
  })

  it('keeps old data over an error and is never stale', async () => {
    const watched = watch()
    await readyValue(watched)
    const snapshot = watched.last()
    const heard = watched.seen.length

    backend.failing = true
    await reread(queryKey)
    await settleQueries(queryClient)
    noteRealtimeLost()

    expect(backend.requests[name]).toBe(2)
    expect(watched.seen).toHaveLength(heard)
    expect(watched.last()).toBe(snapshot)
    expect(snapshot).toMatchObject({ status: 'ready', stale: false })
  })

  it('reads again after its query is removed from the cache', async () => {
    const watched = watch()
    await readyValue(watched)

    queryClient.removeQueries({ queryKey, exact: true })

    await vi.waitFor(() => expect(backend.requests[name]).toBe(2))
    await readyValue(watched)
    expect(observerCount(queryKey)).toBe(1)
  })

  it('lets go at the end and asks nothing after a sign-out', async () => {
    const left = watch()
    await readyValue(left)
    left.stop()
    expect(observerCount(queryKey)).toBe(0)

    const watched = watch()
    tearDownSessionState()
    await settleQueries(queryClient)

    expect(backend.requests[name]).toBe(1)
    expect(queryClient.getQueryCache().getAll()).toEqual([])
    expect(watched.last().status).toBe('ready')
  })
})

describe('views of the lists', () => {
  it('names the rooms and keeps unchanged ones', async () => {
    const watched = watchRef({ kind: 'rooms' })
    const before = await readyValue(watched)
    expect(before).toEqual([
      { id: guid(1), name: 'Hall' },
      { id: guid(2), name: 'Attic' },
    ])
    const heard = watched.seen.length

    backend.rooms = [room(guid(1), 'Hall'), { ...room(guid(2), 'Attic'), deviceCount: 4 }]
    await reread(queryKeys.rooms)
    await settleQueries(queryClient)
    expect(watched.seen).toHaveLength(heard)

    backend.rooms = [room(guid(2), 'Loft')]
    await reread(queryKeys.rooms)
    await vi.waitFor(() => expect(valueOf(watched.last())).toEqual([{ id: guid(2), name: 'Loft' }]))

    backend.rooms = [room(guid(3), 'Study'), room(guid(2), 'Loft')]
    const loft = valueOf(watched.last())[0]
    await reread(queryKeys.rooms)
    await vi.waitFor(() => expect(valueOf(watched.last())).toHaveLength(2))
    expect(valueOf(watched.last())[1]).toBe(loft)
  })

  it('gives the scenes with their devices and keeps unchanged ones', async () => {
    const watched = watchRef({ kind: 'scenes' })
    const before = await readyValue(watched)
    expect(before[0]).toEqual({
      id: guid(10),
      name: 'Evening',
      icon: 'sun',
      color: '#123456',
      isEnabled: true,
      deviceIds: [guid(1)],
    })

    backend.scenes = [scene(guid(10), 'Evening'), { ...scene(guid(11), 'Night'), isEnabled: false }]
    await reread(queryKeys.scenes)

    await vi.waitFor(() => expect(valueOf(watched.last())[1].isEnabled).toBe(false))
    expect(valueOf(watched.last())[0]).toBe(before[0])
  })

  it('gives the time zone and currency of the home and ignores the rest', async () => {
    const watched = watchRef({ kind: 'home' })
    expect(await readyValue(watched)).toEqual({ timeZone: 'Europe/Warsaw', currency: 'PLN' })
    const heard = watched.seen.length

    backend.home = home({ name: 'Cottage' })
    await reread(queryKeys.home)
    await settleQueries(queryClient)
    expect(watched.seen).toHaveLength(heard)

    backend.home = home({ timeZoneId: 'Nowhere/City', currency: '  ' })
    await reread(queryKeys.home)
    await vi.waitFor(() => expect(valueOf(watched.last())).toEqual({ timeZone: null, currency: null }))
  })

  it('does not retry the read of the home', async () => {
    const defaults = queryClient.getDefaultOptions()
    queryClient.setDefaultOptions({ ...defaults, queries: { ...defaults.queries, retry: 1, retryDelay: 0 } })
    try {
      backend.failing = true
      const rooms = watchRef({ kind: 'rooms' })
      const watched = watchRef({ kind: 'home' })

      await vi.waitFor(() => expect(watched.last().status).toBe('failed'))
      await vi.waitFor(() => expect(rooms.last().status).toBe('failed'))

      expect(backend.requests).toMatchObject({ home: 1, rooms: 2 })
    } finally {
      queryClient.setDefaultOptions(defaults)
    }
  })
})

describe('permission to see scenes', () => {
  it.each([
    { permissions: [], status: 'missing', requests: 0 },
    { permissions: ['devices.control', 'helpers.manage'], status: 'missing', requests: 0 },
    { permissions: ['scenes.control'], status: 'ready', requests: 1 },
    { permissions: ['scenes.manage'], status: 'ready', requests: 1 },
  ])('with $permissions is $status', async ({ permissions, status, requests }) => {
    signInWith(...permissions)

    const watched = watchRef({ kind: 'scenes' })

    await vi.waitFor(() => expect(watched.last().status).toBe(status))
    await settleQueries(queryClient)
    expect(backend.requests.scenes).toBe(requests)
  })

  it('follows a change of the permissions while watched', async () => {
    signInWith()
    const watched = watchRef({ kind: 'scenes' })

    signInWith('scenes.manage')
    await readyValue(watched)

    signInWith('scenes.manage', 'rooms.manage')
    await settleQueries(queryClient)
    expect(backend.requests.scenes).toBe(1)

    signInWith('rooms.manage')
    expect(watched.last()).toEqual({ status: 'missing' })
    expect(observerCount(queryKeys.scenes)).toBe(0)

    expect(watched.seen.map((snapshot) => snapshot.status)).toEqual(['missing', 'loading', 'ready', 'missing'])
  })

  it('lets go of a watcher without a request when the session ends', async () => {
    signInWith()
    const before = watchRef({ kind: 'scenes' })

    useAuthStore.getState().clearSession()
    signInWith('scenes.control')
    await settleQueries(queryClient)

    expect(backend.requests.scenes).toBe(0)
    expect(before.seen).toEqual([{ status: 'missing' }])
    await readyValue(watchRef({ kind: 'scenes' }))
  })
})
