import { createMockReeve, type MockReeve } from '@reeve-iot/widget-sdk/testing'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { server } from '../../../test/server'
import { guid } from '../../../test/widgetFrame'
import { signInWith } from '../../../test/widgetWatch'
import { runtimeScope } from '../../../test/widgetRuntime'
import {
  answerCriticalConfirmation,
  registerCriticalConfirmationHost,
  useCriticalConfirmationStore,
} from '../../devices/critical/criticalConfirmation'
import {
  noteRealtimeConnected,
  noteRealtimeLost,
  noteRealtimeUpToDate,
} from '../../devices/realtimeConnectionStore'
import type { DeviceView, HistoryAnswer, Reeve, ReeveWidget, Snapshot } from '../contract/frame'
import { boundDeviceIds, frameSdkVersion } from '../frame/bindings'
import { frameHostOf } from '../frame/frameHost'
import { createFrameSession, type FrameSession } from '../frame/frameSession'
import type { FrameTheme } from '../frame/messages'
import { widgetHostFor } from '../host/widgetHost'
import { installRuntime } from './install'

const lamp = guid(1)
const heater = guid(2)
const gone = guid(3)
const stranger = guid(4)
const NOT_BOUND = 'Access denied: Device not bound to widget'
const DECLINED = 'Not sent: the critical action was not confirmed.'

const manifest = {
  minSdkVersion: '1.20.0',
  capabilities: ['realtime', 'action-execute', 'history-query'],
  dataBindings: [
    { name: 'lamp', type: 'Device' },
    { name: 'others', type: 'DeviceList' },
  ],
}
type Manifest = Omit<typeof manifest, 'minSdkVersion'> & { minSdkVersion?: string }

const config = { lamp, others: [heater, gone], title: 'Kitchen' }

function view(id: string): DeviceView {
  return {
    id,
    name: 'Lamp',
    roomId: null,
    roomName: null,
    type: 'Switch',
    availability: 'Online',
    silent: false,
    canControl: true,
    capabilities: [
      { key: 'light.isOn', kind: 'Toggle', label: 'Power', controllable: true, isCritical: id === heater },
    ],
    values: { 'light.isOn': false },
  }
}

const history: HistoryAnswer = {
  fromUtc: '2026-06-01T00:00:00Z',
  toUtc: '2026-06-02T00:00:00Z',
  telemetry: [
    {
      recordedAtUtc: '2026-06-01T10:00:00Z',
      metricName: 'sensor.power',
      unit: 'watt',
      numericValue: 12,
      textValue: null,
      boolValue: null,
    },
  ],
  stateEvents: [
    { occurredAtUtc: '2026-06-01T11:00:00Z', stateProperty: 'light.isOn', previousValue: 'false', newValue: 'true' },
  ],
}

interface Stand {
  reeve: Reeve
  sent: () => readonly unknown[]
  turnOn: () => void
  reportWithoutChange: () => void
  remove: () => void
  fail: () => void
  disconnect: () => void
  reconnect: () => void
  refuseCommands: () => void
  declining: (send: () => Promise<void>) => Promise<void>
  colorScheme: () => string
  switchTheme: (theme: FrameTheme) => void
}

const cleanups: (() => void)[] = []

function detail(id: string) {
  const { name, type, capabilities } = view(id)
  return {
    id,
    sourceId: 'source',
    deviceType: type,
    friendlyName: name,
    roomId: null,
    roomName: null,
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: {
      deviceId: id,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    availabilityDescriptor: {
      deviceType: type,
      capabilities: capabilities.map((capability) => ({ ...capability, kind: CapabilityKind.Toggle })),
    },
    canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: false } },
    isControllable: true,
    state: {},
    capabilities: [],
    recentCommands: [],
    unmappedProperties: [],
  }
}

