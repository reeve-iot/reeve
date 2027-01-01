import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient, tearDownSessionState } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { observerCount, readyValue, signInWith, stopWatching, valueOf, watchRef } from '../../../test/widgetWatch'
import { resetAuthStore } from '../../auth/authStore'
import { noteRealtimeLost, resetRealtimeConnection } from '../../devices/realtimeConnectionStore'

function guid(index: number): string {
  return `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`
}

const first = guid(1)
const second = guid(2)
const device = guid(700)

function helper(id: string, overrides: Record<string, unknown> = {}) {
  return {
    id,
    type: 'Number',
    name: `helper_${id.slice(-3)}`,
    displayName: 'Helper',
    valueJson: '1',
    configJson: '{"min":0,"max":10}',
    attachedToLogicalDeviceId: null as string | null,
    createdAtUtc: '2026-05-21T10:00:00Z',
    updatedAtUtc: '2026-05-21T10:00:00Z',
    version: 10,
    ...overrides,
  }
}

function detail(id: string, canControl: boolean, name = 'Attached') {
  return {
    id,
    sourceId: 'source',
    deviceType: 'Light',
    friendlyName: name,
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl, resolutionSource: 'RolePermissions', overrideMode: null },
    isControllable: true,
    state: null,
    capabilities: [],
    recentCommands: [],
    unmappedProperties: [],
  }
}

const backend = {
  helpers: [] as ReturnType<typeof helper>[],
  failing: false,
  listRequests: 0,
  canControl: true,
  deviceDeleted: false,
  bulkRequests: [] as string[][],
}

beforeEach(() => {
  backend.helpers = [helper(first), helper(second)]
  backend.failing = false
  backend.listRequests = 0
  backend.canControl = true
  backend.deviceDeleted = false
  backend.bulkRequests = []
  signInWith('helpers.manage')
  server.use(
    http.get('/api/helpers', () => {
      backend.listRequests += 1
      if (backend.failing) return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(backend.helpers)
    }),
    http.get('/api/devices/bulk', ({ request }) => {
      const ids = new URL(request.url).searchParams.getAll('ids')
      backend.bulkRequests.push(ids)
      return HttpResponse.json(backend.deviceDeleted ? [] : ids.map((id) => detail(id, backend.canControl)))
    }),
  )
})

afterEach(() => {
  stopWatching()
  resetAuthStore()
  resetRealtimeConnection()
})

const watch = (id: string) => watchRef({ kind: 'helper', id })

const reread = () => queryClient.invalidateQueries({ queryKey: queryKeys.helpers(null), exact: true })

type Connection = { on: ReturnType<typeof vi.fn> }

function connection() {
  return (globalThis as Record<string, unknown>).__lastSignalRConn as Connection | undefined
}

function push(id: string, valueJson: string, version: number) {
  const handler = connection()!.on.mock.calls.find((call) => call[0] === 'HelperValueChanged')![1] as (
    payload: unknown,
  ) => void
  handler({
    id,
    valueJson,
    lastEvaluationStatus: 'Ok',
    lastEvaluationDetail: null,
    updatedAtUtc: '2026-05-21T11:00:00Z',
    lastEvaluationStatusChangedAtUtc: '2026-05-21T11:00:00Z',
    version,
  })
}

const cachedValue = (id: string) =>
  queryClient.getQueryData<ReturnType<typeof helper>[]>(queryKeys.helpers(null))?.find((entry) => entry.id === id)?.valueJson

