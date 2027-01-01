import { renderHook, act } from '@testing-library/react'
import { QueryObserver } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { apiClient } from '../../lib/api'
import { useAuthStore } from '../auth/authStore'
import { useDataHub } from './useDataHub'

beforeEach(() => {
  vi.spyOn(apiClient.auth, 'me').mockImplementation(async () => useAuthStore.getState().user!)
})

type TestDevice = { id: string; deviceType?: string }

type MockConn = {
  on: ReturnType<typeof vi.fn>
  start: ReturnType<typeof vi.fn>
  stop: ReturnType<typeof vi.fn>
  invoke: ReturnType<typeof vi.fn>
  onreconnecting: ReturnType<typeof vi.fn>
  onreconnected: ReturnType<typeof vi.fn>
  onclose: ReturnType<typeof vi.fn>
  state: string
  connectionId: string | null
  accessTokenFactory?: () => Promise<string>
}

function getLastConn(): MockConn {
  return (globalThis as Record<string, unknown>).__lastSignalRConn as MockConn
}

async function flushAsync() {
  for (let i = 0; i < 5; i++) {
    await Promise.resolve()
  }
}

function seedTypedDevices(devices: TestDevice[]) {
  queryClient.setQueryData(queryKeys.typedDevices, devices)
}

describe('useDataHub — connection', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    ;(window as unknown as Record<string, unknown>).__reeve_test_signalr_received__ = undefined
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '11111111-1111-1111-1111-111111111111',
        userName: 'test',
        displayName: 'Test User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('invokes no hub method on connect, on a device-cache change, on a reconnect or on unmount', async () => {
    seedTypedDevices([{ id: 'd1' }, { id: 'd2' }])
    queryClient.setQueryData(queryKeys.physicalDevices, [{ deviceSourceId: 's1', logicalDeviceId: 'd3' }])

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const conn = getLastConn()
    expect(conn.start).toHaveBeenCalled()
    conn.state = 'Connected'

    await act(async () => {
      seedTypedDevices([{ id: 'd2' }, { id: 'd4' }])
      queryClient.setQueryData(queryKeys.physicalDevices, [])
      await flushAsync()
    })
    const onReconnected = conn.onreconnected.mock.calls[0][0] as (id: string) => void
    await act(async () => {
      onReconnected('reconnected-id')
      await flushAsync()
    })
    unmount()
    await act(async () => { await flushAsync() })

    expect(conn.invoke).not.toHaveBeenCalled()
  })

  it('exposes a per-device counter on window for e2e assertions', async () => {
    seedTypedDevices([{ id: 'd1' }])
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const conn = getLastConn()
    const handler = conn.on.mock.calls.find((c) => c[0] === 'deviceStateChanged')?.[1] as
      | ((event: { deviceId: string }) => void)
      | undefined
    expect(handler).toBeDefined()

    handler!({ deviceId: 'd1' })
    handler!({ deviceId: 'd1' })
    handler!({ deviceId: 'other' })

    const counters = (window as unknown as { __reeve_test_signalr_received__: Record<string, number> })
      .__reeve_test_signalr_received__
    expect(counters).toEqual({ d1: 2, other: 1 })

    unmount()
  })
})

describe('useDataHub — canonical state merge', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '55555555-5555-5555-5555-555555555555',
        userName: 'p56user',
        displayName: 'Canonical State User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  function getStateChangedHandler() {
    const conn = getLastConn()
    return conn.on.mock.calls.find((c) => c[0] === 'deviceStateChanged')?.[1] as
      | ((event: Record<string, unknown>) => void)
      | undefined
  }

  const descriptor = {
    deviceType: 'Light',
    capabilities: [
      { key: 'light.brightness', kind: 'Number', controllable: true, label: 'Brightness' },
      { key: 'light.colorTemperature', kind: 'Number', controllable: true, label: 'Color temperature' },
    ],
  }
  const canonicalState = {
    'light.colorTemperature': { kind: 'Number', number: 4000 },
    'light.brightness': null,
  }

  it('merges canonicalState into the cached typed-devices list entry', async () => {
    queryClient.setQueryData(queryKeys.typedDevices, [
      { id: 'dev-1', deviceType: 'Light', capturedAtUtc: null },
    ])
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const handler = getStateChangedHandler()
    expect(handler).toBeDefined()

    act(() => {
      handler!({
        deviceId: 'dev-1',
        state: { state: 'OFF' },
        capturedAtUtc: '2026-06-04T10:00:00Z',
        lastSeenAtUtc: '2026-06-04T10:00:00Z',
        freshness: 'fresh',
        deviceType: 'Light',
        canonicalState,
      })
    })

    const list = queryClient.getQueryData(queryKeys.typedDevices) as Array<Record<string, unknown>>
    const merged = list.find((d) => d.id === 'dev-1')!
    expect(merged.canonicalState).toEqual(canonicalState)

    unmount()
  })

  it.each([true, false])('applies silent %s from an event older than the listed entry, and nothing else', async (silent) => {
    const entry = {
      id: 'dev-1',
      deviceType: 'Sensor',
      capturedAtUtc: '2026-06-04T12:00:00Z',
      lastSeenAtUtc: '2026-06-04T12:00:00Z',
      freshness: 'fresh',
      silent: !silent,
      canonicalState,
    }
    const detail = { ...entry, state: { state: 'ON' }, recentCommands: [] }
    queryClient.setQueryData(queryKeys.typedDevices, [entry])
    queryClient.setQueryData(queryKeys.typedDevice('dev-1'), detail)
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries')

    act(() => {
      getStateChangedHandler()!({
        deviceId: 'dev-1',
        state: { state: 'OFF' },
        capturedAtUtc: '2026-06-03T10:00:00Z',
        lastSeenAtUtc: '2026-06-03T10:00:00Z',
        freshness: 'stale',
        silent,
        canonicalState: {},
      })
    })

    expect(queryClient.getQueryData(queryKeys.typedDevices)).toEqual([{ ...entry, silent }])
    expect(queryClient.getQueryData(queryKeys.typedDevice('dev-1'))).toEqual(detail)
    expect(invalidate).not.toHaveBeenCalled()
    invalidate.mockRestore()
    unmount()
  })

  it('merges canonicalState into the cached per-device detail entry', async () => {
    queryClient.setQueryData(queryKeys.typedDevice('dev-2'), {
      id: 'dev-2',
      deviceType: 'Light',
      capturedAtUtc: null,
      recentCommands: [],
    })
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const handler = getStateChangedHandler()
    act(() => {
      handler!({
        deviceId: 'dev-2',
        state: { state: 'OFF' },
        capturedAtUtc: '2026-06-04T10:00:00Z',
        lastSeenAtUtc: '2026-06-04T10:00:00Z',
        freshness: 'fresh',
        deviceType: 'Light',
        canonicalState,
      })
    })

    const detail = queryClient.getQueryData(queryKeys.typedDevice('dev-2')) as Record<string, unknown>
    expect(detail.canonicalState).toEqual(canonicalState)

    unmount()
  })

  it('retains the prior cached canonicalState when a state-only push omits it', async () => {
    queryClient.setQueryData(queryKeys.typedDevices, [
      { id: 'dev-3', deviceType: 'Light', capturedAtUtc: null, canonicalState, availabilityDescriptor: descriptor },
    ])
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const handler = getStateChangedHandler()
    act(() => {
      handler!({
        deviceId: 'dev-3',
        state: { state: 'ON' },
        capturedAtUtc: '2026-06-04T10:05:00Z',
        lastSeenAtUtc: '2026-06-04T10:05:00Z',
        freshness: 'fresh',
        deviceType: 'Light',
      })
    })

    const list = queryClient.getQueryData(queryKeys.typedDevices) as Array<Record<string, unknown>>
    const merged = list.find((d) => d.id === 'dev-3')!
    expect(merged.canonicalState).toEqual(canonicalState)
    expect(merged.availabilityDescriptor).toEqual(descriptor)

    unmount()
  })
})

