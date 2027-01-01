import { QueryClient } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { server } from '../../../test/server'
import { observerCount, signInWith } from '../../../test/widgetWatch'
import { runtimeScope } from '../../../test/widgetRuntime'
import {
  answerCriticalConfirmation,
  registerCriticalConfirmationHost,
  useCriticalConfirmationStore,
} from '../../devices/critical/criticalConfirmation'
import { widgetHostFor } from '../host/widgetHost'
import { frameHostOf } from '../frame/frameHost'
import { createFrameSession, type FrameSession } from '../frame/frameSession'
import type { FrameCapability, FrameSdkVersion, FrameTheme, HostMessage } from '../frame/messages'
import { installRuntime } from './install'
import type { Reeve, Snapshot, DeviceView } from '../contract/frame'
import type { legacyApi } from './legacyApi'

const lamp = '00000000-0000-4000-8000-000000000001'
const heater = '00000000-0000-4000-8000-000000000002'
const stranger = '00000000-0000-4000-8000-000000000003'

function detail(id: string, extra: Record<string, unknown> = {}) {
  return {
    id,
    sourceId: 'source',
    deviceType: 'Switch',
    friendlyName: 'Lamp',
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: {
      deviceType: 'Switch',
      capabilities: [
        { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power', isCritical: id === heater },
      ],
    },
    canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: false }, 'light.brightness': { kind: 'Number', number: null } },
    isControllable: true,
    state: { humidity: 44, 'light.isOn': 'raw' },
    capabilities: [],
    recentCommands: [],
    unmappedProperties: [],
    ...extra,
  }
}

const commandResponse = {
  commandLogId: '00000000-0000-4000-8000-000000000500',
  deviceId: lamp,
  commandName: 'canonical',
  status: 'Pending',
  failureReason: null,
  createdAtUtc: '2026-05-21T10:00:00Z',
  completedAtUtc: null,
}

let commands: unknown[] = []
let histories: URL[] = []
let historyFails = false
let releaseDialog = () => {}
let sessions: FrameSession[] = []
let log: ReturnType<typeof vi.spyOn>
let warn: ReturnType<typeof vi.spyOn>

beforeEach(() => {
  commands = []
  histories = []
  historyFails = false
  signInWith('devices.view', 'devices.control')
  releaseDialog = registerCriticalConfirmationHost()
  log = vi.spyOn(console, 'log').mockImplementation(() => {})
  warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
  server.use(
    http.get('/api/devices/bulk', ({ request }) => {
      const ids = new URL(request.url).searchParams.getAll('ids').flatMap((entry) => entry.split(','))
      return HttpResponse.json(ids.filter((id) => id !== stranger).map((id) => detail(id)))
    }),
    http.post('/api/devices/:id/canonical-commands/by-value', async ({ request }) => {
      commands.push(await request.json())
      return HttpResponse.json(commandResponse)
    }),
    http.get('/api/devices/:id/history', ({ request }) => {
      histories.push(new URL(request.url))
      if (historyFails) return HttpResponse.json({ title: 'History is not available' }, { status: 400 })
      return HttpResponse.json({
        deviceId: lamp,
        fromUtc: '2026-06-01T00:00:00Z',
        toUtc: '2026-06-02T00:00:00Z',
        telemetry: [],
        stateEvents: [],
      })
    }),
  )
})

afterEach(() => {
  for (const session of sessions) session.close()
  sessions = []
  releaseDialog()
  vi.useRealTimers()
})

interface Options {
  sdk?: FrameSdkVersion
  config?: Record<string, unknown>
  capabilities?: FrameCapability[]
  bound?: string[]
  theme?: FrameTheme
  client?: QueryClient
  held?: boolean
}

