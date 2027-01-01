import { describe, expect, it, vi } from 'vitest'
import type { HostDeviceView } from '../contract/refs'
import type { Snapshot } from '../contract/sdk'
import { boundDeviceIds, frameSdkVersion } from './bindings'
import { frameHostOf, type ViewerHost } from './frameHost'
import { legacyValue } from './legacyValue'
import { createMockHost, previewConfig } from './mockHost'
import { guid } from '../../../test/widgetFrame'

const bindings = [
  { name: 'lamp', type: 'Device' },
  { name: 'lamps', type: 'DeviceList' },
  { name: 'room', type: 'Room' },
]

describe('boundDeviceIds', () => {
  it('takes the device ids named by device bindings and nothing else', () => {
    const config = { lamp: guid(1), lamps: [guid(2), guid(1), 'x', 7], room: guid(3), other: guid(4) }

    expect(boundDeviceIds(bindings, config)).toEqual([guid(1), guid(2)])
  })

  it('binds no value that is not a device id, so it never becomes an API path', () => {
    const steered = '../../plugins/repositories/sync?'

    expect(boundDeviceIds(bindings, { lamp: steered, lamps: guid(1) })).toEqual([])
  })
})

describe('frameSdkVersion', () => {
  it('is read from the manifest only: absent and 1 are 1, 2 is 2, anything else is unknown', () => {
    expect(frameSdkVersion(undefined)).toBe(1)
    expect(frameSdkVersion(2)).toBe(2)
    expect(frameSdkVersion(1)).toBe(1)
    expect([0, 3, '1', '2', null].map(frameSdkVersion)).toEqual([null, null, null, null, null])
  })
})

describe('legacyValue', () => {
  const device = {
    state: { humidity: 44, 'light.isOn': 'raw', modes: ['a'], empty: null },
    canonicalState: {
      'light.isOn': { kind: 'Toggle', toggle: false },
      'light.level': { kind: 'Number', number: null },
      modes: { kind: 'TokenSet', tokens: ['b'] },
    },
  } as unknown as Parameters<typeof legacyValue>[0]

  it('prefers the canonical value and falls back to the raw state', () => {
    expect(legacyValue(device, 'light.isOn')).toBe(false)
    expect(legacyValue(device, 'humidity')).toBe(44)
    expect(legacyValue(device, 'modes')).toEqual(['a'])
  })

  it('has no value for an empty entry or for a name every object carries', () => {
    expect(['light.level', 'empty', 'constructor', '__proto__', 'toString'].map((key) => legacyValue(device, key)))
      .toEqual([undefined, undefined, undefined, undefined, undefined])
  })
})

describe('frameHostOf', () => {
  const view = {
    id: guid(1),
    name: 'Lamp',
    roomId: null,
    roomName: null,
    type: 'Light',
    availability: 'Online',
    freshness: 'fresh',
    silent: false,
    canControl: true,
    descriptor: null,
    values: { 'light.isOn': true },
    model: { sourceId: 'another-device', state: { vendor: 3 }, canonicalState: null },
  } as unknown as HostDeviceView

  function hostOf(snapshot: Snapshot<HostDeviceView>) {
    const viewer: ViewerHost = {
      watch: (_ref, listener) => {
        listener(snapshot)
        return () => {}
      },
      query: vi.fn(),
      act: vi.fn(),
    }
    return frameHostOf(viewer)
  }

  it('never passes the model of a device to a frame', () => {
    const listener = vi.fn()

    hostOf({ status: 'ready', value: view, stale: true }).watchDevice(guid(1), listener)

    const [{ value, stale }] = listener.mock.calls[0]
    expect(Object.keys(value).sort()).toEqual(
      ['availability', 'canControl', 'descriptor', 'freshness', 'id', 'name', 'roomId', 'roomName', 'silent', 'type', 'values'],
    )
    expect(stale).toBe(true)
  })

  it('adds the raw state to a value in version 1 only', () => {
    const host = hostOf({ status: 'ready', value: view, stale: false })
    const old = vi.fn()
    const current = vi.fn()
    const inherited = vi.fn()

    host.watchValue(guid(1), 'vendor', 1, old)
    host.watchValue(guid(1), 'vendor', 2, current)
    host.watchValue(guid(1), 'constructor', 2, inherited)

    expect(old.mock.calls[0][0].value).toBe(3)
    expect(current.mock.calls[0][0].value).toBeUndefined()
    expect(inherited.mock.calls[0][0].value).toBeUndefined()
  })

  it('passes a state without a value on as it is', () => {
    const listener = vi.fn()

    hostOf({ status: 'missing' }).watchValue(guid(1), 'vendor', 1, listener)

    expect(listener).toHaveBeenCalledWith({ status: 'missing' })
  })
})

describe('mock host', () => {
  const host = createMockHost({ value: (key) => `value of ${key}`, history: (key) => ({ of: key }) })

  it('answers from placeholder data and sends nothing', async () => {
    const value = vi.fn()
    const device = vi.fn()

    host.watchValue(guid(1), 'power', 1, value)
    host.watchDevice(guid(1), device)

    expect(value).toHaveBeenCalledWith({ status: 'ready', value: 'value of power', stale: false })
    expect(device.mock.calls[0][0]).toMatchObject({ status: 'ready', value: { id: guid(1) } })
    await expect(host.query({ kind: 'history', deviceId: guid(1), key: 'power' })).resolves.toEqual({ of: 'power' })
    await expect(
      host.act({ kind: 'deviceCommand', deviceId: guid(1), form: 'byValue', values: {} }),
    ).resolves.toEqual({ success: true })
  })

  it('configures a preview with the defaults and one placeholder device per device binding', () => {
    const config = previewConfig({
      configSchema: { properties: { title: { default: 'Energy' }, limit: { type: 'number' } } },
      dataBindings: bindings,
    })

    expect(config).toEqual({ title: 'Energy', lamp: guid(1), lamps: [guid(2)] })
    expect(boundDeviceIds(bindings, config)).toEqual([guid(1), guid(2)])
    expect(previewConfig({ dataBindings: [] })).toEqual({})
  })
})
