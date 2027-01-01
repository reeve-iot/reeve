import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { beginNewSessionGeneration } from '../../../lib/queryClient'
import { createFrameSession, type FrameSession, type FrameSessionOptions } from './frameSession'
import { fakeHost, frameChannel, guid } from '../../../test/widgetFrame'

const bound = guid(1)
const unbound = guid(2)
const sessions: FrameSession[] = []

let warn: ReturnType<typeof vi.spyOn>
let log: ReturnType<typeof vi.spyOn>

beforeEach(() => {
  warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
  log = vi.spyOn(console, 'log').mockImplementation(() => {})
})

afterEach(() => {
  for (const session of sessions.splice(0)) session.close()
  vi.restoreAllMocks()
})

function start(overrides: Partial<FrameSessionOptions> = {}) {
  const fake = fakeHost()
  const onMissing = vi.fn()
  const onHeight = vi.fn()
  const onTheme = vi.fn()
  const session = createFrameSession({
    widgetId: 'w1',
    sdk: 1,
    config: { lamp: bound },
    theme: 'light',
    capabilities: [],
    boundDeviceIds: [bound],
    host: fake.host,
    onMissing,
    onHeight,
    onTheme,
    ...overrides,
  })
  sessions.push(session)
  return { ...fake, session, onMissing, onHeight, onTheme }
}

function hello(session: FrameSession) {
  const channel = frameChannel()
  session.hello(channel.hostPort)
  return channel
}

function connect(overrides: Partial<FrameSessionOptions> = {}) {
  const started = start(overrides)
  return { ...started, ...hello(started.session) }
}

const watch = (n: number, id = bound, key?: string) => ({
  type: 'watch',
  n,
  ref: { kind: 'device', id },
  ...(key === undefined ? {} : { key }),
})
const act = (n: number, id = bound) => ({
  type: 'act',
  n,
  action: { kind: 'deviceCommand', deviceId: id, form: 'byValue', values: { 'light.isOn': true } },
})
const query = (n: number, id = bound) => ({
  type: 'query',
  n,
  question: { kind: 'history', deviceId: id, key: 'power', range: { limit: 5 } },
})

const ready = (value: unknown) => ({ status: 'ready' as const, value, stale: false })

describe('handshake', () => {
  it('answers hello with the version and the configuration, first on the port of the frame', async () => {
    const { session } = start({ sdk: 2, capabilities: ['action-execute'] })
    const { frame, hostPort } = frameChannel()
    frame.send(act(1))

    session.hello(hostPort)

    expect(await frame.welcome).toEqual({
      type: 'reeve:welcome',
      sdk: 2,
      config: { lamp: bound },
      theme: 'light',
    })
    expect(await frame.answerTo(1)).toMatchObject([{ type: 'result' }])
  })

  it('ends the earlier port and its watches when the frame says hello again', async () => {
    const { session, frame, watches, host } = connect()
    frame.send(watch(1, bound, 'light.isOn'))
    await frame.settled()

    const { frame: again } = hello(session)
    await frame.closed

    expect(watches[0].stopped).toBe(true)
    expect((await again.welcome).config).toEqual({ lamp: bound })
    again.send(act(1))
    await again.answerTo(1)
    expect(host.act).toHaveBeenCalledTimes(1)
  })

  it('keeps the port through the load that follows hello', async () => {
    const { session, frame } = connect()

    session.loaded()
    frame.send(act(1))

    expect(await frame.answerTo(1)).toEqual([{ type: 'result', n: 1, result: { status: 'Accepted' } }])
  })

  it('stops everything when the frame loads again without saying hello, and serves a later hello', async () => {
    const { session, frame, watches } = connect()
    frame.send(watch(1, bound, 'light.isOn'))
    await frame.settled()
    session.loaded()

    session.loaded()
    await frame.closed

    expect(watches[0].stopped).toBe(true)
    const { frame: again } = hello(session)
    again.send(act(1))
    expect(await again.answerTo(1)).toMatchObject([{ type: 'result' }])
  })

  it('waits for hello when the load comes first', () => {
    const { session } = start()

    session.loaded()
    const { posted } = hello(session)

    expect(posted).toHaveBeenCalledTimes(1)
  })

  it('ignores hello, load and messages once closed, and drops a late answer', async () => {
    let finish: (result: unknown) => void = () => {}
    const { session, frame, watches, host } = connect()
    host.act.mockImplementationOnce(() => new Promise((resolve) => (finish = resolve)))
    frame.send(watch(1, bound, 'light.isOn'))
    frame.send(act(2))
    await frame.settled()

    session.close()
    await frame.closed
    finish({ status: 'Accepted' })
    frame.send(act(3))
    const later = hello(session)
    session.loaded()
    watches[0].push(ready({}))

    expect(watches[0].stopped).toBe(true)
    expect(host.act).toHaveBeenCalledTimes(1)
    expect(later.posted).not.toHaveBeenCalled()
    expect(frame.answers().filter((message) => message.n < 1_000_000)).toEqual([])
  })

  it('does nothing more for a frame of a login that ended', async () => {
    const { session, frame, watches, host } = connect()
    frame.send(watch(1, bound, 'light.isOn'))
    await frame.settled()

    beginNewSessionGeneration()
    frame.send(act(2))
    await frame.closed
    const later = hello(session)

    expect(host.act).not.toHaveBeenCalled()
    expect(watches[0].stopped).toBe(true)
    expect(later.posted).not.toHaveBeenCalled()
  })

  it('gives no configuration to a frame that says hello after the login ended', () => {
    const { session } = start()

    beginNewSessionGeneration()
    const { posted } = hello(session)

    expect(posted).not.toHaveBeenCalled()
  })

  it('does not forward a value that arrives after the login ended', async () => {
    const { frame, watches } = connect()
    frame.send(watch(1, bound, 'light.isOn'))
    await frame.settled()

    beginNewSessionGeneration()
    watches[0].push(ready(true))
    await frame.closed

    expect(frame.received.filter((message) => message.type === 'value')).toEqual([])
  })
})

