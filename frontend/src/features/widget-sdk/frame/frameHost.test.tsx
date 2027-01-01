import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { queryClient, tearDownSessionState } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { server } from '../../../test/server'
import { observerCount, signInWith } from '../../../test/widgetWatch'
import { useAuthStore } from '../../auth/authStore'
import {
  answerCriticalConfirmation,
  registerCriticalConfirmationHost,
  useCriticalConfirmationStore,
} from '../../devices/critical/criticalConfirmation'
import { widgetHostFor } from '../host/widgetHost'
import { frameHostOf } from './frameHost'
import { createFrameSession, type FrameSession } from './frameSession'
import type { FrameCapability, FrameSdkVersion, HostMessage } from './messages'
import type { DeviceView, Snapshot } from '../contract/frame'
import {
  noteRealtimeConnected,
  noteRealtimeLost,
  noteRealtimeUpToDate,
  resetRealtimeConnection,
} from '../../devices/realtimeConnectionStore'
import { frameTarget, guid, openedPort } from '../../../test/widgetFrame'

const lamp = guid(1)
const token = 'eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ1c2VyMSJ9.fake-signature'

const detail = {
  id: lamp,
  sourceId: 'source',
  deviceType: 'Switch',
  friendlyName: 'Garage door',
  availability: 'Online',
  freshness: 'fresh',
  effectiveAccess: { deviceId: lamp, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
  availabilityDescriptor: {
    deviceType: 'Switch',
    capabilities: [
      { key: 'switch.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power', isCritical: true },
    ],
  },
  canonicalState: { 'switch.isOn': { kind: 'Toggle', toggle: false } },
  isControllable: true,
  state: null,
  capabilities: [],
  recentCommands: [],
  unmappedProperties: [],
}

const twoChannels = {
  ...detail,
  availability: 'Orphaned',
  availabilityDescriptor: {
    deviceType: 'Switch',
    capabilities: [
      {
        key: 'switch.channels',
        kind: CapabilityKind.Channel,
        controllable: true,
        label: 'Channels',
        isCritical: false,
        channels: [
          { number: 1, sourceId: 'source-a', label: 'Left', controllable: true, members: [{ member: 'isOn', controllable: true }] },
          { number: 2, sourceId: 'source-b', label: 'Right', controllable: false, members: null },
        ],
        channelLabels: null,
      },
      {
        key: 'switch.indicatorMode',
        kind: CapabilityKind.OpenEnum,
        controllable: true,
        label: 'Indicator mode',
        isCritical: false,
        allowedTokens: ['off'],
        options: [{ token: 'off', sourceId: 'source-a', semantics: ['dark'] }],
      },
      {
        key: 'light.brightness',
        kind: CapabilityKind.Number,
        controllable: true,
        label: 'Brightness',
        isCritical: false,
        unit: 'percent',
        min: 0,
        max: 100,
        step: 1,
      },
      { key: 'light.color', kind: CapabilityKind.Color, controllable: true, label: 'Color', isCritical: false },
    ],
  },
  canonicalState: {
    'switch.channels[1].isOn': { kind: 'Toggle', toggle: true },
    'switch.channels[2].isOn': { kind: 'Toggle', toggle: false },
    'light.color': { kind: 'Color', color: { red: 1, green: 2, blue: 3, model: 1, hue: 4, saturation: 5 } },
  },
}

const commands: unknown[] = []
let session: FrameSession
let releaseDialog = () => {}

beforeEach(() => {
  commands.length = 0
  signInWith('devices.view', 'devices.control')
  localStorage.setItem('accessToken', token)
  releaseDialog = registerCriticalConfirmationHost()
  server.use(
    http.get('/api/devices/bulk', () => HttpResponse.json([detail])),
    http.post('/api/devices/:id/canonical-commands/by-value', async ({ request }) => {
      commands.push(await request.json())
      return HttpResponse.json({
        commandLogId: guid(500),
        deviceId: lamp,
        commandName: 'canonical',
        status: 'Pending',
        failureReason: null,
        createdAtUtc: '2026-05-21T10:00:00Z',
        completedAtUtc: null,
      })
    }),
  )
})

afterEach(() => {
  session.close()
  releaseDialog()
})

function connect(sdk: FrameSdkVersion = 1, capabilities: FrameCapability[] = ['realtime']) {
  session = createFrameSession({
    widgetId: 'w1',
    sdk,
    config: { lamp },
    capabilities,
    boundDeviceIds: [lamp],
    host: frameHostOf(widgetHostFor(queryClient)),
    onMissing: () => {},
    onHeight: () => {},
  })
  const { target, postMessage } = frameTarget()
  session.hello(target)
  return { frame: openedPort(postMessage), postMessage }
}

const open = {
  type: 'act',
  n: 2,
  action: { kind: 'deviceCommand', deviceId: lamp, form: 'byValue', values: { 'switch.isOn': true } },
}

const queue = () => useCriticalConfirmationStore.getState().queue

const readyView = (received: HostMessage[]) =>
  vi.waitFor(() => {
    for (const message of received) {
      if (message.type === 'snapshot' && message.snapshot.status === 'ready') return message.snapshot.value
    }
    throw new Error('No view yet')
  })

const members = (value: object) => Object.keys(value).sort()

describe('a frame on the widget host', () => {
  it('gives version 2 exactly the public members of a device and its capabilities', async () => {
    server.use(http.get('/api/devices/bulk', () => HttpResponse.json([twoChannels])))
    const { frame } = connect(2)

    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp } })
    const view = await readyView(frame.received)

    expect(members(view)).toEqual(
      ['availability', 'canControl', 'capabilities', 'id', 'name', 'roomId', 'roomName', 'silent', 'type', 'values'],
    )
    expect(view.availability).toBe('Offline')
    const base = ['controllable', 'isCritical', 'key', 'kind', 'label']
    expect(view.capabilities.map(members)).toEqual([
      [...base, 'channels'].sort(),
      [...base, 'allowedTokens'].sort(),
      [...base, 'max', 'min', 'step', 'unit'].sort(),
      base,
    ])
    expect(view.capabilities[0].channels).toEqual([
      { number: 1, label: 'Left', controllable: true },
      { number: 2, label: 'Right', controllable: false },
    ])
    expect(view.values).toEqual({
      'switch.channels[1].isOn': true,
      'switch.channels[2].isOn': false,
      'light.color': { red: 1, green: 2, blue: 3 },
    })
    expect(JSON.stringify(frame.received)).not.toMatch(/source|semantics/i)
  })

  it.each([
    ['Online', 'Online'],
    ['Offline', 'Offline'],
    ['Unknown', 'Unknown'],
    ['Orphaned', 'Offline'],
    ['Degraded', 'Unknown'],
  ])('shows availability %s to version 2 as %s', async (availability, shown) => {
    server.use(http.get('/api/devices/bulk', () => HttpResponse.json([{ ...detail, availability }])))
    const { frame } = connect(2)

    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp } })

    expect((await readyView(frame.received)).availability).toBe(shown)
  })

  it.each([
    [1, { status: 'Pending', commandLogId: guid(500) }],
    [2, undefined],
  ] as const)('answers a command of version %i with what that version is promised', async (sdk, result) => {
    server.use(
      http.get('/api/devices/bulk', () => HttpResponse.json([{ ...detail, availabilityDescriptor: twoChannels.availabilityDescriptor }])),
    )
    const { frame } = connect(sdk, ['action-execute'])

    frame.send(open)
    const [answer] = await frame.answerTo(2)

    expect(answer).toMatchObject({ type: 'result' })
    if (result === undefined) expect(answer).toEqual({ type: 'result', n: 2, result: undefined })
    else expect(answer).toMatchObject({ result })
  })

  it.each([1, 2] as const)('answers a history question of version %i without names of sources in version 2', async (sdk) => {
    const sample = {
      id: guid(700),
      recordedAtUtc: '2026-06-01T10:00:00Z',
      metricName: 'sensor.power',
      numericValue: 5,
      textValue: null,
      boolValue: null,
      unit: 'watt',
      quality: 'good',
    }
    const change = {
      id: guid(701),
      occurredAtUtc: '2026-06-01T11:00:00Z',
      stateProperty: 'switch.isOn',
      previousValue: 'false',
      newValue: 'true',
      eventSource: 'source-plugin',
    }
    const history = {
      deviceId: lamp,
      fromUtc: '2026-06-01T00:00:00Z',
      toUtc: '2026-06-02T00:00:00Z',
      telemetry: [sample],
      stateEvents: [change],
    }
    server.use(http.get('/api/devices/:id/history', () => HttpResponse.json(history)))
    const { frame } = connect(sdk, ['history-query'])

    frame.send({ type: 'query', n: 4, question: { kind: 'history', deviceId: lamp } })
    const [answer] = await frame.answerTo(4)

    const { id: sampleId, quality, ...publicSample } = sample
    const { id: changeId, eventSource, ...publicChange } = change
    expect([sampleId, quality, changeId, eventSource]).not.toContain(undefined)
    expect(answer).toEqual({
      type: 'result',
      n: 4,
      result:
        sdk === 1
          ? history
          : { fromUtc: history.fromUtc, toUtc: history.toUtc, telemetry: [publicSample], stateEvents: [publicChange] },
    })
  })

  it('sends a critical command only once the resident confirms it in the page', async () => {
    const { frame } = connect()

    frame.send(open)
    await vi.waitFor(() => expect(queue()).toHaveLength(1))
    frame.send({ type: 'confirm', n: 3, confirmed: true })
    await frame.answerTo(3)
    expect(commands).toEqual([])
    expect(queue()).toHaveLength(1)

    answerCriticalConfirmation(true)

    expect(await frame.answerTo(2)).toMatchObject([{ type: 'result', result: { status: 'Pending' } }])
    expect(commands).toEqual([{ values: { 'switch.isOn': true } }])
    expect(queue()).toHaveLength(0)
  })

  it('sends nothing for a declined command and says so', async () => {
    const { frame } = connect()

    frame.send(open)
    await vi.waitFor(() => expect(queue()).toHaveLength(1))
    answerCriticalConfirmation(false)

    expect(await frame.answerTo(2)).toEqual([
      { type: 'error', n: 2, message: 'Not sent: the critical action was not confirmed.' },
    ])
    expect(commands).toEqual([])
  })

  it.each([
    [1, { key: 'switch.isOn' }, { type: 'value', n: 1, value: false }],
    [2, {}, { type: 'snapshot', n: 1 }],
  ] as const)('shows a device to version %i and never the token of the resident', async (sdk, keyed, shown) => {
    const { frame, postMessage } = connect(sdk)

    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, ...keyed })
    await vi.waitFor(() =>
      expect(frame.received.some((message) => message.type === 'value' || (message.type === 'snapshot' && message.snapshot.status === 'ready'))).toBe(true),
    )

    expect(frame.received[0]).toMatchObject(shown)
    const said = JSON.stringify([postMessage.mock.calls[0][0], frame.received])
    expect(said).not.toContain(token)
    expect(said).not.toContain('fake-signature')
    expect(said).not.toContain('source')
  })

  it('leaves no watcher open after it is closed', async () => {
    const { frame } = connect()
    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'switch.isOn' })
    await frame.answerTo(1)
    expect(observerCount(queryKeys.typedDevice(lamp))).toBe(1)

    session.close()

    expect(observerCount(queryKeys.typedDevice(lamp))).toBe(0)
  })

  it('leaves no watcher open and sends nothing after sign-out', async () => {
    const { frame } = connect()
    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: lamp }, key: 'switch.isOn' })
    await frame.answerTo(1)

    tearDownSessionState()
    useAuthStore.setState({ status: 'anonymous', user: null })
    frame.send(open)
    await frame.closed

    expect(observerCount(queryKeys.typedDevice(lamp))).toBe(0)
    expect(queue()).toHaveLength(0)
    expect(commands).toEqual([])
  })
})