describe('useDataHub — accessTokenFactory', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '33333333-3333-3333-3333-333333333333',
        userName: 'fe004user',
        displayName: 'Token Factory User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
    vi.restoreAllMocks()
  })

  it('starts the first connection without probing the session the user was just signed in with', async () => {
    const { api: axiosApi } = await import('../../lib/http')
    const getSpy = vi.spyOn(axiosApi, 'get').mockResolvedValue({ data: {} })

    seedTypedDevices([{ id: 'fe004-d1' }])
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    expect(getSpy).not.toHaveBeenCalledWith('/api/auth/me')
    expect(getLastConn().start).toHaveBeenCalledTimes(1)

    unmount()
  })

  it('probes the session before a restart and still restarts when the probe rejects', async () => {
    vi.useFakeTimers()
    try {
      const { api: axiosApi } = await import('../../lib/http')
      const getSpy = vi.spyOn(axiosApi, 'get').mockRejectedValueOnce({
        isAxiosError: true,
        response: { status: 401 },
        message: 'Unauthorized',
      })

      seedTypedDevices([{ id: 'fe004-d3' }])
      const { unmount } = renderHook(() => useDataHub())
      await act(async () => { await flushAsync() })
      const conn = getLastConn()
      const onClose = conn.onclose.mock.calls[0][0] as (error?: Error) => void

      await act(async () => {
        onClose(new Error('dropped'))
        await vi.runOnlyPendingTimersAsync()
        await flushAsync()
      })

      expect(getSpy).toHaveBeenCalledWith('/api/auth/me')
      expect(conn.start).toHaveBeenCalledTimes(2)
      expect(getSpy.mock.invocationCallOrder[0]).toBeLessThan(conn.start.mock.invocationCallOrder[1])

      unmount()
    } finally {
      vi.useRealTimers()
    }
  })
})

describe('useDataHub — reconnect invalidation', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '44444444-4444-4444-4444-444444444444',
        userName: 'perf011user',
        displayName: 'Reconnect User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
    vi.restoreAllMocks()
  })

  function onScreen(key: readonly unknown[]) {
    const read = vi.fn().mockResolvedValue([])
    const release = new QueryObserver(queryClient, { queryKey: key, queryFn: read, staleTime: Infinity }).subscribe(() => {})
    return { read, release }
  }

  it('reads what is on screen once after reconnects in a row, within five seconds, and marks the rest stale', async () => {
    vi.spyOn(Math, 'random').mockReturnValue(0.5)
    vi.useFakeTimers()
    try {
      const shown = onScreen(queryKeys.typedDevices)
      queryClient.setQueryData(queryKeys.physicalDevices, [])
      const { unmount } = renderHook(() => useDataHub())
      await act(async () => { await vi.advanceTimersByTimeAsync(1) })
      const conn = getLastConn()

      act(() => {
        conn.onreconnected.mock.calls[0][0]('first-id')
        conn.onreconnected.mock.calls[0][0]('second-id')
      })
      await act(async () => { await vi.advanceTimersByTimeAsync(2_499) })
      expect(shown.read).toHaveBeenCalledTimes(1)
      await act(async () => { await vi.advanceTimersByTimeAsync(1) })

      expect(shown.read).toHaveBeenCalledTimes(2)
      expect(queryClient.getQueryState(queryKeys.physicalDevices)?.isInvalidated).toBe(true)
      shown.release()
      unmount()
    } finally {
      vi.useRealTimers()
    }
  })

  it('announces a reconnect and a restart, but not the first connection', async () => {
    const { api: axiosApi } = await import('../../lib/http')
    vi.spyOn(axiosApi, 'get').mockResolvedValue({ data: {} })
    vi.useFakeTimers()
    let reconnects = 0
    const count = () => { reconnects += 1 }
    window.addEventListener('reeve:realtime-reconnected', count)
    try {
      const { unmount } = renderHook(() => useDataHub())
      await act(async () => { await flushAsync() })
      expect(reconnects).toBe(0)

      const conn = getLastConn()
      act(() => { conn.onreconnected.mock.calls[0][0]() })
      expect(reconnects).toBe(1)

      await act(async () => {
        conn.onclose.mock.calls[0][0](new Error('dropped'))
        window.dispatchEvent(new Event('online'))
        await flushAsync()
      })
      expect(conn.start).toHaveBeenCalledTimes(2)
      expect(reconnects).toBe(2)
      unmount()
    } finally {
      window.removeEventListener('reeve:realtime-reconnected', count)
      vi.useRealTimers()
    }
  })

  it('reads again after a reconnect whatever failed on screen during the outage', async () => {
    const readRooms = vi.fn().mockRejectedValueOnce(new Error('Bad Gateway')).mockResolvedValue(['Kitchen'])
    const observer = new QueryObserver(queryClient, { queryKey: ['rooms-on-screen'], queryFn: readRooms, retry: false })
    vi.useFakeTimers()
    try {
      const release = observer.subscribe(() => {})
      const { unmount } = renderHook(() => useDataHub())
      await act(async () => { await vi.advanceTimersByTimeAsync(1) })
      expect(observer.getCurrentResult().isError).toBe(true)

      act(() => { getLastConn().onreconnected.mock.calls[0][0]() })
      await act(async () => { await vi.advanceTimersByTimeAsync(5_001) })

      expect(observer.getCurrentResult().data).toEqual(['Kitchen'])
      release()
      unmount()
    } finally {
      vi.useRealTimers()
    }
  })

  it('reads everything again after a restart, but not after the first connection', async () => {
    const { api: axiosApi } = await import('../../lib/http')
    vi.spyOn(axiosApi, 'get').mockResolvedValue({ data: {} })
    vi.useFakeTimers()
    try {
      const shown = onScreen(queryKeys.physicalDevices)
      const { unmount } = renderHook(() => useDataHub())
      await act(async () => { await vi.advanceTimersByTimeAsync(5_000) })
      expect(shown.read).toHaveBeenCalledTimes(1)

      const conn = getLastConn()
      await act(async () => {
        conn.onclose.mock.calls[0][0](new Error('dropped'))
        await vi.advanceTimersByTimeAsync(11_000)
      })

      expect(conn.start).toHaveBeenCalledTimes(2)
      expect(shown.read).toHaveBeenCalledTimes(2)
      shown.release()
      unmount()
    } finally {
      vi.useRealTimers()
    }
  })

  it('reads the visible device details again when the first connection comes up', async () => {
    const detail = onScreen(queryKeys.typedDevice('p11-d1'))
    await flushAsync()

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    expect(detail.read).toHaveBeenCalledTimes(2)
    detail.release()
    unmount()
  })
})