describe('the theme', () => {
  it('goes to a version 2 frame with the welcome and once for each change', async () => {
    const { session, frame, onTheme } = connect({ sdk: 2, theme: 'dark' })

    session.setTheme('dark')
    session.setTheme('light')
    await frame.settled()

    expect(await frame.welcome).toMatchObject({ theme: 'dark' })
    expect(frame.received.filter((message) => message.type === 'theme')).toEqual([{ type: 'theme', theme: 'light' }])
    expect(onTheme.mock.calls).toEqual([['light'], ['dark'], ['light']])
  })

  it('that changed before hello is the one a version 2 frame is welcomed with', async () => {
    const { session, onTheme } = start({ sdk: 2, theme: 'light' })

    session.setTheme('dark')
    expect(onTheme.mock.calls).toEqual([['light']])
    const { frame } = hello(session)

    expect(await frame.welcome).toMatchObject({ theme: 'dark' })
    expect(onTheme.mock.calls).toEqual([['light'], ['dark']])
  })

  it('is taken off the frame again when it goes to a page that has not said hello', () => {
    const { session, onTheme } = connect({ sdk: 2, theme: 'dark' })

    session.loaded()
    expect(onTheme).toHaveBeenLastCalledWith('dark')
    session.loaded()

    expect(onTheme).toHaveBeenLastCalledWith('light')
  })

  it('never reaches a version 1 frame', async () => {
    const { session, frame, onTheme } = connect({ sdk: 1, theme: 'dark' })

    session.setTheme('light')
    await frame.settled()

    expect(await frame.welcome).toEqual({ type: 'reeve:welcome', sdk: 1, config: { lamp: bound } })
    expect(frame.received.filter((message) => message.type === 'theme')).toEqual([])
    expect(onTheme).not.toHaveBeenCalled()
  })

  it('is not sent once the session of the resident is over', () => {
    const { session, posted, onTheme } = connect({ sdk: 2, theme: 'light' })

    session.close()
    session.setTheme('dark')

    expect(posted).toHaveBeenCalledTimes(1)
    expect(onTheme.mock.calls).toEqual([['light'], ['light']])
  })
})