describe('watching a helper', () => {
  it('answers with the view of the entry in the list', async () => {
    const watched = watch(first)

    expect(watched.seen).toEqual([{ status: 'loading' }])
    expect(await readyValue(watched)).toEqual({
      id: first,
      name: 'helper_001',
      displayName: 'Helper',
      valueJson: '1',
      canChange: true,
      settings: { min: 0, max: 10 },
    })
  })

  it('reads twenty helpers in one request', async () => {
    backend.helpers = Array.from({ length: 20 }, (_, index) => helper(guid(index + 1)))

    const watched = backend.helpers.map((entry) => watch(entry.id))

    await Promise.all(watched.map(readyValue))
    expect(backend.listRequests).toBe(1)
  })

  it('is missing when the list does not have the helper', async () => {
    const watched = watch(guid(9))

    await vi.waitFor(() => expect(watched.last()).toEqual({ status: 'missing' }))
  })

  it('is missing when the helper leaves the list', async () => {
    const watched = watch(first)
    await readyValue(watched)

    backend.helpers = [helper(second)]
    await reread()

    await vi.waitFor(() => expect(watched.last()).toEqual({ status: 'missing' }))
  })

  it('is failed without a list and over an old one, and ready again after a good read', async () => {
    backend.failing = true
    const watched = watch(first)
    await vi.waitFor(() => expect(watched.last().status).toBe('failed'))

    backend.failing = false
    await reread()
    await readyValue(watched)

    backend.failing = true
    await reread()
    await vi.waitFor(() => expect(watched.last().status).toBe('failed'))

    backend.failing = false
    await reread()
    await readyValue(watched)
  })

  it('keeps the snapshot when another helper changes', async () => {
    const watched = watch(first)
    const other = watch(second)
    await readyValue(watched)
    await readyValue(other)
    const heard = watched.seen.length
    const snapshot = watched.last()

    push(second, '5', 11)
    await vi.waitFor(() => expect(valueOf(other.last()).valueJson).toBe('5'))
    backend.helpers = [helper(first), helper(second, { valueJson: '7', version: 12 })]
    await reread()
    await settleQueries(queryClient)

    expect(watched.seen).toHaveLength(heard)
    expect(watch(first).last()).toBe(snapshot)
  })

  it('follows a push and keeps it over an older read', async () => {
    const watched = watch(first)
    await readyValue(watched)

    push(first, '8', 11)
    await vi.waitFor(() => expect(valueOf(watched.last()).valueJson).toBe('8'))
    await reread()
    await settleQueries(queryClient)

    expect(valueOf(watched.last()).valueJson).toBe('8')
  })

  it('listens for pushes until the last helper is no longer watched', async () => {
    const one = watch(first)
    const other = watch(second)
    await readyValue(one)

    one.stop()
    push(second, '3', 11)
    await vi.waitFor(() => expect(valueOf(other.last()).valueJson).toBe('3'))

    other.stop()
    push(second, '4', 12)
    expect(cachedValue(second)).toBe('3')
  })

  it.each(['helpers.manage', 'dashboards.view'])('listens for pushes with %s', async (permission) => {
    signInWith(permission)
    const watched = watch(first)
    await readyValue(watched)

    push(first, '6', 11)

    await vi.waitFor(() => expect(valueOf(watched.last()).valueJson).toBe('6'))
  })

  it('starts and stops listening as the permissions change', async () => {
    const connectionBefore = connection()
    signInWith()
    const watched = watch(first)
    await readyValue(watched)
    expect(connection()).toBe(connectionBefore)

    signInWith('dashboards.view')
    push(first, '6', 11)
    await vi.waitFor(() => expect(valueOf(watched.last()).valueJson).toBe('6'))

    signInWith()
    push(first, '9', 12)
    expect(cachedValue(first)).toBe('6')
  })

  it('is stale while the connection is lost', async () => {
    const watched = watch(first)
    await readyValue(watched)

    noteRealtimeLost()

    expect(watched.last()).toMatchObject({ status: 'ready', stale: true })
  })

  it('reads the list again after it is removed from the cache', async () => {
    const watched = watch(first)
    await readyValue(watched)

    queryClient.removeQueries({ queryKey: queryKeys.helpers(null), exact: true })

    await vi.waitFor(() => expect(backend.listRequests).toBe(2))
    await readyValue(watched)
    expect(observerCount(queryKeys.helpers(null))).toBe(1)
  })

  it('asks nothing after a sign-out and keeps the last snapshot', async () => {
    const watched = watch(first)
    await readyValue(watched)
    const snapshot = watched.last()

    tearDownSessionState()
    await settleQueries(queryClient)

    expect(backend.listRequests).toBe(1)
    expect(queryClient.getQueryCache().getAll()).toEqual([])
    expect(watched.last()).toBe(snapshot)
  })
})

describe('watching a helper the cached list does not have', () => {
  const added = guid(9)

  const cacheList = async () => {
    const watched = watch(first)
    await readyValue(watched)
    watched.stop()
  }

  const statuses = (watched: ReturnType<typeof watch>) => watched.seen.map((snapshot) => snapshot.status)

  it('reads the list once more before it answers, and finds a helper added elsewhere', async () => {
    await cacheList()
    backend.helpers = [...backend.helpers, helper(added)]

    const watched = watch(added)

    expect(watched.seen).toEqual([{ status: 'loading' }])
    await readyValue(watched)
    expect(statuses(watched)).toEqual(['loading', 'ready'])
    expect(backend.listRequests).toBe(2)
  })

  it('is missing after that read when the helper is gone, and stays so over later reads', async () => {
    await cacheList()

    const watched = watch(added)
    await vi.waitFor(() => expect(watched.last()).toEqual({ status: 'missing' }))
    await reread()
    await reread()
    await settleQueries(queryClient)

    expect(statuses(watched)).toEqual(['loading', 'missing'])
  })

  it('reads once for several helpers opened together', async () => {
    await cacheList()
    await settleQueries(queryClient)
    const before = backend.listRequests

    const watched = [watch(added), watch(guid(10)), watch(guid(11))]

    await vi.waitFor(() => expect(watched.map((each) => each.last().status)).toEqual(['missing', 'missing', 'missing']))
    await settleQueries(queryClient)
    expect(backend.listRequests).toBe(before + 1)
  })

  it('waits for a read that is already under way instead of starting another', async () => {
    const existing = watch(first)
    await readyValue(existing)
    await settleQueries(queryClient)
    const before = backend.listRequests
    backend.helpers = [...backend.helpers, helper(added)]

    const running = reread()
    const watched = watch(added)

    await readyValue(watched)
    await running
    expect(statuses(watched)).toEqual(['loading', 'ready'])
    expect(backend.listRequests).toBe(before + 1)
  })

  it('does not take a pushed value of another helper for that read', async () => {
    const existing = watch(first)
    await readyValue(existing)
    await settleQueries(queryClient)
    backend.helpers = [...backend.helpers, helper(added)]

    const watched = watch(added)
    push(first, '4', 11)

    await readyValue(watched)
    expect(statuses(watched)).toEqual(['loading', 'ready'])
  })
})

