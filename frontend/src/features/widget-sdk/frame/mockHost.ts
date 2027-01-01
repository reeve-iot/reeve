import type { DeviceView } from '../contract/refs'
import type { FrameBinding } from './bindings'
import type { FrameHost } from './frameHost'

export interface MockData {
  value: (key: string) => unknown
  history: (key: string) => unknown
}

export interface PreviewManifest {
  configSchema?: unknown
  dataBindings: readonly FrameBinding[]
}

function placeholderDevice(id: string): DeviceView {
  return {
    id,
    name: 'Placeholder device',
    roomId: null,
    roomName: null,
    type: 'Unknown',
    availability: 'Online',
    freshness: 'fresh',
    silent: false,
    canControl: true,
    descriptor: null,
    values: {},
  }
}

export function createMockHost(data: MockData): FrameHost {
  return {
    watchDevice: (id, listener) => {
      listener({ status: 'ready', value: placeholderDevice(id), stale: false })
      return () => {}
    },
    watchValue: (_id, key, _sdk, listener) => {
      listener({ status: 'ready', value: data.value(key), stale: false })
      return () => {}
    },
    query: async (question) => data.history(question.key),
    act: async () => ({ success: true }),
  }
}

function defaultsOf(configSchema: unknown): Record<string, unknown> {
  const properties = (configSchema as { properties?: Record<string, unknown> } | null | undefined)?.properties
  return Object.fromEntries(
    Object.entries(properties ?? {}).flatMap(([name, property]) => {
      const value = (property as { default?: unknown } | null)?.default
      return value === undefined ? [] : [[name, value]]
    }),
  )
}

function placeholderId(index: number): string {
  return `00000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`
}

export function previewConfig({ configSchema, dataBindings }: PreviewManifest): Record<string, unknown> {
  const bindings = dataBindings.flatMap((binding, index): [string, unknown][] => {
    switch (binding.type) {
      case 'Device':
        return [[binding.name, placeholderId(index)]]
      case 'DeviceList':
        return [[binding.name, [placeholderId(index)]]]
      default:
        return []
    }
  })
  return { ...defaultsOf(configSchema), ...Object.fromEntries(bindings) }
}