function frameStand(declared: Manifest): Stand {
  const sent: unknown[] = []
  const removed = new Set<string>([gone])
  let failing = false
  signInWith('devices.view', 'devices.control')
  cleanups.push(registerCriticalConfirmationHost())
  server.use(
    http.get('/api/devices/bulk', ({ request }) => {
      if (failing) return HttpResponse.json({}, { status: 500 })
      const ids = new URL(request.url).searchParams.getAll('ids').flatMap((entry) => entry.split(','))
      return HttpResponse.json(ids.filter((id) => !removed.has(id)).map(detail))
    }),
    http.post('/api/devices/:id/canonical-commands/by-value', async ({ request, params }) => {
      const { values } = (await request.json()) as { values: unknown }
      sent.push({ deviceId: params.id, values })
      return HttpResponse.json({
        commandLogId: guid(500),
        deviceId: params.id,
        commandName: 'canonical',
        status: 'Pending',
        failureReason: null,
        createdAtUtc: '2026-06-01T10:00:00Z',
        completedAtUtc: null,
      })
    }),
    http.get('/api/devices/:id/history', ({ params }) =>
      HttpResponse.json({
        deviceId: params.id,
        fromUtc: history.fromUtc,
        toUtc: history.toUtc,
        telemetry: history.telemetry.map((sample) => ({ id: guid(600), quality: null, ...sample })),
        stateEvents: history.stateEvents.map((event) => ({ id: guid(700), eventSource: 'device', ...event })),
      }),
    ),
  )

  const frame = runtimeScope()
  const session: FrameSession = createFrameSession({
    widgetId: 'w1',
    sdk: frameSdkVersion(declared.minSdkVersion),
    config,
    theme: 'light',
    capabilities: declared.capabilities,
    boundDeviceIds: boundDeviceIds(declared.dataBindings, config),
    host: frameHostOf(widgetHostFor(queryClient)),
    onMissing: () => {},
    onHeight: () => {},
    onTheme: () => {},
  })
  cleanups.push(session.close)
  installRuntime(frame.scope)
  const [, , [port]] = frame.parent.postMessage.mock.calls[0] as [unknown, string, MessagePort[]]
  session.hello(port)

  const change = (changes: object) =>
    queryClient.setQueryData(queryKeys.typedDevice(lamp), (current: object | undefined) => ({ ...current, ...changes }))
  const reread = () => void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(lamp), exact: true })

  return {
    reeve: (frame.scope as unknown as { reeve: Reeve }).reeve,
    sent: () => sent,
    turnOn: () => change({ canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: true } } }),
    reportWithoutChange: () => change({ lastSeenAtUtc: '2026-06-01T10:00:00Z' }),
    remove: () => {
      removed.add(lamp)
      reread()
    },
    fail: () => {
      failing = true
      reread()
    },
    disconnect: noteRealtimeLost,
    reconnect: () => {
      noteRealtimeConnected()
      noteRealtimeUpToDate()
    },
    refuseCommands: () => {
      server.use(
        http.post('/api/devices/:id/canonical-commands/by-value', () => HttpResponse.json({}, { status: 400 })),
      )
    },
    declining: async (send) => {
      const sending = send()
      sending.catch(() => {})
      await vi.waitFor(() => expect(useCriticalConfirmationStore.getState().queue).toHaveLength(1))
      answerCriticalConfirmation(false)
      return sending
    },
    colorScheme: () => frame.documentElement.style.colorScheme,
    switchTheme: session.setTheme,
  }
}

function mockStand(declared: Manifest): Stand {
  const mock: MockReeve = createMockReeve({
    manifest: declared,
    config,
    devices: [view(lamp), view(heater)],
    history: () => history,
  })
  return {
    reeve: mock.reeve,
    sent: () => mock.commands,
    turnOn: () => mock.update(lamp, { values: { 'light.isOn': true } }),
    reportWithoutChange: () => mock.update(lamp, {}),
    remove: () => mock.remove(lamp),
    fail: () => mock.fail(lamp, 'The device could not be read'),
    disconnect: () => mock.disconnect(),
    reconnect: () => mock.reconnect(),
    refuseCommands: () => mock.failCommands('The device refused the command'),
    declining: (send) => {
      mock.confirmCritical = false
      return send()
    },
    colorScheme: () => document.documentElement.style.colorScheme,
    switchTheme: () => {},
  }
}

function watch(widget: ReeveWidget, id: string) {
  const seen: Snapshot<DeviceView>[] = []
  cleanups.push(widget.watch({ kind: 'device', id }, (snapshot) => seen.push(snapshot)))
  return seen
}

const statuses = (seen: Snapshot<DeviceView>[]) => seen.map(({ status }) => status)

const turnOn = (widget: ReeveWidget, deviceId: string) =>
  widget.act({ kind: 'deviceCommand', deviceId, values: { 'light.isOn': true } })

beforeEach(() => {
  vi.spyOn(console, 'warn').mockImplementation(() => {})
})

afterEach(() => {
  for (const cleanup of cleanups.splice(0).reverse()) cleanup()
  noteRealtimeConnected()
  noteRealtimeUpToDate()
})