function start(options: Options = {}) {
  const {
    sdk = 1,
    config = { lamp, title: 'Kitchen' },
    capabilities = [],
    bound = [lamp, heater, stranger],
    theme = 'light',
    client = queryClient,
    held = false,
  } = options
  const frame = runtimeScope()
  const host = frameHostOf(widgetHostFor(client))
  const watchValue = vi.spyOn(host, 'watchValue')
  const onHeight = vi.fn()
  const session = createFrameSession({
    widgetId: 'w1',
    sdk,
    config,
    theme,
    capabilities,
    boundDeviceIds: bound,
    host,
    onMissing: () => {},
    onHeight,
    onTheme: () => {},
  })
  sessions.push(session)
  const received: HostMessage[] = []
  const welcome = () => {
    const [, , [port]] = frame.parent.postMessage.mock.calls[0] as [unknown, string, MessagePort[]]
    const post = port.postMessage.bind(port)
    vi.spyOn(port, 'postMessage').mockImplementation((data: HostMessage) => {
      received.push(data)
      post(data)
    })
    session.hello(port)
  }
  installRuntime(frame.scope)
  if (!held) welcome()
  const scope = frame.scope as unknown as {
    ReeveWidgetSDK: ReturnType<typeof legacyApi>
    reeve: Reeve
  }
  return { ...frame, sdk: scope.ReeveWidgetSDK, reeve: scope.reeve, session, welcome, watchValue, onHeight, received }
}

async function settled(frame: ReturnType<typeof start>) {
  await frame.sdk.callAction(stranger + 'x', 'probe').catch(() => {})
}

const patch = (toggle: boolean) =>
  queryClient.setQueryData(queryKeys.typedDevice(lamp), (current: ReturnType<typeof detail> | undefined) =>
    current
      ? { ...current, canonicalState: { ...current.canonicalState, 'light.isOn': { kind: 'Toggle', toggle } } }
      : current,
  )

const report = (changes: Record<string, unknown>) =>
  queryClient.setQueryData(queryKeys.typedDevice(lamp), (current: object | undefined) => ({ ...current, ...changes }))

const queue = () => useCriticalConfirmationStore.getState().queue

describe('the runtime', () => {
  it('says hello to its parent at once, to the origin of its own address, with a port', () => {
    const { parent } = start({ held: true })

    expect(parent.postMessage).toHaveBeenCalledExactlyOnceWith({ type: 'reeve:hello' }, 'https://reeve.test', [
      expect.anything(),
    ])
  })

  it('takes the configuration only from its port, never from a window message', async () => {
    const frame = start({ held: true })
    const onConfig = vi.fn()
    frame.sdk.onConfig(onConfig)
    const channel = new MessageChannel()

    frame.emit('message', {
      source: frame.parent,
      data: { type: 'reeve:welcome', sdk: 1, config: { title: 'forged' } },
      ports: [channel.port1],
    })
    frame.welcome()

    await vi.waitFor(() => expect(onConfig).toHaveBeenCalled())
    expect(onConfig).toHaveBeenCalledExactlyOnceWith({ lamp, title: 'Kitchen' })
    channel.port1.close()
    channel.port2.close()
  })

  it('reports the height of its body to the host', async () => {
    const frame = start()

    frame.resize(120)
    await settled(frame)

    expect(frame.observe).toHaveBeenCalledWith(frame.body)
    expect(frame.onHeight).toHaveBeenCalledWith(120)
  })
})

describe('onConfig', () => {
  it('delivers the configuration later, never inside the call', async () => {
    const frame = start()
    await settled(frame)
    const onConfig = vi.fn()

    frame.sdk.onConfig(onConfig)
    expect(onConfig).not.toHaveBeenCalled()

    await vi.waitFor(() => expect(onConfig).toHaveBeenCalledExactlyOnceWith({ lamp, title: 'Kitchen' }))
  })

  it('replaces the callback on a second call and delivers again', async () => {
    const frame = start({ held: true })
    const first = vi.fn()
    const second = vi.fn()
    frame.sdk.onConfig(first)
    frame.sdk.onConfig(second)
    frame.welcome()
    await settled(frame)

    expect(first).not.toHaveBeenCalled()
    expect(second).toHaveBeenCalledTimes(2)

    const third = vi.fn()
    frame.sdk.onConfig(third)
    await vi.waitFor(() => expect(third).toHaveBeenCalledTimes(1))
    expect(second).toHaveBeenCalledTimes(2)
  })
})