describe('a push while the helper list is being read', () => {
  it('is kept over the answer of that read', async () => {
    let release = () => {}
    const held = new Promise<void>((resolve) => {
      release = resolve
    })
    server.use(
      http.get('/api/helpers', async () => {
        backend.listRequests += 1
        await held
        return HttpResponse.json(backend.helpers)
      }),
    )
    const watched = watch(first)
    await vi.waitFor(() => expect(backend.listRequests).toBeGreaterThan(0))

    push(first, '8', 11)
    release()

    expect((await readyValue(watched)).valueJson).toBe('8')
    await settleQueries(queryClient)
    expect(valueOf(watched.last()).valueJson).toBe('8')
  })
})

describe('whether a watched helper can be changed', () => {
  beforeEach(() => {
    backend.helpers = [helper(first, { attachedToLogicalDeviceId: device }), helper(second)]
  })

  it.each([
    { permissions: ['helpers.manage'], canControl: false, attached: true, free: true, reads: 0 },
    { permissions: ['helpers.manage', 'devices.control'], canControl: false, attached: true, free: true, reads: 0 },
    { permissions: ['dashboards.view'], canControl: true, attached: false, free: false, reads: 0 },
    { permissions: ['devices.control'], canControl: true, attached: true, free: true, reads: 1 },
    { permissions: ['devices.control'], canControl: false, attached: false, free: true, reads: 1 },
  ])(
    'with $permissions and control of the device $canControl',
    async ({ permissions, canControl, attached, free, reads }) => {
      signInWith(...permissions)
      backend.canControl = canControl

      const onDevice = watch(first)
      const alone = watch(second)
      await readyValue(onDevice)
      await settleQueries(queryClient)

      expect(valueOf(onDevice.last()).canChange).toBe(attached)
      expect(valueOf(alone.last()).canChange).toBe(free)
      expect(backend.bulkRequests).toHaveLength(reads)
    },
  )

  it('cannot be changed when the attached device cannot be read', async () => {
    signInWith('devices.control')
    backend.deviceDeleted = true

    const watched = watch(first)

    await readyValue(watched)
    await settleQueries(queryClient)
    expect(valueOf(watched.last()).canChange).toBe(false)
  })

  it('follows the attached device and ignores what does not matter', async () => {
    signInWith('devices.control')
    const watched = watch(first)
    await vi.waitFor(() => expect(valueOf(watched.last()).canChange).toBe(true))
    const heard = watched.seen.length

    queryClient.setQueryData(queryKeys.typedDevice(device), detail(device, true, 'Renamed'))
    await settleQueries(queryClient)
    expect(watched.seen).toHaveLength(heard)

    queryClient.setQueryData(queryKeys.typedDevice(device), detail(device, false))
    await vi.waitFor(() => expect(valueOf(watched.last()).canChange).toBe(false))

    backend.deviceDeleted = true
    queryClient.setQueryData(queryKeys.typedDevice(device), detail(device, true))
    await vi.waitFor(() => expect(valueOf(watched.last()).canChange).toBe(true))
    queryClient.removeQueries({ queryKey: queryKeys.typedDevice(device), exact: true })
    await vi.waitFor(() => expect(valueOf(watched.last()).canChange).toBe(false))
    await settleQueries(queryClient)
  })

  it('starts and stops reading the device as the permissions change', async () => {
    signInWith('dashboards.view')
    const watched = watch(first)
    expect((await readyValue(watched)).canChange).toBe(false)
    expect(backend.bulkRequests).toHaveLength(0)

    signInWith('devices.control')
    await vi.waitFor(() => expect(valueOf(watched.last()).canChange).toBe(true))
    expect(observerCount(queryKeys.typedDevice(device))).toBe(1)

    signInWith('helpers.manage')
    expect(valueOf(watched.last()).canChange).toBe(true)
    expect(observerCount(queryKeys.typedDevice(device))).toBe(0)

    signInWith('dashboards.view')
    expect(valueOf(watched.last()).canChange).toBe(false)
  })

  it('stops reading the device when the helper is detached and when no one watches', async () => {
    signInWith('devices.control')
    const watched = watch(first)
    await vi.waitFor(() => expect(valueOf(watched.last()).canChange).toBe(true))

    backend.helpers = [helper(first)]
    await reread()
    await vi.waitFor(() => expect(observerCount(queryKeys.typedDevice(device))).toBe(0))

    backend.helpers = [helper(first, { attachedToLogicalDeviceId: device })]
    await reread()
    await vi.waitFor(() => expect(observerCount(queryKeys.typedDevice(device))).toBe(1))
    watched.stop()
    expect(observerCount(queryKeys.typedDevice(device))).toBe(0)
    expect(observerCount(queryKeys.helpers(null))).toBe(0)
  })
})