describe('useDataHub — notification event dispatch', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '66666666-6666-6666-6666-666666666666',
        userName: 'notifuser',
        displayName: 'Notification User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('dispatches reeve:notification CustomEvent on window when the SignalR notification handler fires', async () => {
    seedTypedDevices([])
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const conn = getLastConn()
    const handler = conn.on.mock.calls.find((c: unknown[]) => c[0] === 'notification')?.[1] as
      | ((event: { title: string; message: string; level: string; timestamp: string }) => void)
      | undefined
    expect(handler).toBeDefined()

    const received: CustomEvent<{ title: string; message: string; level: string; timestamp: string }>[] = []
    const listener = (e: Event) => {
      received.push(e as CustomEvent<{ title: string; message: string; level: string; timestamp: string }>)
    }
    window.addEventListener('reeve:notification', listener)

    const payload = {
      title: 'Lights on',
      message: 'Automation turned lights on in the living room.',
      level: 'info' as const,
      timestamp: '2026-06-10T12:00:00Z',
    }

    act(() => {
      handler!(payload)
    })

    window.removeEventListener('reeve:notification', listener)

    expect(received).toHaveLength(1)
    expect(received[0].detail).toEqual(payload)

    unmount()
  })
})

const LOGICAL_ID = '77777777-7777-7777-7777-777777777777'
const OTHER_LOGICAL_ID = '88888888-8888-8888-8888-888888888888'
const SOURCE_A = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
const SOURCE_B = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'

function physicalSummary(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    deviceSourceId: SOURCE_A,
    logicalDeviceId: LOGICAL_ID,
    logicalDeviceDisplayName: 'Hallway light',
    displayName: 'zigbee hallway',
    reportedName: null,
    friendlyName: null,
    externalId: '0x0011',
    deviceType: 'Light',
    health: 'Online',
    freshness: 'fresh',
    isActiveSource: true,
    priority: 0,
    roomId: null,
    roomName: null,
    pluginTypeId: 'zigbee2mqtt',
    pluginDisplayName: 'Zigbee2MQTT',
    capturedAtUtc: '2026-08-17T10:00:00Z',
    lastSeenAtUtc: '2026-08-17T10:00:00Z',
    lastHeardAtUtc: '2026-08-17T10:00:00Z',
    effectiveAccess: {
      deviceId: LOGICAL_ID,
      canView: true,
      canControl: true,
      resolutionSource: 'Role',
      overrideMode: null,
    },
    availabilityDescriptor: null,
    canonicalState: null,
    ...overrides,
  }
}