describe('calls made before the host answered', () => {
  it('wait for the welcome and are then served in order', async () => {
    const frame = start({ held: true })
    const value = vi.fn()
    frame.sdk.subscribe(lamp, 'light.isOn', value)
    const sent = frame.sdk.callAction(lamp, 'light.isOn', true)
    const history = frame.sdk.queryHistory(lamp, 'sensor.power')
    frame.sdk.log('warn', 'early')
    expect(frame.watchValue).not.toHaveBeenCalled()
    expect(commands).toEqual([])

    frame.welcome()

    await expect(sent).resolves.toEqual(commandResponse)
    await expect(history).resolves.toMatchObject({ telemetry: [] })
    await vi.waitFor(() => expect(value).toHaveBeenCalledWith(false))
    expect(log).toHaveBeenCalledWith('[Widget:%s] %s:', 'w1', 'warn', 'early')
  })
})

describe('subscribe', () => {
  it('reads the device, delivers its value and then each change of it', async () => {
    const bulk = vi.spyOn(apiClient.devices, 'getTypedDevicesBulk')
    const frame = start()
    const value = vi.fn()

    frame.sdk.subscribe(lamp, 'light.isOn', value)
    await vi.waitFor(() => expect(value).toHaveBeenCalledWith(false))
    expect(bulk).toHaveBeenCalledWith([lamp])

    patch(true)
    await vi.waitFor(() => expect(value).toHaveBeenCalledWith(true))

    expect(value.mock.calls).toEqual([[false], [true]])
  })

  it.each([
    ['the time of its last report', { lastSeenAtUtc: '2026-06-01T10:00:00Z' }],
    ['another of its values', { state: { humidity: 45 } }],
    ['its name', { friendlyName: 'Renamed' }],
    ['the status of a command', { recentCommands: [{ ...commandResponse, status: 'Failed' }] }],
  ])('delivers an unchanged value again when the device reports %s', async (_name, changes) => {
    const frame = start()
    const value = vi.fn()
    frame.sdk.subscribe(lamp, 'light.isOn', value)
    await vi.waitFor(() => expect(value).toHaveBeenCalledTimes(1))

    report(changes)

    await vi.waitFor(() => expect(value.mock.calls).toEqual([[false], [false]]))
  })

  it.each([
    [
      'was rejected',
      async (frame: ReturnType<typeof start>) => {
        server.use(http.post('/api/devices/:id/canonical-commands/by-value', () => HttpResponse.json({}, { status: 400 })))
        await expect(frame.sdk.callAction(lamp, 'light.isOn', true)).rejects.toBeDefined()
      },
    ],
    [
      'was accepted but never carried out',
      async (frame: ReturnType<typeof start>) => {
        await expect(frame.sdk.callAction(lamp, 'light.isOn', true)).resolves.toEqual(commandResponse)
      },
    ],
  ])('puts a control back with the next report after a command %s', async (_name, command) => {
    const frame = start()
    let shown: unknown
    frame.sdk.subscribe(lamp, 'light.isOn', (value) => {
      shown = value
    })
    await vi.waitFor(() => expect(shown).toBe(false))
    shown = true
    await command(frame)

    report({ lastSeenAtUtc: '2026-06-01T10:00:00Z' })

    await vi.waitFor(() => expect(shown).toBe(false))
  })

  it('gives a second callback for the same value the last one at once, over one watch', async () => {
    const frame = start()
    const first = vi.fn()
    const second = vi.fn()
    frame.sdk.subscribe(lamp, 'light.isOn', first)
    await vi.waitFor(() => expect(first).toHaveBeenCalledWith(false))

    frame.sdk.subscribe(lamp, 'light.isOn', second)
    await vi.waitFor(() => expect(second).toHaveBeenCalledWith(false))
    patch(true)
    await vi.waitFor(() => expect(second).toHaveBeenCalledWith(true))

    expect(first.mock.calls).toEqual([[false], [true]])
    expect(second.mock.calls).toEqual([[false], [true]])
    expect(frame.watchValue).toHaveBeenCalledTimes(1)
  })

  it.each([
    ['light.isOn', false],
    ['humidity', 44],
    ['light.brightness', undefined],
    ['nothing', undefined],
    ['constructor', undefined],
  ])('delivers %s as the canonical value, else the raw one', async (key, expected) => {
    const frame = start()
    const value = vi.fn()

    frame.sdk.subscribe(lamp, key, value)

    await vi.waitFor(() => expect(value).toHaveBeenCalledExactlyOnceWith(expected))
  })

  it('stays silent for a device that is not bound, and the host says so', async () => {
    const frame = start({ bound: [lamp] })
    const value = vi.fn()

    frame.sdk.subscribe(heater, 'light.isOn', value)
    await settled(frame)
    await settled(frame)

    expect(value).not.toHaveBeenCalled()
    expect(frame.watchValue).not.toHaveBeenCalled()
    expect(warn).toHaveBeenCalledWith(
      '[Widget:%s] Subscription denied: Device %s is not bound to this widget.',
      'w1',
      heater,
    )
  })

  it.each([
    ['removed', () => HttpResponse.json([])],
    ['forbidden', () => HttpResponse.json({}, { status: 403 })],
  ])('delivers nothing for a %s device', async (_name, answer) => {
    server.use(http.get('/api/devices/bulk', answer))
    const frame = start()
    const value = vi.fn()

    frame.sdk.subscribe(lamp, 'light.isOn', value)
    await vi.waitFor(() => expect(queryClient.getQueryState(queryKeys.typedDevice(lamp))?.status).toBe('error'))
    await settled(frame)

    expect(value).not.toHaveBeenCalled()
  })

  it('keeps delivering past the garbage-collection time and releases the device once closed', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 60_000 } } })
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockResolvedValue([detail(lamp)] as never)
    vi.useFakeTimers()
    const frame = start({ client })
    const value = vi.fn()
    frame.sdk.subscribe(lamp, 'light.isOn', value)
    await vi.waitFor(() => expect(value).toHaveBeenCalledWith(false))

    await vi.advanceTimersByTimeAsync(120_000)
    client.setQueryData(queryKeys.typedDevice(lamp), detail(lamp, {
      canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: true } },
    }) as never)
    await vi.waitFor(() => expect(value).toHaveBeenCalledWith(true))

    frame.session.close()
    await vi.advanceTimersByTimeAsync(120_000)
    expect(client.getQueryCache().find({ queryKey: queryKeys.typedDevice(lamp), exact: true })).toBeUndefined()
  })

  it('reads no bound device that the widget does not watch', async () => {
    const bulk = vi.spyOn(apiClient.devices, 'getTypedDevicesBulk')
    const frame = start()
    frame.sdk.onConfig(() => {})
    await settled(frame)

    expect(bulk).not.toHaveBeenCalled()
    expect(observerCount(queryKeys.typedDevice(lamp))).toBe(0)
  })
})