describe('the views a watch of a version 2 frame receives', () => {
  const stops: (() => void)[] = []
  const backend = {
    devices: [detail] as unknown[],
    list: [] as unknown[],
    listStatus: 200,
    listHeld: Promise.resolve(),
  }

  beforeEach(() => {
    session = createFrameSession({
      widgetId: 'w1',
      sdk: 2,
      config: {},
      capabilities: [],
      boundDeviceIds: [],
      host: frameHostOf(widgetHostFor(queryClient)),
      onMissing: () => {},
      onHeight: () => {},
    })
    Object.assign(backend, { devices: [detail], list: [], listStatus: 200, listHeld: Promise.resolve() })
    server.use(
      http.get('/api/devices/bulk', () => HttpResponse.json(backend.devices as never)),
      http.get('/api/devices', async () => {
        await backend.listHeld
        if (backend.listStatus !== 200) return new HttpResponse(null, { status: backend.listStatus })
        return HttpResponse.json(backend.list as never)
      }),
    )
  })

  afterEach(() => {
    for (const stop of stops.splice(0)) stop()
    resetRealtimeConnection()
    queryClient.clear()
  })

  function watch() {
    const views: Snapshot<DeviceView>[] = []
    const values: unknown[] = []
    const host = frameHostOf(widgetHostFor(queryClient))
    stops.push(host.watchDevice(lamp, (snapshot) => views.push(snapshot)))
    stops.push(host.watchValue(lamp, 'switch.isOn', (snapshot) => values.push(snapshot)))
    return { views, values, last: () => views[views.length - 1] }
  }

  const change = (patch: Record<string, unknown>) =>
    queryClient.setQueryData(queryKeys.typedDevice(lamp), (current: typeof detail) => ({ ...current, ...patch }))

  const ready = (watched: ReturnType<typeof watch>) =>
    vi.waitFor(() => expect(watched.last()?.status).toBe('ready'))

  it.each([
    ['the status of a command', { recentCommands: [{ commandName: 'canonical', status: 'Succeeded' }] }],
    ['the time the device was seen', { lastSeenAtUtc: '2026-06-01T10:00:00Z' }],
  ])('are not repeated when only %s changes, while version 1 hears the value again', async (_name, patch) => {
    const watched = watch()
    await ready(watched)
    const views = watched.views.length
    const values = watched.values.length

    change(patch)
    await vi.waitFor(() => expect(watched.values.length).toBe(values + 1))

    expect(watched.views.length).toBe(views)
  })

  it('carry a real change, and stale on and off', async () => {
    const watched = watch()
    await ready(watched)
    const views = watched.views.length

    change({ canonicalState: { 'switch.isOn': { kind: 'Toggle', toggle: true } } })
    await vi.waitFor(() => expect(watched.views.length).toBe(views + 1))
    expect(watched.last()).toMatchObject({ value: { values: { 'switch.isOn': true } }, stale: false })

    noteRealtimeLost()
    await vi.waitFor(() => expect(watched.last()).toMatchObject({ stale: true }))
    noteRealtimeConnected()
    noteRealtimeUpToDate()
    await vi.waitFor(() => expect(watched.last()).toMatchObject({ stale: false }))
    expect(watched.views.length).toBe(views + 3)
  })

  it('say that a device is missing and show it again when it is back', async () => {
    const watched = watch()
    await ready(watched)
    const first = watched.last()

    backend.devices = []
    await queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(lamp) })
    await vi.waitFor(() => expect(watched.last().status).toBe('missing'))
    backend.devices = [detail]
    await queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(lamp) })

    await vi.waitFor(() => expect(watched.last()).toEqual(first))
  })

  const listed = (silent: boolean, deviceType: string) => ({
    id: lamp,
    sourceId: 'source',
    deviceType,
    friendlyName: 'Listed',
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: detail.effectiveAccess,
    isControllable: false,
    capabilities: [],
    unmappedProperties: [],
    silent,
  })

  it.each([
    ['a healthy sensor', 'Sensor', false],
    ['a silent smoke detector', 'SmokeCoDetector', true],
  ])('stay loading until the device list says how %s is', async (_name, deviceType, silent) => {
    let release: () => void = () => {}
    backend.listHeld = new Promise((resolve) => {
      release = resolve
    })
    backend.devices = [{ ...detail, deviceType }]
    backend.list = [listed(silent, deviceType)]
    const watched = watch()
    await vi.waitFor(() => expect(watched.values.at(-1)).toMatchObject({ status: 'ready' }))

    expect(watched.views).toEqual([{ status: 'loading' }])
    release()

    await ready(watched)
    expect(watched.views.map((view) => view.status)).toEqual(['loading', 'ready'])
    expect(watched.last()).toMatchObject({ value: { silent } })
  })

  it.each([
    ['Sensor', true],
    ['SmokeCoDetector', false],
  ])('show a %s when the device list cannot be read', async (deviceType, silent) => {
    backend.devices = [{ ...detail, deviceType }]
    backend.listStatus = 500
    const watched = watch()

    await vi.waitFor(() => expect(watched.last()).toMatchObject({ status: 'ready', value: { silent } }), {
      timeout: 5000,
    })
  })
})