describe('useDataHub — physical-layer realtime', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '77777777-7777-7777-7777-777777777777',
        userName: 'm2user',
        displayName: 'M2 User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
    vi.restoreAllMocks()
  })

  function getHandler(eventName: string) {
    const conn = getLastConn()
    return conn.on.mock.calls.find((c: unknown[]) => c[0] === eventName)?.[1] as
      | ((event: Record<string, unknown>) => void)
      | undefined
  }

  function readList(key: readonly unknown[]): Array<Record<string, unknown>> | undefined {
    return queryClient.getQueryData(key) as Array<Record<string, unknown>> | undefined
  }

  function readEntry(key: readonly unknown[]): Record<string, unknown> | undefined {
    return queryClient.getQueryData(key) as Record<string, unknown> | undefined
  }

  it('deviceStateChanged carrying a deviceSourceId patches that source only, never its sibling', async () => {
    queryClient.setQueryData(queryKeys.physicalDevices, [
      physicalSummary(),
      physicalSummary({ deviceSourceId: SOURCE_B, isActiveSource: false, priority: 1 }),
    ])
    queryClient.setQueryData(queryKeys.physicalDevice(SOURCE_A), physicalSummary())
    queryClient.setQueryData(queryKeys.physicalDevice(SOURCE_B), physicalSummary({ deviceSourceId: SOURCE_B }))

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceStateChanged')!({
        deviceId: LOGICAL_ID,
        deviceSourceId: SOURCE_A,
        state: { state: 'ON' },
        sourceState: { state: 'ON' },
        capturedAtUtc: '2026-08-17T12:00:00Z',
        lastSeenAtUtc: '2026-08-17T12:00:00Z',
        freshness: 'stale',
        deviceType: 'Light',
      })
    })

    const list = readList(queryKeys.physicalDevices)!
    const patched = list.find((entry) => entry.deviceSourceId === SOURCE_A)!
    const sibling = list.find((entry) => entry.deviceSourceId === SOURCE_B)!
    expect(patched.capturedAtUtc).toBe('2026-08-17T12:00:00Z')
    expect(patched.freshness).toBe('stale')
    expect(sibling.capturedAtUtc).toBe('2026-08-17T10:00:00Z')
    expect(sibling.freshness).toBe('fresh')

    expect(readEntry(queryKeys.physicalDevice(SOURCE_A))!.state).toEqual({ state: 'ON' })
    expect(readEntry(queryKeys.physicalDevice(SOURCE_A))!.capturedAtUtc).toBe('2026-08-17T12:00:00Z')
    expect(readEntry(queryKeys.physicalDevice(SOURCE_B))!.capturedAtUtc).toBe('2026-08-17T10:00:00Z')
    expect(readEntry(queryKeys.physicalDevice(SOURCE_B))!.state).toBeUndefined()
    expect(queryClient.getQueryState(queryKeys.physicalDevices)?.isInvalidated).toBe(false)

    unmount()
  })

  it('deviceStateChanged moves last seen on the logical detail for its own source only, and never backwards', async () => {
    const detail = (a: string, b: string) => ({
      id: LOGICAL_ID,
      sources: [
        { id: SOURCE_A, health: 'Online', lastSeenAtUtc: a, lastHeardAtUtc: a },
        { id: SOURCE_B, health: 'Online', lastSeenAtUtc: b, lastHeardAtUtc: b },
      ],
    })
    queryClient.setQueryData(queryKeys.logicalDevices.detail(LOGICAL_ID), detail('2026-08-17T10:00:00Z', '2026-08-17T10:00:00Z'))

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const frame = (lastSeenAtUtc: string) =>
      act(() => {
        getHandler('deviceStateChanged')!({
          deviceId: LOGICAL_ID, deviceSourceId: SOURCE_A, state: {}, capturedAtUtc: lastSeenAtUtc, lastSeenAtUtc, freshness: 'fresh',
        })
      })
    const read = () => queryClient.getQueryData<ReturnType<typeof detail>>(queryKeys.logicalDevices.detail(LOGICAL_ID))!.sources

    frame('2026-08-17T12:00:00Z')
    expect(read().map((source) => source.lastSeenAtUtc)).toEqual(['2026-08-17T12:00:00Z', '2026-08-17T10:00:00Z'])
    expect(read().map((source) => source.lastHeardAtUtc)).toEqual(['2026-08-17T12:00:00Z', '2026-08-17T10:00:00Z'])
    frame('2026-08-17T11:00:00Z')
    expect(read()[0].lastSeenAtUtc).toBe('2026-08-17T12:00:00Z')
    expect(queryClient.getQueryState(queryKeys.logicalDevices.detail(LOGICAL_ID))?.isInvalidated).toBe(false)

    unmount()
  })

  it('deviceStateChanged for a source that is not Online refetches the logical detail instead of patching it', async () => {
    const key = queryKeys.logicalDevices.detail(LOGICAL_ID)
    queryClient.setQueryData(key, {
      id: LOGICAL_ID,
      sources: [{ id: SOURCE_A, health: 'Degraded', lastSeenAtUtc: '2026-08-17T10:00:00Z', lastHeardAtUtc: '2026-08-17T10:00:00Z' }],
    })

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceStateChanged')!({
        deviceId: LOGICAL_ID, deviceSourceId: SOURCE_A, state: {}, capturedAtUtc: '2026-08-17T12:00:00Z',
        lastSeenAtUtc: '2026-08-17T12:00:00Z', freshness: 'fresh',
      })
    })

    expect(queryClient.getQueryState(key)?.isInvalidated).toBe(true)
    expect(queryClient.getQueryData<{ sources: { lastSeenAtUtc: string }[] }>(key)!.sources[0].lastSeenAtUtc).toBe('2026-08-17T10:00:00Z')

    unmount()
  })

  it('deviceSourceStateChanged patches that source and leaves the device untouched', async () => {
    const activeDescriptor = {
      deviceType: 'Light',
      capabilities: [
        { key: 'light.isOn', kind: 'Toggle', controllable: true, label: 'On' },
        { key: 'light.colorTemperature', kind: 'Number', controllable: true, label: 'Color temperature' },
      ],
    }
    const activeCanonicalState = {
      'light.isOn': { kind: 'Toggle', boolean: true },
      'light.colorTemperature': { kind: 'Number', number: 4000 },
    }
    const standbyDescriptor = {
      deviceType: 'Light',
      capabilities: [{ key: 'light.isOn', kind: 'Toggle', controllable: true, label: 'On' }],
    }
    const standbyCanonicalState = { 'light.isOn': { kind: 'Toggle', boolean: false } }

    queryClient.setQueryData(queryKeys.physicalDevices, [
      physicalSummary({ availabilityDescriptor: activeDescriptor, canonicalState: activeCanonicalState }),
      physicalSummary({
        deviceSourceId: SOURCE_B,
        isActiveSource: false,
        priority: 1,
        availabilityDescriptor: standbyDescriptor,
        canonicalState: standbyCanonicalState,
      }),
    ])
    queryClient.setQueryData(
      queryKeys.physicalDevice(SOURCE_B),
      physicalSummary({
        deviceSourceId: SOURCE_B,
        isActiveSource: false,
        availabilityDescriptor: standbyDescriptor,
        canonicalState: standbyCanonicalState,
        state: { state: 'OFF' },
      }),
    )
    const typedEntry = {
      id: LOGICAL_ID,
      deviceType: 'Light',
      canonicalState: activeCanonicalState,
      capturedAtUtc: '2026-08-17T10:00:00Z',
      lastSeenAtUtc: '2026-08-17T10:00:00Z',
      freshness: 'stale',
      silent: true,
    }
    queryClient.setQueryData(queryKeys.typedDevices, [typedEntry])
    queryClient.setQueryData(queryKeys.typedDevice(LOGICAL_ID), { ...typedEntry, state: { state: 'ON' }, recentCommands: [] })

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceSourceStateChanged')!({
        deviceId: LOGICAL_ID,
        deviceSourceId: SOURCE_B,
        state: { state: 'OFF', linkquality: 40 },
        canonicalState: standbyCanonicalState,
        capturedAtUtc: '2026-08-17T12:00:00Z',
        lastSeenAtUtc: '2026-08-17T12:00:00Z',
        freshness: 'fresh',
      })
    })

    const patchedRow = readList(queryKeys.physicalDevices)!.find((e) => e.deviceSourceId === SOURCE_B)!
    expect(patchedRow.capturedAtUtc).toBe('2026-08-17T12:00:00Z')
    expect(patchedRow.availabilityDescriptor).toEqual(standbyDescriptor)
    expect(patchedRow.canonicalState).toEqual(standbyCanonicalState)

    const patchedDetail = readEntry(queryKeys.physicalDevice(SOURCE_B))!
    expect(patchedDetail.availabilityDescriptor).toEqual(standbyDescriptor)
    expect(
      (patchedDetail.availabilityDescriptor as { capabilities: Array<{ key: string }> }).capabilities.map(
        (c) => c.key,
      ),
    ).not.toContain('light.colorTemperature')
    expect(patchedDetail.canonicalState).toEqual(standbyCanonicalState)
    expect(patchedDetail.state).toEqual({ state: 'OFF', linkquality: 40 })
    expect(patchedDetail.lastSeenAtUtc).toBe('2026-08-17T12:00:00Z')

    expect(readList(queryKeys.typedDevices)).toEqual([typedEntry])
    expect(readEntry(queryKeys.typedDevice(LOGICAL_ID))).toEqual({ ...typedEntry, state: { state: 'ON' }, recentCommands: [] })

    unmount()
  })

  it('a later backup source frame does not drop an earlier captured device frame', async () => {
    queryClient.setQueryData(queryKeys.typedDevices, [{ id: LOGICAL_ID, capturedAtUtc: '2026-08-17T10:00:00Z' }])
    queryClient.setQueryData(queryKeys.typedDevice(LOGICAL_ID), {
      id: LOGICAL_ID,
      capturedAtUtc: '2026-08-17T10:00:00Z',
      recentCommands: [],
    })

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const canonicalState = { 'light.isOn': { kind: 'Toggle', boolean: true } }
    act(() => {
      getHandler('deviceSourceStateChanged')!({
        deviceId: LOGICAL_ID,
        deviceSourceId: SOURCE_B,
        state: null,
        capturedAtUtc: '2026-08-17T12:00:00Z',
        lastSeenAtUtc: '2026-08-17T12:00:00Z',
        freshness: 'fresh',
      })
      getHandler('deviceStateChanged')!({
        deviceId: LOGICAL_ID,
        deviceSourceId: SOURCE_A,
        state: { state: 'ON' },
        canonicalState,
        capturedAtUtc: '2026-08-17T11:00:00Z',
        lastSeenAtUtc: '2026-08-17T11:00:00Z',
        freshness: 'fresh',
      })
    })

    for (const entry of [readList(queryKeys.typedDevices)![0], readEntry(queryKeys.typedDevice(LOGICAL_ID))!]) {
      expect(entry.capturedAtUtc).toBe('2026-08-17T11:00:00Z')
      expect(entry.canonicalState).toEqual(canonicalState)
    }

    unmount()
  })

  it('an older source frame changes nothing and a frame of one source leaves the other alone', async () => {
    const rows = [physicalSummary(), physicalSummary({ deviceSourceId: SOURCE_B, isActiveSource: false, priority: 1 })]
    queryClient.setQueryData(queryKeys.physicalDevices, rows)

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const frame = (capturedAtUtc: string) => ({
      deviceId: LOGICAL_ID,
      deviceSourceId: SOURCE_B,
      state: null,
      capturedAtUtc,
      lastSeenAtUtc: capturedAtUtc,
      freshness: 'stale',
    })

    act(() => getHandler('deviceSourceStateChanged')!(frame('2026-08-17T09:00:00Z')))
    expect(readList(queryKeys.physicalDevices)).toEqual(rows)

    act(() => getHandler('deviceSourceStateChanged')!(frame('2026-08-17T12:00:00Z')))
    const [first, second] = readList(queryKeys.physicalDevices)!
    expect(first).toEqual(rows[0])
    expect(second.capturedAtUtc).toBe('2026-08-17T12:00:00Z')
    expect(second.freshness).toBe('stale')

    unmount()
  })

  it('patches only the per-source timestamps when a frame carries no per-source projection', async () => {
    const ownDescriptor = {
      deviceType: 'Light',
      capabilities: [{ key: 'light.isOn', kind: 'Toggle', controllable: true, label: 'On' }],
    }
    const ownCanonicalState = { 'light.isOn': { kind: 'Toggle', boolean: false } }
    queryClient.setQueryData(queryKeys.physicalDevices, [
      physicalSummary({ availabilityDescriptor: ownDescriptor, canonicalState: ownCanonicalState }),
    ])
    queryClient.setQueryData(
      queryKeys.physicalDevice(SOURCE_A),
      physicalSummary({
        availabilityDescriptor: ownDescriptor,
        canonicalState: ownCanonicalState,
        state: { state: 'OFF' },
      }),
    )

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceStateChanged')!({
        deviceId: LOGICAL_ID,
        deviceSourceId: SOURCE_A,
        state: { state: 'ON', color_temp: 250 },
        canonicalState: { 'light.colorTemperature': { kind: 'Number', number: 4000 } },
        capturedAtUtc: '2026-08-17T12:00:00Z',
        lastSeenAtUtc: '2026-08-17T12:30:00Z',
        freshness: 'stale',
        deviceType: 'Light',
      })
    })

    const row = readList(queryKeys.physicalDevices)![0]
    expect(row.capturedAtUtc).toBe('2026-08-17T12:00:00Z')
    expect(row.lastSeenAtUtc).toBe('2026-08-17T12:30:00Z')
    expect(row.freshness).toBe('stale')
    expect(row.availabilityDescriptor).toEqual(ownDescriptor)
    expect(row.canonicalState).toEqual(ownCanonicalState)

    const detail = readEntry(queryKeys.physicalDevice(SOURCE_A))!
    expect(detail.freshness).toBe('stale')
    expect(detail.availabilityDescriptor).toEqual(ownDescriptor)
    expect(detail.canonicalState).toEqual(ownCanonicalState)
    expect(detail.state).toEqual({ state: 'OFF' })

    unmount()
  })

  it('drops an out-of-order deviceStateChanged frame on the physical entry', async () => {
    queryClient.setQueryData(queryKeys.physicalDevices, [physicalSummary()])
    queryClient.setQueryData(queryKeys.physicalDevice(SOURCE_A), physicalSummary())

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceStateChanged')!({
        deviceId: LOGICAL_ID,
        deviceSourceId: SOURCE_A,
        state: { state: 'OFF' },
        capturedAtUtc: '2026-08-17T09:00:00Z',
        lastSeenAtUtc: '2026-08-17T09:00:00Z',
        freshness: 'stale',
      })
    })

    const entry = readList(queryKeys.physicalDevices)![0]
    expect(entry.capturedAtUtc).toBe('2026-08-17T10:00:00Z')
    expect(entry.freshness).toBe('fresh')
    const detail = readEntry(queryKeys.physicalDevice(SOURCE_A))!
    expect(detail.capturedAtUtc).toBe('2026-08-17T10:00:00Z')
    expect(detail.state).toBeUndefined()

    unmount()
  })

  it('deviceCommandStatusChanged refetches this device’s per-source details — and nothing else', async () => {
    const CONTROL_SOURCE = 'cccccccc-cccc-cccc-cccc-cccccccccccc'
    const COMMAND_LOG_ID = 'dddddddd-dddd-dddd-dddd-dddddddddddd'

    queryClient.setQueryData(queryKeys.physicalDevices, [physicalSummary()])
    queryClient.setQueryData(queryKeys.physicalDevice(SOURCE_A), {
      ...physicalSummary(),
      recentCommands: [
        {
          id: COMMAND_LOG_ID,
          commandName: 'set_state',
          status: 'Accepted',
          payloadJson: null,
          failureReason: null,
          createdAtUtc: '2026-08-17T10:00:00Z',
          completedAtUtc: null,
        },
      ],
    })
    queryClient.setQueryData(queryKeys.physicalDevice(SOURCE_B), {
      ...physicalSummary({ deviceSourceId: SOURCE_B }),
      recentCommands: [],
    })
    queryClient.setQueryData(queryKeys.physicalDevice(CONTROL_SOURCE), {
      ...physicalSummary({ deviceSourceId: CONTROL_SOURCE, logicalDeviceId: OTHER_LOGICAL_ID }),
      recentCommands: [],
    })
    queryClient.setQueryData(queryKeys.typedDevice(LOGICAL_ID), { id: LOGICAL_ID, recentCommands: [] })

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    const handler = getHandler('deviceCommandStatusChanged')
    expect(handler).toBeDefined()

    act(() => {
      handler!({
        deviceId: LOGICAL_ID,
        commandLogId: COMMAND_LOG_ID,
        commandName: 'set_state',
        status: 'Failed',
        failureReason: 'Adapter did not answer',
        createdAtUtc: '2026-08-17T10:00:00Z',
        completedAtUtc: '2026-08-17T10:00:05Z',
        requestedBy: 'Alice',
      })
    })

    const logicalCommands = readEntry(queryKeys.typedDevice(LOGICAL_ID))!.recentCommands as Array<
      Record<string, unknown>
    >
    expect(logicalCommands[0]).toMatchObject({
      id: COMMAND_LOG_ID,
      status: 'Failed',
      failureReason: 'Adapter did not answer',
      requestedBy: 'Alice',
    })

    expect(queryClient.getQueryState(queryKeys.physicalDevice(SOURCE_A))?.isInvalidated).toBe(true)
    expect(queryClient.getQueryState(queryKeys.physicalDevice(SOURCE_B))?.isInvalidated).toBe(true)
    expect(queryClient.getQueryState(queryKeys.physicalDevice(CONTROL_SOURCE))?.isInvalidated).toBe(false)
    expect(queryClient.getQueryState(queryKeys.physicalDevices)?.isInvalidated).toBe(false)

    unmount()
  })

  it('an availability push leaves the state-capture time, so a later push of the same frame still lands', async () => {
    const captured = '2026-08-17T10:00:00Z'
    const canonicalState = { 'light.isOn': { kind: 'Toggle', boolean: true } }
    queryClient.setQueryData(queryKeys.typedDevices, [{ id: LOGICAL_ID, capturedAtUtc: captured, availability: 'Online' }])
    queryClient.setQueryData(queryKeys.typedDevice(LOGICAL_ID), {
      id: LOGICAL_ID,
      capturedAtUtc: captured,
      availability: 'Online',
      recentCommands: [],
    })

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceAvailabilityChanged')!({
        deviceId: LOGICAL_ID,
        availability: 'Offline',
        updatedAtUtc: '2026-08-17T10:05:00Z',
      })
    })
    act(() => {
      getHandler('deviceStateChanged')!({
        deviceId: LOGICAL_ID,
        state: {},
        capturedAtUtc: captured,
        lastSeenAtUtc: captured,
        freshness: 'fresh',
        deviceType: 'Light',
        canonicalState,
      })
    })

    const listed = readList(queryKeys.typedDevices)![0]
    expect(listed.availability).toBe('Offline')
    expect(listed.capturedAtUtc).toBe(captured)
    expect(listed.canonicalState).toEqual(canonicalState)
    const detail = readEntry(queryKeys.typedDevice(LOGICAL_ID))!
    expect(detail.availability).toBe('Offline')
    expect(detail.canonicalState).toEqual(canonicalState)

    unmount()
  })

  it('an availability push stamped with the instant of the state push before it makes the device available', async () => {
    const instant = '2026-08-17T10:05:00Z'
    queryClient.setQueryData(queryKeys.typedDevices, [
      { id: LOGICAL_ID, capturedAtUtc: '2026-08-17T10:00:00Z', availability: 'Offline' },
    ])
    queryClient.setQueryData(queryKeys.typedDevice(LOGICAL_ID), {
      id: LOGICAL_ID,
      capturedAtUtc: '2026-08-17T10:00:00Z',
      availability: 'Offline',
      recentCommands: [],
    })

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceStateChanged')!({
        deviceId: LOGICAL_ID,
        state: {},
        capturedAtUtc: instant,
        lastSeenAtUtc: instant,
        freshness: 'fresh',
        deviceType: 'Light',
      })
    })
    act(() => {
      getHandler('deviceAvailabilityChanged')!({
        deviceId: LOGICAL_ID,
        availability: 'Online',
        updatedAtUtc: instant,
      })
    })

    expect(readList(queryKeys.typedDevices)![0].availability).toBe('Online')
    expect(readEntry(queryKeys.typedDevice(LOGICAL_ID))!.availability).toBe('Online')

    unmount()
  })

  const describing = (...keys: string[]) => ({
    deviceType: 'Light',
    capabilities: keys.map((key) => ({ key, kind: 'Toggle', controllable: true, label: key })),
  })

  function seedDefinedDevice(descriptor: unknown) {
    queryClient.setQueryData(queryKeys.typedDevices, [
      { id: LOGICAL_ID, deviceType: 'Light', capturedAtUtc: '2026-08-17T10:00:00Z', availabilityDescriptor: descriptor },
    ])
    queryClient.setQueryData(queryKeys.typedDevice(LOGICAL_ID), {
      id: LOGICAL_ID,
      deviceType: 'Light',
      capturedAtUtc: '2026-08-17T10:00:00Z',
      availabilityDescriptor: descriptor,
      recentCommands: [],
    })
    queryClient.setQueryData(queryKeys.physicalDevices, [
      physicalSummary({ availabilityDescriptor: descriptor }),
      physicalSummary({ deviceSourceId: SOURCE_B, isActiveSource: false, availabilityDescriptor: descriptor }),
    ])
    queryClient.setQueryData(queryKeys.physicalDevice(SOURCE_A), physicalSummary({ availabilityDescriptor: descriptor }))
    queryClient.setQueryData(
      queryKeys.physicalDevice(SOURCE_B),
      physicalSummary({ deviceSourceId: SOURCE_B, availabilityDescriptor: descriptor }),
    )
  }

  function definedDevice() {
    const list = readList(queryKeys.physicalDevices)!
    return {
      typedRow: readList(queryKeys.typedDevices)![0],
      typedDetail: readEntry(queryKeys.typedDevice(LOGICAL_ID))!,
      rowA: list.find((entry) => entry.deviceSourceId === SOURCE_A)!,
      rowB: list.find((entry) => entry.deviceSourceId === SOURCE_B)!,
      detailA: readEntry(queryKeys.physicalDevice(SOURCE_A))!,
      detailB: readEntry(queryKeys.physicalDevice(SOURCE_B))!,
    }
  }

  it('deviceStateChanged leaves every cached descriptor alone', async () => {
    const cached = describing('light.isOn')
    seedDefinedDevice(cached)
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceStateChanged')!({
        deviceId: LOGICAL_ID,
        deviceSourceId: SOURCE_A,
        state: {},
        capturedAtUtc: '2026-08-17T12:00:00Z',
        lastSeenAtUtc: '2026-08-17T12:00:00Z',
        freshness: 'fresh',
        deviceType: 'Light',
      })
    })

    for (const entry of Object.values(definedDevice())) expect(entry.availabilityDescriptor).toEqual(cached)

    unmount()
  })

  it('an availability push older than the last one applied for the device is dropped, and another device is unaffected', async () => {
    const captured = '2026-08-17T10:00:00Z'
    queryClient.setQueryData(queryKeys.typedDevices, [
      { id: LOGICAL_ID, capturedAtUtc: captured, availability: 'Online' },
      { id: OTHER_LOGICAL_ID, capturedAtUtc: captured, availability: 'Online' },
    ])
    queryClient.setQueryData(queryKeys.typedDevice(LOGICAL_ID), {
      id: LOGICAL_ID,
      capturedAtUtc: captured,
      availability: 'Online',
      recentCommands: [],
    })

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceAvailabilityChanged')!({ deviceId: LOGICAL_ID, availability: 'Online', updatedAtUtc: '2026-08-17T10:06:00Z' })
      getHandler('deviceAvailabilityChanged')!({ deviceId: LOGICAL_ID, availability: 'Offline', updatedAtUtc: '2026-08-17T10:05:00Z' })
      getHandler('deviceAvailabilityChanged')!({ deviceId: OTHER_LOGICAL_ID, availability: 'Offline', updatedAtUtc: '2026-08-17T10:05:00Z' })
    })

    const listed = readList(queryKeys.typedDevices)!
    expect(listed.find((d) => d.id === LOGICAL_ID)!.availability).toBe('Online')
    expect(listed.find((d) => d.id === OTHER_LOGICAL_ID)!.availability).toBe('Offline')
    expect(readEntry(queryKeys.typedDevice(LOGICAL_ID))!.availability).toBe('Online')

    act(() => {
      getHandler('deviceAvailabilityChanged')!({ deviceId: LOGICAL_ID, availability: 'Offline', updatedAtUtc: '2026-08-17T10:07:00Z' })
    })
    expect(readList(queryKeys.typedDevices)!.find((d) => d.id === LOGICAL_ID)!.availability).toBe('Offline')

    unmount()
  })

  it('a reconnect forgets the availability stamps applied before it, so the first push after the gap applies', async () => {
    const captured = '2026-08-17T10:00:00Z'
    queryClient.setQueryData(queryKeys.typedDevices, [{ id: LOGICAL_ID, capturedAtUtc: captured, availability: 'Online' }])

    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })

    act(() => {
      getHandler('deviceAvailabilityChanged')!({ deviceId: LOGICAL_ID, availability: 'Offline', updatedAtUtc: '2026-08-17T10:06:00Z' })
      getHandler('deviceAvailabilityChanged')!({ deviceId: LOGICAL_ID, availability: 'Online', updatedAtUtc: '2026-08-17T10:05:00Z' })
    })
    expect(readList(queryKeys.typedDevices)!.find((d) => d.id === LOGICAL_ID)!.availability).toBe('Offline')

    act(() => {
      getLastConn().onreconnected.mock.calls[0][0]()
    })
    act(() => {
      getHandler('deviceAvailabilityChanged')!({ deviceId: LOGICAL_ID, availability: 'Online', updatedAtUtc: '2026-08-17T10:05:00Z' })
    })
    expect(readList(queryKeys.typedDevices)!.find((d) => d.id === LOGICAL_ID)!.availability).toBe('Online')

    unmount()
  })

})