describe('callAction', () => {
  it.each([
    [
      'an object as the whole value map',
      ['light.brightness', { 'light.brightness': 60, 'light.transition': 2 }],
      { 'light.brightness': 60, 'light.transition': 2 },
    ],
    ['a scalar under the action key', ['cover.state', 'open'], { 'cover.state': 'open' }],
    ['a list under the action key', ['modes', ['a']], { modes: ['a'] }],
    ['false under the action key', ['light.isOn', false], { 'light.isOn': false }],
    ['nothing as a bare actuation', ['light.isOn'], { 'light.isOn': true }],
    ['null as a bare actuation', ['light.isOn', null], { 'light.isOn': true }],
    ['an empty object as a bare actuation', ['light.isOn', {}], { 'light.isOn': true }],
  ])('writes %s and resolves with the response', async (_name, call, values) => {
    const frame = start()
    const [action, params] = call as [string, unknown]

    await expect(frame.sdk.callAction(lamp, action, params)).resolves.toEqual(commandResponse)

    expect(commands).toEqual([{ values }])
  })

  it('waits for the confirmation of a critical write', async () => {
    const frame = start()

    const sent = frame.sdk.callAction(heater, 'light.isOn', true)
    await vi.waitFor(() => expect(queue()).toHaveLength(1))
    expect(commands).toEqual([])
    answerCriticalConfirmation(true)

    await expect(sent).resolves.toMatchObject({ status: 'Pending' })
    expect(commands).toEqual([{ values: { 'light.isOn': true } }])
  })

  it('rejects a declined write with a text and sends nothing', async () => {
    const frame = start()

    const sent = frame.sdk.callAction(heater, 'light.isOn', true)
    const outcome = sent.catch((reason: unknown) => reason)
    await vi.waitFor(() => expect(queue()).toHaveLength(1))
    answerCriticalConfirmation(false)

    await expect(outcome).resolves.toBe('Not sent: the critical action was not confirmed.')
    expect(commands).toEqual([])
  })

  it.each([
    ['callAction', (frame: ReturnType<typeof start>) => frame.sdk.callAction(heater, 'light.isOn', true)],
    ['queryHistory', (frame: ReturnType<typeof start>) => frame.sdk.queryHistory(heater, 'sensor.power')],
  ])('rejects %s of a device that is not bound with a text', async (_name, call) => {
    const frame = start({ bound: [lamp] })

    await expect(call(frame)).rejects.toBe('Access denied: Device not bound to widget')

    expect(commands).toEqual([])
    expect(histories).toEqual([])
  })

  it('rejects a value that cannot cross the port with a text', async () => {
    const frame = start()

    const outcome = await frame.sdk.callAction(lamp, 'light.isOn', { on: () => {} }).catch((reason: unknown) => reason)

    expect(typeof outcome).toBe('string')
    expect(commands).toEqual([])
  })
})

