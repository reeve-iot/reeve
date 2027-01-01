import { describe, expect, it, vi } from 'vitest'
import {
  canonicalCapabilityCatalog,
  type CanonicalCapabilityDescriptor,
} from '../../../contracts/generated/canonicalDevices'
import type { DeviceView, Snapshot } from '../contract/frame'
import type { HostDeviceView } from '../contract/refs'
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
  it('is version 2 for a manifest that names a minimum SDK and version 1 for one that does not', () => {
    expect(frameSdkVersion(undefined)).toBe(1)
    expect(frameSdkVersion('1.20.0')).toBe(2)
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
    silenceKnown: true,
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
      ['availability', 'canControl', 'capabilities', 'id', 'name', 'roomId', 'roomName', 'silent', 'type', 'values'],
    )
    expect(stale).toBe(true)
  })

  it('adds the raw state to a watched value, and nothing inherited', () => {
    const host = hostOf({ status: 'ready', value: view, stale: false })
    const raw = vi.fn()
    const inherited = vi.fn()

    host.watchValue(guid(1), 'vendor', raw)
    host.watchValue(guid(1), 'constructor', inherited)

    expect(raw.mock.calls[0][0].value).toBe(3)
    expect(inherited.mock.calls[0][0].value).toBeUndefined()
  })

  it('passes a state without a value on as it is', () => {
    const listener = vi.fn()

    hostOf({ status: 'missing' }).watchValue(guid(1), 'vendor', listener)

    expect(listener).toHaveBeenCalledWith({ status: 'missing' })
  })
})

describe('mock host', () => {
  const answered = (key: string) => ({
    fromUtc: `from ${key}`,
    toUtc: `to ${key}`,
    telemetry: [],
    stateEvents: [],
  })
  const host = createMockHost({ value: (key) => `value of ${key}`, history: answered })

  it('answers from placeholder data and sends nothing', async () => {
    const value = vi.fn()
    const device = vi.fn()

    host.watchValue(guid(1), 'power', value)
    host.watchDevice(guid(1), device)

    expect(value).toHaveBeenCalledWith({ status: 'ready', value: 'value of power', stale: false })
    expect(device.mock.calls[0][0]).toMatchObject({ status: 'ready', value: { id: guid(1) } })
    await expect(host.query({ kind: 'history', deviceId: guid(1), key: 'power' })).resolves.toEqual(answered('power'))
    await expect(
      host.act({ kind: 'deviceCommand', deviceId: guid(1), form: 'byValue', values: {} }),
    ).resolves.toEqual({ success: true })
  })

  function placeholder() {
    const device = vi.fn()
    host.watchDevice(guid(1), device)
    const [{ value }] = device.mock.calls[0] as [Extract<Snapshot<DeviceView>, { status: 'ready' }>]
    return value
  }

  function keyed(key: string): unknown {
    const value = vi.fn()
    host.watchValue(guid(1), key, value)
    return value.mock.calls[0][0].value
  }

  it('gives the placeholder device every catalogue capability with a value it allows', () => {
    const { capabilities, values } = placeholder()
    const catalogue: CanonicalCapabilityDescriptor[] = Object.values(canonicalCapabilityCatalog).flat()

    expect(capabilities.map(({ key, kind }) => [key, kind])).toEqual(catalogue.map(({ key, kind }) => [key, kind]))
    for (const { key, kind, min, max, allowedTokens, isCommand } of catalogue) {
      const value = values[key]
      if (isCommand || kind === 'TokenSet' || kind === 'Channel') expect(value, key).toBeUndefined()
      else if (kind === 'Number') {
        expect(value, key).toBeGreaterThanOrEqual(min ?? -Infinity)
        expect(value, key).toBeLessThanOrEqual(max ?? Infinity)
      } else if (kind === 'Enum') expect(allowedTokens, key).toContain(value)
      else if (kind === 'Toggle') expect(value, key).toBeTypeOf('boolean')
      else if (kind === 'Color') expect(value, key).toEqual({ red: 255, green: 180, blue: 80 })
      else expect(value, key).toBeTypeOf('string')
    }
  })

  it('raises no alarm with the values of the placeholder device', () => {
    const { values } = placeholder()

    expect(values).toMatchObject({
      'sensor.carbonMonoxide': 0,
      'smokecodetector.coPpm': 0,
      'gasdetector.gasConcentration': 0,
      'appliance.error': '',
      'evcharger.fault': '',
    })
  })

  it('values each channel of the placeholder device, and a version 1 watch reads the same', () => {
    const { capabilities, values } = placeholder()

    const channels = capabilities.find(({ key }) => key === 'switch.channels')?.channels
    expect(channels?.map(({ number }) => number)).toEqual([1, 2])
    expect(values['switch.channels[2].isOn']).toBeTypeOf('boolean')
    expect(values['outlet.channels[1].brightness']).toBeTypeOf('number')
    for (const [key, value] of Object.entries(values)) expect(keyed(key), key).toEqual(value)
    expect(keyed('vendor_key')).toBe('value of vendor_key')
    expect(keyed('constructor')).toBe('value of constructor')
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
