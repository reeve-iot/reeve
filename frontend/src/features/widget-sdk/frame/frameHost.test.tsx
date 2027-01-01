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
import type { FrameSdkVersion } from './messages'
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

function connect(sdk: FrameSdkVersion = 1) {
  session = createFrameSession({
    widgetId: 'w1',
    sdk,
    config: { lamp },
    capabilities: ['realtime'],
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

describe('a frame on the widget host', () => {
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