describe('queryHistory', () => {
  const from = '2026-06-01T00:00:00Z'
  const to = '2026-06-02T00:00:00Z'

  it.each([
    ['a whole window', { fromUtc: from, toUtc: to, limit: 50 }, { fromUtc: from, toUtc: to, limit: '50' }],
    ['unknown fields left out', { limit: 5, step: 2 }, { limit: '5' }],
    ['no range', undefined, {}],
    ['a range that is no object', 'today', {}],
    ['times that are no text', { fromUtc: 123, toUtc: {} }, {}],
    ['a limit that is not a number', { limit: NaN }, {}],
    ['an infinite limit', { limit: Infinity }, {}],
    ['a fraction as limit', { limit: 3.7 }, {}],
    ['a negative limit', { limit: -5 }, {}],
    ['a zero limit', { limit: 0 }, {}],
  ])('asks for %s', async (_name, range, expected) => {
    const frame = start()

    await expect(frame.sdk.queryHistory(lamp, 'sensor.power', range)).resolves.toMatchObject({ telemetry: [] })

    expect(Object.fromEntries(histories[0].searchParams)).toEqual({ metricName: 'sensor.power', ...expected })
  })

  it.each([[undefined], [null]])('asks for every metric when the capability is %s', async (capability) => {
    const frame = start()

    await expect(frame.sdk.queryHistory(lamp, capability as unknown as string)).resolves.toMatchObject({ telemetry: [] })

    expect(Object.fromEntries(histories[0].searchParams)).toEqual({})
  })

  it('rejects a failed read with a text after one request', async () => {
    historyFails = true
    const client = new QueryClient({ defaultOptions: { queries: { retry: 1, retryDelay: 0 } } })
    const frame = start({ client })

    const outcome = await frame.sdk.queryHistory(lamp, 'sensor.power').catch((reason: unknown) => reason)

    expect(typeof outcome).toBe('string')
    expect(histories).toHaveLength(1)
  })
})

describe('log', () => {
  it.each([
    ['debug', 'debug'],
    ['error', 'error'],
    ['warning', 'info'],
    [undefined, 'info'],
  ])('writes level %s as %s with the words as arguments', async (level, written) => {
    const frame = start()

    frame.sdk.log(level as string, '%s %o')
    await settled(frame)

    expect(log).toHaveBeenCalledWith('[Widget:%s] %s:', 'w1', written, '%s %o')
  })

  it('does not throw for a message that cannot cross the port', async () => {
    const frame = start()

    frame.sdk.log('info', () => {})
    await settled(frame)

    expect(warn).toHaveBeenCalled()
  })
})