describe('what a frame may ask', () => {
  it.each([
    ['watch', 2, watch(1, unbound)],
    ['keyed watch', 1, watch(1, unbound, 'light.isOn')],
    ['act', 1, act(1, unbound)],
    ['query', 1, query(1, unbound)],
  ] as const)('refuses a %s of a device that is not bound', async (_name, sdk, message) => {
    const { frame, host } = connect({ sdk, capabilities: ['realtime'] })

    frame.send(message)

    expect(await frame.answerTo(1)).toEqual([
      { type: 'error', n: 1, message: 'Access denied: Device not bound to widget' },
    ])
    expect(host.watchDevice).not.toHaveBeenCalled()
    expect(host.watchValue).not.toHaveBeenCalled()
    expect(host.act).not.toHaveBeenCalled()
    expect(host.query).not.toHaveBeenCalled()
  })

  it('compares the device id exactly', async () => {
    const id = 'abcdefab-0000-4000-8000-000000000001'
    const { frame, host } = connect({ boundDeviceIds: [id] })

    frame.send(act(1, id.toUpperCase()))

    expect(await frame.answerTo(1)).toMatchObject([{ type: 'error' }])
    expect(host.act).not.toHaveBeenCalled()
  })

  it('warns the host console about a refused subscription with the id as an argument', async () => {
    const { frame } = connect()

    frame.send(watch(1, '%s', 'light.isOn'))
    await frame.answerTo(1)

    expect(warn).toHaveBeenCalledWith('[Widget:%s] Subscription denied: Device %s is not bound to this widget.', 'w1', '%s')
  })

  it.each([
    ['realtime', watch(1), ['action-execute', 'history-query']],
    ['action-execute', act(1), ['realtime', 'history-query']],
    ['history-query', query(1), ['realtime', 'action-execute']],
  ])('needs the %s capability in version 2', async (capability, message, declared) => {
    const { frame, host } = connect({ sdk: 2, capabilities: declared })

    frame.send(message)

    expect(await frame.answerTo(1)).toEqual([
      { type: 'error', n: 1, message: `Capability not declared: ${capability}` },
    ])
    expect(host.watchDevice).not.toHaveBeenCalled()
    expect(host.act).not.toHaveBeenCalled()
    expect(host.query).not.toHaveBeenCalled()
  })

  it('checks the capability before the device', async () => {
    const { frame } = connect({ sdk: 2 })

    frame.send(act(1, unbound))

    expect(await frame.answerTo(1)).toMatchObject([{ message: 'Capability not declared: action-execute' }])
  })

  it('serves a declared capability in version 2, and needs none in version 1', async () => {
    const declared = connect({ sdk: 2, capabilities: ['action-execute'] })
    const old = connect({ sdk: 1, capabilities: [] })

    declared.frame.send(act(1))
    old.frame.send(act(1))

    expect(await declared.frame.answerTo(1)).toMatchObject([{ type: 'result' }])
    expect(await old.frame.answerTo(1)).toMatchObject([{ type: 'result' }])
  })

  it.each([
    ['a whole device in version 1', 1, watch(1)],
    ['a key in version 2', 2, watch(1, bound, 'light.isOn')],
  ] as const)('refuses a watch of %s', async (_name, sdk, message) => {
    const { frame, host } = connect({ sdk, capabilities: ['realtime'] })

    frame.send(message)

    expect(await frame.answerTo(1)).toEqual([{ type: 'error', n: 1, message: 'Malformed message' }])
    expect(host.watchDevice).not.toHaveBeenCalled()
    expect(host.watchValue).not.toHaveBeenCalled()
  })

  it.each([
    ['an unknown type', { type: 'read', n: 1 }],
    ['a confirmation of its own', { type: 'confirm', n: 1, confirmed: true }],
    ['an extra field', { ...act(1), confirmed: true }],
    ['a confirmation inside the action', { ...act(1), action: { ...act(1).action, confirmed: true } }],
    ['a typed command', { type: 'act', n: 1, action: { ...act(1).action, form: 'typed' } }],
    ['a raw command', { type: 'act', n: 1, action: { ...act(1).action, form: 'raw' } }],
    ['a scene', { type: 'act', n: 1, action: { kind: 'activateScene', sceneId: guid(9) } }],
    ['a helper write', { type: 'act', n: 1, action: { kind: 'setHelper', helperId: guid(9), valueJson: '1' } }],
    ['a room watch', { type: 'watch', n: 1, ref: { kind: 'roomDevices', roomId: guid(9) } }],
    ['an extra ref field', { type: 'watch', n: 1, ref: { kind: 'device', id: bound, also: unbound } }],
    ['another question', { type: 'query', n: 1, question: { kind: 'geofences' } }],
    ['a second device in a question', { ...query(1), question: { ...query(1).question, series: [unbound] } }],
    ['a bad limit', { ...query(1), question: { ...query(1).question, range: { limit: -1 } } }],
    ['values that are no map', { ...act(1), action: { ...act(1).action, values: 'on' } }],
  ])('refuses %s and reaches nothing', async (_name, message) => {
    const { frame, host } = connect()

    frame.send(message)

    expect(await frame.answerTo(1)).toEqual([{ type: 'error', n: 1, message: 'Malformed message' }])
    expect(host.watchDevice).not.toHaveBeenCalled()
    expect(host.act).not.toHaveBeenCalled()
    expect(host.query).not.toHaveBeenCalled()
  })

  it('drops what has no number with one warning and goes on serving', async () => {
    const { frame, onHeight } = connect()

    for (const message of [null, 'widget:ready', { type: 'height', height: -1 }, { type: 'height', height: Infinity }]) {
      frame.send(message)
    }
    frame.send({ type: 'watch', n: 'one', ref: { kind: 'device', id: bound } })
    frame.send(act(1))

    expect(await frame.answerTo(1)).toMatchObject([{ type: 'result' }])
    expect(onHeight).not.toHaveBeenCalled()
    expect(warn).toHaveBeenCalledTimes(1)
  })

  it('refuses a second watch under a number in use, so that no watch is left behind', async () => {
    const { frame, watches, session } = connect()

    frame.send(watch(1, bound, 'light.isOn'))
    frame.send(watch(1, bound, 'light.isOn'))

    expect(await frame.answerTo(1)).toEqual([{ type: 'error', n: 1, message: 'Malformed message' }])
    expect(watches).toHaveLength(1)
    session.close()
    expect(watches[0].stopped).toBe(true)
  })

  it('stops one watch by its number and forwards nothing of it afterwards', async () => {
    const { frame, watches } = connect()
    frame.send(watch(1, bound, 'a'))
    frame.send(watch(2, bound, 'b'))
    frame.send({ type: 'stop', n: 1 })
    frame.send({ type: 'stop', n: 7 })
    await frame.settled()

    watches[0].push(ready(1))
    watches[1].push(ready(2))

    expect(watches.map((entry) => entry.stopped)).toEqual([true, false])
    expect(await frame.settled()).toEqual([{ type: 'value', n: 2, value: 2 }])
  })
})

