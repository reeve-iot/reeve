import '@testing-library/jest-dom/vitest'
import { cleanup, configure, render } from '@testing-library/react'
import { __unsafe_useEmotionCache as useEmotionCache, type EmotionCache } from '@emotion/react'
import { afterAll, afterEach, beforeAll, beforeEach, expect, vi } from 'vitest'
import { createElement, type CSSProperties, type ReactNode } from 'react'
import { queryClient } from '../lib/queryClient'
import { resetAuthStore } from '../features/auth/authStore'
import { resetWorkflowEditorStoreForTests } from '../features/automations/workflow-editor/test/seedEditorStore'
import { resetViewModeStore } from '../features/viewMode/viewModeStore'
import { useDashboardStore } from '../features/dashboard/store/dashboardStore'
import { resetDefaultHandlers, server } from './server'
import { disposeTrackedRouters } from './disposableRouters'
import { resetLeafletMockState } from './leafletMockState'
import { installCameraSocketMock, resetCameraSocketMock } from './cameraSocketMock'
import { installCameraWebRtcMock, resetCameraWebRtcMock } from './cameraWebRtcMock'

Object.assign(window, { L_DISABLE_3D: true })

configure({ asyncUtilTimeout: 5000 })

queryClient.setDefaultOptions({
  ...queryClient.getDefaultOptions(),
  queries: { ...queryClient.getDefaultOptions().queries, retry: false },
})

vi.hoisted(function dropModulesEvaluatedSinceThePreviousFileLostItsMocks() {
  vi.resetModules()
})

vi.mock('hls.js', () => {
  class MockHls {
    loadSource = vi.fn()
    attachMedia = vi.fn()
    on = vi.fn()
    destroy = vi.fn()
    static readonly isSupported = vi.fn(() => false)
    static readonly Events = { ERROR: 'hlsError' }
  }
  return { default: MockHls }
})

vi.mock('../lib/map', async () => {
  const { createElement, useEffect } = await import('react')
  const { leafletMockState, DEFAULT_MOCK_ZOOM } = await import('./leafletMockState')
  const applyMockZoom = (zoom: number) => {
    if (leafletMockState.mapZoom === zoom) return
    leafletMockState.mapZoom = zoom
    leafletMockState.mapEventHandlers?.zoomend?.()
  }
  return {
    MapContainer: ({ children, style }: { children?: ReactNode; style?: CSSProperties }) =>
      createElement('div', { 'data-testid': 'map-container', style }, children),
    TileLayer: () => null,
    Marker: ({
      children,
      position,
      draggable,
      eventHandlers,
    }: {
      children?: ReactNode
      position?: [number, number]
      draggable?: boolean
      eventHandlers?: Record<string, (event: unknown) => void>
    }) => {
      leafletMockState.lastMarkerEventHandlers = eventHandlers ?? null
      return createElement(
        'div',
        {
          'data-testid': 'map-marker',
          'data-lat': position ? String(position[0]) : undefined,
          'data-lng': position ? String(position[1]) : undefined,
          'data-draggable': draggable ? 'true' : 'false',
        },
        children,
      )
    },
    Popup: ({ children }: { children?: ReactNode }) =>
      createElement('div', { 'data-testid': 'map-popup' }, children),
    Circle: ({ center, radius, className, children }: { center: [number, number]; radius: number; className?: string; children?: ReactNode }) =>
      createElement(
        'div',
        {
          'data-testid': 'map-circle',
          class: className,
          'data-lat': String(center[0]),
          'data-lng': String(center[1]),
          'data-radius': String(radius),
        },
        children,
      ),
    CircleMarker: ({ center, children }: { center?: [number, number]; children?: ReactNode }) =>
      createElement(
        'div',
        {
          'data-testid': 'map-circle-marker',
          'data-lat': center ? String(center[0]) : undefined,
          'data-lng': center ? String(center[1]) : undefined,
        },
        children,
      ),
    Tooltip: ({ children }: { children?: ReactNode }) =>
      createElement('div', { 'data-testid': 'map-tooltip' }, children),
    Polyline: ({ positions, className }: { positions: [number, number][]; className?: string }) =>
      createElement('div', { 'data-testid': 'map-polyline', class: className, 'data-length': String(positions.length) }),
    useMap: () => ({
      setView: (_center: unknown, zoom?: number) => {
        if (typeof zoom === 'number') applyMockZoom(zoom)
      },
      fitBounds: (_bounds: unknown, options?: { maxZoom?: number }) => {
        applyMockZoom(options?.maxZoom ?? DEFAULT_MOCK_ZOOM)
      },
      invalidateSize: () => {},
      getZoom: () => leafletMockState.mapZoom,
      getBounds: () => ({ contains: () => true }),
      getContainer: () => document.createElement('div'),
    }),
    useMapEvents: (handlers: Record<string, (...args: unknown[]) => void>) => {
      leafletMockState.lastClick =
        (handlers?.click as ((event: { latlng: { lat: number; lng: number } }) => void) | undefined) ?? null
      useEffect(() => {
        leafletMockState.mapEventHandlers = handlers
        return () => {
          if (leafletMockState.mapEventHandlers === handlers) leafletMockState.mapEventHandlers = null
        }
      })
      return null
    },
  }
})