describe('what crosses into the frame', () => {
  it('never carries the token or a device that is not bound', async () => {
    localStorage.setItem('accessToken', 'the-token-of-the-resident')
    const frame = start({ bound: [lamp], config: { lamp } })
    const onConfig = vi.fn()
    const value = vi.fn()
    frame.sdk.onConfig(onConfig)
    frame.sdk.subscribe(lamp, 'light.isOn', value)
    frame.sdk.subscribe(heater, 'light.isOn', value)
    await expect(frame.sdk.callAction(heater, 'light.isOn')).rejects.toBeDefined()
    await vi.waitFor(() => expect(value).toHaveBeenCalled())

    const said = JSON.stringify([onConfig.mock.calls, frame.received])
    expect(said).not.toContain('the-token-of-the-resident')
    expect(said).not.toContain(heater)
    expect(said).not.toContain('source')
  })
})

describe('the two versions', () => {
  it('refuses window.reeve in a version 1 session', async () => {
    const frame = start({ sdk: 1 })

    await expect(frame.reeve.connect()).rejects.toThrow('Declare "minSdkVersion" in the manifest')
  })

  it('refuses the calls of version 1 in a version 2 session', async () => {
    const frame = start({ sdk: 2, capabilities: ['realtime', 'action-execute', 'history-query'] })
    const onConfig = vi.fn()
    const value = vi.fn()
    frame.sdk.onConfig(onConfig)
    frame.sdk.subscribe(lamp, 'light.isOn', value)
    frame.sdk.log('info', 'old')
    const refusal = 'This widget declares "minSdkVersion" in the manifest: use window.reeve.connect()'

    await expect(frame.sdk.callAction(lamp, 'light.isOn')).rejects.toThrow(refusal)
    await expect(frame.sdk.queryHistory(lamp, 'sensor.power')).rejects.toThrow(refusal)
    await frame.reeve.connect()

    expect(onConfig).not.toHaveBeenCalled()
    expect(value).not.toHaveBeenCalled()
    expect(frame.watchValue).not.toHaveBeenCalled()
    expect(log).not.toHaveBeenCalled()
    expect(warn).toHaveBeenCalledWith(refusal)
    expect(commands).toEqual([])
  })

  it('serves window.reeve in a version 2 session', async () => {
    const frame = start({ sdk: 2, capabilities: ['realtime', 'action-execute', 'history-query'] })
    const sdk = await frame.reeve.connect()
    const seen = vi.fn()

    const stop = sdk.watch({ kind: 'device', id: lamp }, seen)
    await vi.waitFor(() =>
      expect(seen).toHaveBeenLastCalledWith(
        expect.objectContaining({ status: 'ready', value: expect.objectContaining({ values: { 'light.isOn': false } }) }),
      ),
    )
    const sent = await sdk.act({ kind: 'deviceCommand', deviceId: lamp, values: { 'light.isOn': true } })
    await sdk.query({ kind: 'history', deviceId: lamp, key: 'sensor.power' })
    sdk.log('debug', 'new')
    stop()
    stop()
    await sdk.query({ kind: 'history', deviceId: lamp, key: 'sensor.power' })

    expect(sdk.config).toEqual({ lamp, title: 'Kitchen' })
    expect(sent).toBeUndefined()
    expect(commands).toEqual([{ values: { 'light.isOn': true } }])
    expect(log).toHaveBeenCalledWith('[Widget:%s] %s:', 'w1', 'debug', 'new')
    expect(observerCount(queryKeys.typedDevice(lamp))).toBe(0)
  })

  it.each(['light', 'dark'] as const)('shows a version 2 widget in the %s theme by the time it is connected', async (theme) => {
    const frame = start({ sdk: 2, theme })

    await frame.reeve.connect()

    expect(frame.documentElement.style.colorScheme).toBe(theme)
  })

  it('follows a change of the theme and tells the widget nothing of it', async () => {
    const frame = start({ sdk: 2, theme: 'light', capabilities: ['realtime'] })
    const sdk = await frame.reeve.connect()
    const seen = vi.fn()
    sdk.watch({ kind: 'device', id: lamp }, seen)
    await vi.waitFor(() => expect(seen).toHaveBeenLastCalledWith(expect.objectContaining({ status: 'ready' })))
    const before = seen.mock.calls.length

    frame.session.setTheme('dark')

    await vi.waitFor(() => expect(frame.documentElement.style.colorScheme).toBe('dark'))
    expect(seen).toHaveBeenCalledTimes(before)
    expect(JSON.stringify(Object.keys(sdk))).not.toMatch(/theme/i)
  })

  it('leaves the colour scheme of a version 1 widget alone', async () => {
    const frame = start({ sdk: 1, theme: 'dark' })
    const onConfig = vi.fn()
    frame.sdk.onConfig(onConfig)
    await vi.waitFor(() => expect(onConfig).toHaveBeenCalled())

    frame.session.setTheme('light')
    await settled(frame)

    expect(frame.documentElement.getAttribute('style')).toBeNull()
    expect(frame.documentElement.style.colorScheme).toBeFalsy()
  })

  it('tells a version 2 widget why it was refused', async () => {
    const frame = start({ sdk: 2, capabilities: ['realtime'], bound: [lamp] })
    const sdk = await frame.reeve.connect()
    const seen = vi.fn()

    sdk.watch({ kind: 'device', id: heater }, seen)
    await expect(
      sdk.act({ kind: 'deviceCommand', deviceId: lamp, values: {} }),
    ).rejects.toThrow('Capability not declared: action-execute')
    await expect(sdk.query({ kind: 'history', deviceId: lamp, key: 'k' })).rejects.toThrow(
      'Capability not declared: history-query',
    )

    expect(seen).toHaveBeenCalledExactlyOnceWith({ status: 'failed', message: 'Access denied: Device not bound to widget' })
    expect(commands).toEqual([])
    expect(histories).toEqual([])
  })

  it('gives a version 2 widget a view it can command a channel from', async () => {
    const outlet = detail(lamp, {
      availability: 'Orphaned',
      availabilityDescriptor: {
        deviceType: 'Outlet',
        capabilities: [
          {
            key: 'outlet.channels',
            kind: CapabilityKind.Channel,
            controllable: true,
            label: 'Channels',
            isCritical: false,
            channels: [
              { number: 1, sourceId: 'source-a', label: 'Left', controllable: true },
              { number: 2, sourceId: 'source-b', label: 'Right', controllable: true },
            ],
          },
        ],
      },
      canonicalState: {
        'outlet.channels[1].isOn': { kind: 'Toggle', toggle: false },
        'outlet.channels[2].isOn': { kind: 'Toggle', toggle: true },
      },
    })
    server.use(http.get('/api/devices/bulk', () => HttpResponse.json([outlet])))
    const frame = start({ sdk: 2, capabilities: ['realtime', 'action-execute'] })
    const sdk = await frame.reeve.connect()
    const seen: Snapshot<DeviceView>[] = []

    sdk.watch({ kind: 'device', id: lamp }, (snapshot) => seen.push(snapshot))
    const view = await vi.waitFor(() => {
      const last = seen.at(-1)
      if (last?.status !== 'ready') throw new Error('No view yet')
      return last.value
    })
    const [{ channels }] = view.capabilities
    await sdk.act({
      kind: 'deviceCommand',
      deviceId: view.id,
      values: { [`outlet.channels[${channels![1].number}].isOn`]: false },
    })

    expect(view.availability).toBe('Offline')
    expect(channels!.map(({ label }) => label)).toEqual(['Left', 'Right'])
    expect(view.values['outlet.channels[2].isOn']).toBe(true)
    expect(commands).toEqual([{ values: { 'outlet.channels[2].isOn': false } }])
    expect(JSON.stringify(frame.received)).not.toContain('source')
  })
})