describe('useDataHub — a push that lands while a detail fetch is in flight', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
    queryClient.clear()
    ;(window as unknown as Record<string, unknown>).__reeve_test_signalr_received__ = undefined
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '66666666-6666-6666-6666-666666666666',
        userName: 'raceuser',
        displayName: 'Race User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  const off = {
    id: 'dev-race',
    deviceType: 'Light',
    capturedAtUtc: '2026-06-04T10:00:00Z',
    state: { on: false },
    availability: 'Online',
    recentCommands: [],
  }

  const pushOn = {
    deviceId: 'dev-race',
    state: { on: true },
    capturedAtUtc: '2026-06-04T10:00:00Z',
    lastSeenAtUtc: '2026-06-04T10:00:00Z',
    freshness: 'fresh',
    deviceType: 'Light',
  }

  function deferred<T>() {
    let resolve!: (value: T) => void
    let reject!: (error: unknown) => void
    const promise = new Promise<T>((res, rej) => {
      resolve = res
      reject = rej
    })
    return { promise, resolve, reject }
  }

  async function holdFetchOpen<T>(key: readonly unknown[], seed: T) {
    const response = deferred<T>()
    const queryFn = vi.fn(() => response.promise)
    queryClient.setQueryData(key, seed)
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })
    queryClient.setQueryData(key, seed)
    const observer = new QueryObserver(queryClient, {
      queryKey: key,
      queryFn,
      staleTime: Infinity,
      retry: false,
    })
    const unsubscribeObserver = observer.subscribe(() => undefined)
    void queryClient.invalidateQueries({ queryKey: key })
    expect(queryFn).toHaveBeenCalledTimes(1)
    return {
      response,
      queryFn,
      finish: () => {
        unsubscribeObserver()
        unmount()
      },
    }
  }

  function waitForFetchToSettle(key: readonly unknown[]) {
    const query = queryClient.getQueryCache().find({ queryKey: key, exact: true })
    if (!query || query.state.fetchStatus !== 'fetching') return Promise.resolve()

    return new Promise<void>((resolve) => {
      const unsubscribe = queryClient.getQueryCache().subscribe((event) => {
        if (event.query !== query || query.state.fetchStatus === 'fetching') return
        unsubscribe()
        resolve()
      })
    })
  }

  function handlerFor(name: string) {
    return getLastConn().on.mock.calls.find((c) => c[0] === name)![1] as (e: unknown) => void
  }

  it('ends on the pushed state when the response in flight was read before it, with no further read', async () => {
    const key = queryKeys.typedDevice('dev-race')
    const held = await holdFetchOpen(key, off)

    act(() => handlerFor('deviceStateChanged')(pushOn))
    expect((queryClient.getQueryData(key) as typeof off).state).toEqual({ on: true })

    await act(async () => {
      held.response.resolve(off)
      await waitForFetchToSettle(key)
    })

    expect((queryClient.getQueryData(key) as typeof off).state).toEqual({ on: true })
    expect(held.queryFn).toHaveBeenCalledTimes(1)
    held.finish()
  })

  it('keeps every push that landed during one fetch, not only the last', async () => {
    const key = queryKeys.typedDevice('dev-race')
    const held = await holdFetchOpen(key, { ...off, availability: 'Online' })

    act(() => {
      handlerFor('deviceStateChanged')(pushOn)
      handlerFor('deviceAvailabilityChanged')({
        deviceId: 'dev-race',
        availability: 'Offline',
        updatedAtUtc: '2026-06-04T10:00:00Z',
      })
      handlerFor('deviceStateChanged')({ ...pushOn, state: { on: false } })
    })
    await act(async () => {
      held.response.resolve(off)
      await waitForFetchToSettle(key)
    })

    const settled = queryClient.getQueryData(key) as typeof off & { availability: string }
    expect(settled.state).toEqual({ on: false })
    expect(settled.availability).toBe('Offline')
    held.finish()
  })

  it('does not replace a response that is newer than the push', async () => {
    const key = queryKeys.typedDevice('dev-race')
    const held = await holdFetchOpen(key, off)

    act(() => handlerFor('deviceStateChanged')(pushOn))
    await act(async () => {
      held.response.resolve({ ...off, capturedAtUtc: '2026-06-04T10:00:05Z', state: { on: false } })
      await flushAsync()
    })

    expect((queryClient.getQueryData(key) as typeof off).state).toEqual({ on: false })
    held.finish()
  })

  it('writes the push over the physical-device entry whose fetch was in flight', async () => {
    const key = queryKeys.physicalDevice(SOURCE_A)
    const stale = physicalSummary({ canonicalState: { 'light.isOn': false }, capturedAtUtc: '2026-06-04T10:00:00Z' })
    const held = await holdFetchOpen(key, stale)

    act(() =>
      handlerFor('deviceStateChanged')({
        ...pushOn,
        deviceSourceId: SOURCE_A,
        sourceCanonicalState: { 'light.isOn': true },
      }),
    )
    await act(async () => {
      held.response.resolve(stale)
      await flushAsync()
    })

    expect((queryClient.getQueryData(key) as { canonicalState: unknown }).canonicalState).toEqual({
      'light.isOn': true,
    })
    expect(held.queryFn).toHaveBeenCalledTimes(1)
    held.finish()
  })

  it('still writes the push when the fetch in flight fails', async () => {
    const key = queryKeys.typedDevice('dev-race')
    const held = await holdFetchOpen(key, off)

    act(() => handlerFor('deviceStateChanged')(pushOn))
    await act(async () => {
      held.response.reject(new Error('offline'))
      await flushAsync()
    })

    expect((queryClient.getQueryData(key) as typeof off).state).toEqual({ on: true })
    held.finish()
  })

  it('writes the push over a list whose fetch was in flight', async () => {
    const stale = [{ ...off, id: 'dev-race', canonicalState: { 'light.isOn': false } }]
    const held = await holdFetchOpen(queryKeys.typedDevices, stale)

    act(() =>
      handlerFor('deviceStateChanged')({ ...pushOn, canonicalState: { 'light.isOn': true } }),
    )
    await act(async () => {
      held.response.resolve(stale)
      await flushAsync()
    })

    const list = queryClient.getQueryData(queryKeys.typedDevices) as Array<{ canonicalState: unknown }>
    expect(list[0].canonicalState).toEqual({ 'light.isOn': true })
    held.finish()
  })

  it('does nothing extra when no fetch was in flight', async () => {
    const queryFn = vi.fn(() => Promise.resolve(off))
    queryClient.setQueryData(queryKeys.typedDevice('dev-race'), off)
    const { unmount } = renderHook(() => useDataHub())
    await act(async () => { await flushAsync() })
    queryClient.setQueryData(queryKeys.typedDevice('dev-race'), off)
    const observer = new QueryObserver(queryClient, {
      queryKey: queryKeys.typedDevice('dev-race'),
      queryFn,
      staleTime: Infinity,
    })
    const unsubscribeObserver = observer.subscribe(() => undefined)

    await act(async () => {
      handlerFor('deviceStateChanged')(pushOn)
      await flushAsync()
    })

    expect(queryFn).not.toHaveBeenCalled()
    expect((queryClient.getQueryData(queryKeys.typedDevice('dev-race')) as typeof off).state).toEqual({ on: true })

    unsubscribeObserver()
    unmount()
  })
})