vi.mock('leaflet', () => ({
  default: {
    Icon: {
      Default: {
        mergeOptions: () => {},
      },
    },
    icon: () => ({}),
    divIcon: () => ({}),
    latLngBounds: () => ({}),
    latLng: (lat: number, lng: number) => ({
      lat,
      lng,
      distanceTo: (other: { lat: number; lng: number }) => {
        const dLat = (other.lat - lat) * 111_320
        const dLng = (other.lng - lng) * 111_320 * Math.cos((lat * Math.PI) / 180)
        return Math.hypot(dLat, dLng)
      },
    }),
  },
}))

vi.mock('leaflet/dist/images/marker-icon-2x.png', () => ({ default: '' }))
vi.mock('leaflet/dist/images/marker-icon.png', () => ({ default: '' }))
vi.mock('leaflet/dist/images/marker-shadow.png', () => ({ default: '' }))
vi.mock('leaflet/dist/leaflet.css', () => ({}))

vi.mock('@microsoft/signalr', () => {
  class MockHubConnectionBuilder {
    private _accessTokenFactory?: () => Promise<string>
    private _url = ''

    withUrl(url: string, options?: { accessTokenFactory?: () => Promise<string>; withCredentials?: boolean }) {
      this._url = url
      if (options?.accessTokenFactory) {
        this._accessTokenFactory = options.accessTokenFactory
      }
      return this
    }

    withAutomaticReconnect() {
      return this
    }

    configureLogging() {
      return this
    }

    build() {
      const factory = this._accessTokenFactory
      const conn = {
        on: vi.fn(),
        url: this._url,
        state: 'Disconnected',
        connectionId: null as string | null,
        accessTokenFactory: factory,
        start: vi.fn().mockResolvedValue(undefined),
        stop: vi.fn().mockResolvedValue(undefined),
        invoke: vi.fn().mockResolvedValue(undefined),
        onreconnecting: vi.fn(),
        onreconnected: vi.fn(),
        onclose: vi.fn(),
        stream: (...args: unknown[]) => {
          ;(globalThis as Record<string, unknown>).__lastStreamArgs = args
          return {
            subscribe: (observer: unknown) => {
              ;(globalThis as Record<string, unknown>).__lastStreamObserver = observer
              return { dispose: () => {} }
            },
          }
        },
      }
      ;(globalThis as Record<string, unknown>).__lastSignalRConn = conn
      const built = ((globalThis as Record<string, unknown>).__signalRConns ?? []) as unknown[]
      built.push(conn)
      ;(globalThis as Record<string, unknown>).__signalRConns = built
      return conn
    }
  }

  return {
    HubConnectionBuilder: MockHubConnectionBuilder,
    HubConnectionState: {
      Disconnected: 'Disconnected',
      Connecting: 'Connecting',
      Connected: 'Connected',
      Disconnecting: 'Disconnecting',
      Reconnecting: 'Reconnecting',
    },
    LogLevel: { Trace: 0, Debug: 1, Information: 2, Warning: 3, Error: 4, Critical: 5, None: 6 },
    HttpTransportType: { None: 0, WebSockets: 1, ServerSentEvents: 2, LongPolling: 4 },
  }
})

function isUsableStorage(value: unknown): value is Storage {
  return (
    typeof value === 'object' &&
    value !== null &&
    typeof (value as Storage).getItem === 'function' &&
    typeof (value as Storage).setItem === 'function' &&
    typeof (value as Storage).clear === 'function'
  )
}

function createMemoryStorage(): Storage {
  const entries = new Map<string, string>()
  return {
    get length() {
      return entries.size
    },
    key: (index: number) => [...entries.keys()][index] ?? null,
    getItem: (key: string) => entries.get(String(key)) ?? null,
    setItem: (key: string, value: string) => {
      entries.set(String(key), String(value))
    },
    removeItem: (key: string) => {
      entries.delete(String(key))
    },
    clear: () => {
      entries.clear()
    },
  } as Storage
}

function installWebStorage() {
  const targets = [globalThis, typeof window === 'undefined' ? undefined : window].filter(
    (target): target is typeof globalThis => target !== undefined,
  )
  for (const name of ['localStorage', 'sessionStorage'] as const) {
    let existing: unknown
    for (const target of targets) {
      let candidate: unknown
      try {
        candidate = (target as unknown as Record<string, unknown>)[name]
      } catch {
        candidate = undefined
      }
      if (isUsableStorage(candidate)) {
        existing = candidate
        break
      }
    }
    const storage = isUsableStorage(existing) ? existing : createMemoryStorage()
    for (const target of targets) {
      Object.defineProperty(target, name, {
        value: storage,
        configurable: true,
        writable: true,
        enumerable: false,
      })
    }
  }
}