describe('answers', () => {
  it('sends a keyed value with every ready snapshot, also an unchanged or missing one', async () => {
    const { frame, watches } = connect()
    frame.send(watch(1, bound, 'light.color'))
    await frame.settled()

    watches[0].push({ status: 'loading' })
    watches[0].push(ready(undefined))
    watches[0].push(ready(undefined))
    watches[0].push(ready({ red: 1 }))
    watches[0].push(ready({ red: 1 }))
    watches[0].push({ status: 'failed', message: 'offline' })
    watches[0].push(ready({ red: 2 }))

    expect(watches[0]).toMatchObject({ deviceId: bound, key: 'light.color' })
    expect(await frame.settled()).toEqual([
      { type: 'value', n: 1, value: undefined },
      { type: 'value', n: 1, value: undefined },
      { type: 'value', n: 1, value: { red: 1 } },
      { type: 'value', n: 1, value: { red: 1 } },
      { type: 'value', n: 1, value: { red: 2 } },
    ])
  })

  it('sends every snapshot of a watch without a key', async () => {
    const { frame, watches } = connect({ sdk: 2, capabilities: ['realtime'] })
    frame.send(watch(1))
    await frame.settled()

    watches[0].push({ status: 'loading' })
    watches[0].push({ status: 'failed', message: 'offline' })

    expect(await frame.settled()).toEqual([
      { type: 'snapshot', n: 1, snapshot: { status: 'loading' } },
      { type: 'snapshot', n: 1, snapshot: { status: 'failed', message: 'offline' } },
    ])
  })

  it.each([
    ['with a key', 1, 'light.isOn'],
    ['without a key', 2, undefined],
  ] as const)('reports a removed device watched %s', async (_name, sdk, key) => {
    const { frame, watches, onMissing } = connect({ sdk, capabilities: ['realtime'] })
    frame.send(watch(1, bound, key))
    await frame.settled()

    watches[0].push({ status: 'failed', message: 'forbidden' })
    expect(onMissing).not.toHaveBeenCalled()
    watches[0].push({ status: 'missing' })

    expect(onMissing).toHaveBeenCalledWith(bound)
  })

  it('answers a watch the host cannot open with one error', async () => {
    const { frame, host } = connect({ sdk: 2, capabilities: ['realtime'] })
    host.watchDevice.mockImplementationOnce(() => {
      throw new Error('Cannot watch')
    })

    frame.send(watch(1))

    expect(await frame.answerTo(1)).toEqual([{ type: 'error', n: 1, message: 'Cannot watch' }])
  })

  it('passes a history question on and answers with what the host read', async () => {
    const { frame, host } = connect()

    frame.send(query(1))

    expect(await frame.answerTo(1)).toEqual([{ type: 'result', n: 1, result: expect.objectContaining({ telemetry: [] }) }])
    expect(host.query).toHaveBeenCalledWith(query(1).question)
  })

  it.each([
    ['act', act(1), new Error('Device is offline'), 'Device is offline'],
    ['act', act(1), 'nonsense', 'Action failed'],
    ['query', query(1), 'nonsense', 'History query failed'],
  ] as const)('answers a failed %s with a text', async (kind, message, failure, text) => {
    const { frame, host } = connect()
    host[kind].mockRejectedValueOnce(failure)

    frame.send(message)

    expect(await frame.answerTo(1)).toEqual([{ type: 'error', n: 1, message: text }])
  })

  it('logs a widget line with its words as arguments', async () => {
    const { frame } = connect()

    frame.send({ type: 'log', level: 'warn', message: '%s %o' })
    await frame.settled()

    expect(log).toHaveBeenCalledWith('[Widget:%s] %s:', 'w1', 'warn', '%s %o')
  })

  it('hands over the height the frame asks for', async () => {
    const { frame, onHeight } = connect()

    frame.send({ type: 'height', height: 123 })
    await frame.settled()

    expect(onHeight).toHaveBeenCalledWith(123)
  })
})
