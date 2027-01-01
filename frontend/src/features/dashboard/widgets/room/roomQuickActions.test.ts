import { describe, it, expect } from 'vitest'
import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { buildRoomQuickActions } from './roomQuickActions'

interface Cap { key: string; kind: string; allowedTokens?: string[]; max?: number }
function dev(p: { id: string; deviceType: string; canControl?: boolean; caps?: Cap[]; state?: Record<string, unknown> }): TypedDeviceSummary {
  return {
    id: p.id,
    deviceType: p.deviceType,
    friendlyName: p.id,
    effectiveAccess: { canControl: p.canControl ?? true, canView: true },
    availabilityDescriptor: p.caps ? { capabilities: p.caps.map((c) => ({ controllable: true, label: c.key, ...c })) } : null,
    canonicalState: p.state ?? null,
  } as unknown as TypedDeviceSummary
}

const ids = (actions: ReturnType<typeof buildRoomQuickActions>) => actions.map((a) => a.id)

describe('buildRoomQuickActions', () => {
  it('offers light actions only when controllable lights exist', () => {
    const actions = buildRoomQuickActions([dev({ id: 'l1', deviceType: 'Light' })])
    expect(ids(actions)).toContain('lights-off')
    expect(ids(actions)).toContain('lights-on')
    const offAction = actions.find((a) => a.id === 'lights-off')!
    expect(offAction.commands).toEqual([
      { deviceId: 'l1', command: { deviceType: 'Light', values: [{ key: 'light.isOn', kind: 'Toggle', boolValue: false }] } },
    ])
  })

  it('switches every gang of a switch the household shows as a light, with the switch command surface', () => {
    const gang = { number: 1, sourceId: null, label: 'State', controllable: true }
    const wallSwitch = {
      ...dev({
        id: 's1',
        deviceType: 'Switch',
        caps: [{ key: 'switch.channels', kind: 'Channel', channels: [gang, { ...gang, number: 2 }] } as unknown as Cap],
        state: {},
      }),
      basicTilePreferences: { quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'light' },
    } as unknown as TypedDeviceSummary

    const off = buildRoomQuickActions([wallSwitch]).find((a) => a.id === 'lights-off')!

    expect(off.commands).toEqual([
      {
        deviceId: 's1',
        command: {
          deviceType: 'Switch',
          values: [
            { key: 'switch.channels[1].isOn', kind: 'Toggle', boolValue: false },
            { key: 'switch.channels[2].isOn', kind: 'Toggle', boolValue: false },
          ],
        },
      },
    ])
    expect(ids(buildRoomQuickActions([dev({ id: 's2', deviceType: 'Switch' })]))).not.toContain('lights-off')
  })

  it('skips devices the user cannot control', () => {
    const actions = buildRoomQuickActions([dev({ id: 'l1', deviceType: 'Light', canControl: false })])
    expect(ids(actions)).not.toContain('lights-off')
  })

  it('offers cover open/close with cover.state enum commands', () => {
    const actions = buildRoomQuickActions([dev({ id: 'c1', deviceType: 'Cover' })])
    const open = actions.find((a) => a.id === 'covers-open')!
    expect(open.commands).toEqual([
      { deviceId: 'c1', command: { deviceType: 'Cover', values: [{ key: 'cover.state', kind: 'Enum', tokenValue: 'open' }] } },
    ])
  })

  it('boost uses the boost preset when supported', () => {
    const actions = buildRoomQuickActions([
      dev({ id: 'cl1', deviceType: 'Climate', caps: [{ key: 'climate.preset', kind: 'Enum', allowedTokens: ['comfort', 'boost'] }], state: {} }),
    ])
    const boost = actions.find((a) => a.id === 'boost-heat')!
    expect(boost.commands).toEqual([
      { deviceId: 'cl1', command: { deviceType: 'Climate', values: [{ key: 'climate.preset', kind: 'Enum', tokenValue: 'boost' }] } },
    ])
  })

  it('boost falls back to +2C on target temperature, clamped to max', () => {
    const actions = buildRoomQuickActions([
      dev({
        id: 'cl2',
        deviceType: 'Climate',
        caps: [{ key: 'climate.targetTemperature', kind: 'Number', max: 23 }],
        state: { 'climate.targetTemperature': { kind: 'Number', number: 22 } },
      }),
    ])
    const boost = actions.find((a) => a.id === 'boost-heat')!
    expect(boost.commands).toEqual([
      { deviceId: 'cl2', command: { deviceType: 'Climate', values: [{ key: 'climate.targetTemperature', kind: 'Number', numberValue: 23 }] } },
    ])
  })

  it('produces no boost-heat action when preset lacks "boost" token and there is no targetTemperature', () => {
    const actions = buildRoomQuickActions([
      dev({
        id: 'cl3',
        deviceType: 'Climate',
        caps: [{ key: 'climate.preset', kind: 'Enum', allowedTokens: ['comfort', 'eco'] }],
        state: {},
      }),
    ])
    expect(ids(actions)).not.toContain('boost-heat')
  })

  it('returns no actions for a sensor-only room', () => {
    expect(buildRoomQuickActions([dev({ id: 's1', deviceType: 'Sensor' })])).toEqual([])
  })

  it('boost-heat uses valve.position (fully open) for a controllable Valve with position cap', () => {
    const actions = buildRoomQuickActions([
      dev({
        id: 'v1',
        deviceType: 'Valve',
        caps: [{ key: 'valve.position', kind: 'Number', max: 100 }],
        state: {},
      }),
    ])
    const boost = actions.find((a) => a.id === 'boost-heat')
    expect(boost).toBeDefined()
    expect(boost!.commands).toEqual([
      {
        deviceId: 'v1',
        command: {
          deviceType: 'Valve',
          values: [{ key: 'valve.position', kind: 'Number', numberValue: 100 }],
        },
      },
    ])
  })

  it('boost-heat uses valve.isOpen (true) for a controllable Valve with only isOpen cap', () => {
    const actions = buildRoomQuickActions([
      dev({
        id: 'v2',
        deviceType: 'Valve',
        caps: [{ key: 'valve.isOpen', kind: 'Toggle' }],
        state: {},
      }),
    ])
    const boost = actions.find((a) => a.id === 'boost-heat')
    expect(boost).toBeDefined()
    expect(boost!.commands).toEqual([
      {
        deviceId: 'v2',
        command: {
          deviceType: 'Valve',
          values: [{ key: 'valve.isOpen', kind: 'Toggle', boolValue: true }],
        },
      },
    ])
  })

  it('boost-heat has 2 commands when room has both a Climate (preset=boost) and a Valve (position)', () => {
    const actions = buildRoomQuickActions([
      dev({
        id: 'cl1',
        deviceType: 'Climate',
        caps: [{ key: 'climate.preset', kind: 'Enum', allowedTokens: ['comfort', 'boost'] }],
        state: {},
      }),
      dev({
        id: 'v1',
        deviceType: 'Valve',
        caps: [{ key: 'valve.position', kind: 'Number', max: 100 }],
        state: {},
      }),
    ])
    const boost = actions.find((a) => a.id === 'boost-heat')
    expect(boost).toBeDefined()
    expect(boost!.commands).toHaveLength(2)
  })

  it.each(['Offline', 'Orphaned'])('offers nothing for a room whose lamps, covers and heating are all %s', (availability) => {
    const gang = { number: 1, sourceId: null, label: 'State', controllable: true }
    const wallSwitch = {
      ...dev({ id: 's1', deviceType: 'Switch', caps: [{ key: 'switch.channels', kind: 'Channel', channels: [gang] } as unknown as Cap], state: {} }),
      basicTilePreferences: { quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'light' },
    } as unknown as TypedDeviceSummary
    const room = [
      dev({ id: 'l1', deviceType: 'Light' }),
      dev({ id: 'c1', deviceType: 'Cover' }),
      dev({ id: 'v1', deviceType: 'Valve', caps: [{ key: 'valve.isOpen', kind: 'Toggle' }], state: {} }),
      dev({ id: 'cl1', deviceType: 'Climate', caps: [{ key: 'climate.preset', kind: 'Enum', allowedTokens: ['boost'] }], state: {} }),
      wallSwitch,
    ]

    expect(ids(buildRoomQuickActions(room))).toEqual(['lights-off', 'lights-on', 'covers-open', 'covers-close', 'boost-heat'])
    expect(buildRoomQuickActions(room.map((device) => ({ ...device, availability }) as TypedDeviceSummary))).toEqual([])
  })

  it('commands only the lamps and covers that can be reached', () => {
    const offline = (device: TypedDeviceSummary) => ({ ...device, availability: 'Offline' }) as TypedDeviceSummary
    const actions = buildRoomQuickActions([
      dev({ id: 'l1', deviceType: 'Light' }),
      offline(dev({ id: 'l2', deviceType: 'Light' })),
      dev({ id: 'c1', deviceType: 'Cover' }),
      offline(dev({ id: 'c2', deviceType: 'Cover' })),
    ])

    expect(actions.map((action) => action.commands.map((command) => command.deviceId))).toEqual([['l1'], ['l1'], ['c1'], ['c1']])
  })
})