describe.each([
  ['the frame', frameStand],
  ['the mock of the package', mockStand],
])('%s', (name, stand) => {
  const inFrame = name === 'the frame'

  async function connected(declared: Manifest = manifest) {
    const world = stand(declared)
    return { ...world, widget: await world.reeve.connect() }
  }

  it('connects with the settings', async () => {
    const { widget } = await connected()

    expect(widget.config).toEqual(config)
    expect(Object.keys(widget).sort()).toEqual(['act', 'config', 'log', 'query', 'watch'])
  })

  it('refuses to connect a manifest without minSdkVersion', async () => {
    const { reeve } = stand({ ...manifest, minSdkVersion: undefined })

    await expect(reeve.connect()).rejects.toThrow('Declare "minSdkVersion" in the manifest')
  })

  it('shows a device as loading, then ready, and never inside the call', async () => {
    const { widget } = await connected()

    const seen = watch(widget, lamp)
    expect(seen).toEqual([])

    await vi.waitFor(() => expect(seen).toHaveLength(2))
    expect(seen).toEqual([{ status: 'loading' }, { status: 'ready', value: view(lamp), stale: false }])
  })

  it('delivers a change of the view and of stale, and nothing for a report that changes neither', async () => {
    const world = await connected()
    const seen = watch(world.widget, lamp)
    await vi.waitFor(() => expect(seen).toHaveLength(2))

    world.reportWithoutChange()
    world.turnOn()
    await vi.waitFor(() => expect(seen).toHaveLength(3))
    world.disconnect()
    await vi.waitFor(() => expect(seen).toHaveLength(4))
    world.reconnect()
    await vi.waitFor(() => expect(seen).toHaveLength(5))

    const on = { ...view(lamp), values: { 'light.isOn': true } }
    expect(seen.slice(2)).toEqual([
      { status: 'ready', value: on, stale: false },
      { status: 'ready', value: on, stale: true },
      { status: 'ready', value: on, stale: false },
    ])
  })

  it('shows a bound device that is not there as missing', async () => {
    const { widget } = await connected()

    const seen = watch(widget, gone)

    await vi.waitFor(() => expect(statuses(seen)).toEqual(['loading', 'missing']))
  })

  it('shows a device that goes away as missing', async () => {
    const world = await connected()
    const seen = watch(world.widget, lamp)
    await vi.waitFor(() => expect(seen).toHaveLength(2))

    world.remove()

    await vi.waitFor(() => expect(statuses(seen)).toEqual(['loading', 'ready', 'missing']))
  })

  it('shows a device that cannot be read as failed, with a message', async () => {
    const world = await connected()
    const seen = watch(world.widget, lamp)
    await vi.waitFor(() => expect(seen).toHaveLength(2))

    world.fail()

    await vi.waitFor(() => expect(statuses(seen)).toEqual(['loading', 'ready', 'failed']))
    expect(seen[2]).toEqual({ status: 'failed', message: expect.stringMatching(/./) })
  })

  it('sends an accepted command and changes no value by itself', async () => {
    const world = await connected()
    const seen = watch(world.widget, lamp)
    await vi.waitFor(() => expect(seen).toHaveLength(2))

    await expect(turnOn(world.widget, lamp)).resolves.toBeUndefined()

    expect(world.sent()).toEqual([{ deviceId: lamp, values: { 'light.isOn': true } }])
    expect(seen).toHaveLength(2)
  })

  it('rejects a command that Reeve refuses', async () => {
    const world = await connected()
    world.refuseCommands()

    await expect(turnOn(world.widget, lamp)).rejects.toBeInstanceOf(Error)

    expect(world.sent()).toEqual([])
  })

  it('rejects a critical command that the resident declines', async () => {
    const world = await connected()

    await expect(world.declining(() => turnOn(world.widget, heater))).rejects.toThrow(DECLINED)

    expect(world.sent()).toEqual([])
  })

  it('answers a history question', async () => {
    const { widget } = await connected()

    await expect(widget.query({ kind: 'history', deviceId: lamp })).resolves.toEqual(history)
  })

  it('refuses a history limit that is not positive', async () => {
    const { widget } = await connected()

    await expect(widget.query({ kind: 'history', deviceId: lamp, range: { limit: 0 } })).rejects.toThrow(
      'Malformed message',
    )
  })

  it('refuses each call whose capability the manifest does not declare', async () => {
    const world = await connected({ ...manifest, capabilities: [] })

    const seen = watch(world.widget, lamp)

    await expect(turnOn(world.widget, lamp)).rejects.toThrow('Capability not declared: action-execute')
    await expect(world.widget.query({ kind: 'history', deviceId: lamp })).rejects.toThrow(
      'Capability not declared: history-query',
    )
    await vi.waitFor(() =>
      expect(seen).toEqual([{ status: 'failed', message: 'Capability not declared: realtime' }]),
    )
    expect(world.sent()).toEqual([])
  })

  it('refuses each call for a device that no binding names', async () => {
    const world = await connected()

    const seen = watch(world.widget, stranger)

    await expect(turnOn(world.widget, stranger)).rejects.toThrow(NOT_BOUND)
    await expect(world.widget.query({ kind: 'history', deviceId: stranger })).rejects.toThrow(NOT_BOUND)
    await vi.waitFor(() => expect(seen).toEqual([{ status: 'failed', message: NOT_BOUND }]))
    expect(world.sent()).toEqual([])
  })

  it(inFrame ? 'sets the colour scheme of the widget and follows a switch' : 'sets no colour scheme', async () => {
    const world = await connected()

    expect(world.colorScheme()).toBe(inFrame ? 'light' : '')
    world.switchTheme('dark')
    await vi.waitFor(() => expect(world.colorScheme()).toBe(inFrame ? 'dark' : ''))
  })
})