installWebStorage()

const NATIVE_RELATED_TARGET = Symbol.for('reeve.test.nativeFocusEventRelatedTarget')

function installFocusEventRelatedTargetFix() {
  const prototype = FocusEvent.prototype as FocusEvent & { [NATIVE_RELATED_TARGET]?: () => EventTarget | null }
  const descriptor = Object.getOwnPropertyDescriptor(prototype, 'relatedTarget')
  const getRelatedTarget = (prototype[NATIVE_RELATED_TARGET] ??= descriptor?.get)
  if (!descriptor || !getRelatedTarget) return
  Object.defineProperty(prototype, 'relatedTarget', {
    ...descriptor,
    get(this: FocusEvent) {
      const target = getRelatedTarget.call(this) as EventTarget | null
      return target instanceof Document ? null : target
    },
  })
}

installFocusEventRelatedTargetFix()

function installRangeMeasurement() {
  if (typeof Range === 'undefined') return
  const prototype: Partial<Range> = Range.prototype
  prototype.getClientRects ??= () => [] as unknown as DOMRectList
  prototype.getBoundingClientRect ??= () => new DOMRect()
}

installRangeMeasurement()

function clearWebStorage() {
  for (const store of [globalThis.localStorage, globalThis.sessionStorage]) {
    try {
      store?.clear?.()
    } catch {
    }
  }
}

function resetWindowUrlLeftByEarlierFilesInThisWorker() {
  window.history.replaceState(null, '', '/')
}

function clearQueryClient() {
  for (const mutation of queryClient.getMutationCache().getAll()) mutation.destroy()
  queryClient.clear()
}

function flushEmotionCache() {
  let cache: EmotionCache | null = null
  function ReadCache() {
    cache = useEmotionCache()
    return null
  }
  render(createElement(ReadCache)).unmount()
  cleanup()
  if (!cache) throw new Error('No emotion cache in context: the worker would keep every file\'s styles.')
  const { sheet, inserted } = cache as EmotionCache
  sheet.flush()
  for (const name of Object.keys(inserted)) delete inserted[name]
}

afterAll(() => {
  const mocker = (globalThis as { __vitest_mocker__?: { registries?: Map<string, unknown> } }).__vitest_mocker__
  const file = expect.getState().testPath
  if (!(mocker?.registries instanceof Map) || !file) {
    throw new Error("Vitest internals changed: cannot drop the finished file's mock registry, so every file would leak.")
  }
  if (!mocker.registries.delete(file)) {
    throw new Error(`Vitest internals changed: __vitest_mocker__.registries has no entry for ${file}, so every file would leak.`)
  }
  window.stop()
  clearQueryClient()
  flushEmotionCache()
  closeAbandonedSockets()
  const handles = globalThis as Record<string, unknown>
  for (const name of ['__lastSignalRConn', '__signalRConns', '__lastStreamArgs', '__lastStreamObserver']) delete handles[name]
})

function closeAbandonedSockets() {
  type NodeSocket = { destroyed?: boolean; setNoDelay?: unknown; _handle?: { close?: () => void } | null }
  const nodeProcess = (globalThis as { process?: { _getActiveHandles?: () => NodeSocket[] } }).process
  if (typeof nodeProcess?._getActiveHandles !== 'function') {
    throw new TypeError('process._getActiveHandles is gone: abandoned sockets can no longer be closed, so every file would leak.')
  }
  for (const socket of nodeProcess._getActiveHandles()) {
    if (!socket?.destroyed || typeof socket.setNoDelay !== 'function') continue
    if (!('_handle' in socket)) throw new Error('net.Socket has no _handle: abandoned sockets can no longer be closed, so every file would leak.')
    socket._handle?.close?.()
    socket._handle = null
  }
}

beforeAll(() => server.listen({ onUnhandledFrame: 'error' }))

afterAll(() => server.close())

beforeEach(() => {
  resetDefaultHandlers()
  resetAuthStore()
  resetLeafletMockState()
  resetCameraSocketMock()
  resetCameraWebRtcMock()
  installCameraSocketMock()
  installCameraWebRtcMock()
  useDashboardStore.getState().exitEditMode()
  clearQueryClient()
  resetWorkflowEditorStoreForTests()
  clearWebStorage()
  resetWindowUrlLeftByEarlierFilesInThisWorker()
  resetViewModeStore()
})

afterEach(() => {
  cleanup()
  disposeTrackedRouters()
  server.resetHandlers()
})
