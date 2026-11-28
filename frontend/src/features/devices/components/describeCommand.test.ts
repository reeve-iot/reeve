import { describe, expect, it } from 'vitest'
import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { buildCommandKeyInfo, describeCommand } from './describeCommand'

const channels: CapabilityAvailability = {
  key: 'outlet.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [
    { number: 1, sourceId: null, label: '', controllable: true },
    { number: 2, sourceId: null, label: 'Espresso', controllable: true },
  ],
}
const brightness: CapabilityAvailability = {
  key: 'light.brightness',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Brightness',
  unit: 'percent',
}
const info = buildCommandKeyInfo([channels, brightness])

function canonical(values: unknown[], commandName = 'composite') {
  return { commandName, payloadJson: JSON.stringify(values) }
}

describe('describeCommand', () => {
  it('names the channel a toggle addressed, the device label when it has one and "Channel N" when it has none', () => {
    const on = { key: 'outlet.channels[1].isOn', kind: 'Toggle', boolValue: true }
    const off = { key: 'outlet.channels[2].isOn', kind: 'Toggle', boolValue: false }

    expect(describeCommand(canonical([on], on.key), info)).toBe('Channel 1 turned on')
    expect(describeCommand(canonical([off], off.key), info)).toBe('Espresso turned off')
  })

  it('reads the stored payload, which carries every unset member as null', () => {
    const stored = {
      key: 'outlet.channels[1].isOn', kind: 'Toggle', boolValue: true, textValue: null, colorValue: null,
      tokenValue: null, numberValue: null, tokensValue: null,
    }

    expect(describeCommand(canonical([stored], stored.key), info)).toBe('Channel 1 turned on')
  })

  it('reads a channel from its index when the device declares none', () => {
    const toggle = { key: 'switch.channels[0].isOn', kind: 'Toggle', boolValue: true }

    expect(describeCommand(canonical([toggle], toggle.key))).toBe('Channel 1 turned on')
  })

  it('formats a number with the descriptor unit', () => {
    const value = { key: 'light.brightness', kind: 'Number', numberValue: 42 }

    expect(describeCommand(canonical([value], value.key), info)).toBe('Brightness set to 42 %')
  })

  it('words an enum value and names the device kind for an on/off command', () => {
    const mode = { key: 'climate.mode', kind: 'Enum', tokenValue: 'SYSTEM_OFF' }
    const light = { key: 'light.isOn', kind: 'Toggle', boolValue: true }

    const heater = { key: 'waterheater.isOn', kind: 'Toggle', boolValue: false }

    expect(describeCommand(canonical([mode], mode.key))).toBe('Mode set to Off')
    expect(describeCommand(canonical([light], light.key))).toBe('Light turned on')
    expect(describeCommand(canonical([heater], heater.key))).toBe('Water heater turned off')
  })

  it('joins a composite command and never prints JSON, even for a document-like text value', () => {
    const schedule = { key: 'climate.schedule', kind: 'Text', textValue: '{"mon":[1,2,3]}' }
    const preset = { key: 'climate.preset', kind: 'OpenEnum', textValue: 'Eco' }

    const text = describeCommand(canonical([schedule, preset]))

    expect(text).toBe('Schedule updated, Preset set to Eco')
    expect(text).not.toMatch(/[{}[\]"]/)
  })

  it('names a vacuum area by its place in the offered list, never by its numeric id', () => {
    const areas: CapabilityAvailability = {
      key: 'vacuum.selectedAreas',
      kind: CapabilityKind.TokenSet,
      controllable: true,
      label: 'Areas',
      allowedTokens: ['Area 11001', 'Kitchen', 'Area 11002'],
    }
    const vacuumInfo = buildCommandKeyInfo([areas])
    const selected = canonical([{ key: 'vacuum.selectedAreas', kind: 'TokenSet', tokensValue: ['Area 11002', 'Kitchen'] }])
    const current = canonical([{ key: 'vacuum.currentArea', kind: 'OpenEnum', textValue: 'Area 11001' }])

    expect(describeCommand(selected, vacuumInfo)).toBe('Areas set to Unnamed area 2, Kitchen')
    expect(describeCommand(current, vacuumInfo)).toBe('Current area set to Unnamed area 1')
  })

  it('uses the names an administrator gave the areas, over the numbered stand-ins', () => {
    const areas: CapabilityAvailability = {
      key: 'vacuum.selectedAreas',
      kind: CapabilityKind.TokenSet,
      controllable: true,
      label: 'Areas',
      allowedTokens: ['Area 11001', 'Kitchen', 'Area 11002'],
    }
    const vacuumInfo = buildCommandKeyInfo([areas])
    const selected = canonical([{ key: 'vacuum.selectedAreas', kind: 'TokenSet', tokensValue: ['Area 11002', 'Kitchen'] }])
    const current = canonical([{ key: 'vacuum.currentArea', kind: 'OpenEnum', textValue: 'Area 11001' }])
    const labels = { 'Area 11001': 'Nursery' }

    expect(describeCommand(selected, vacuumInfo, labels)).toBe('Areas set to Unnamed area 2, Kitchen')
    expect(describeCommand(current, vacuumInfo, labels)).toBe('Current area set to Nursery')
  })

  it('describes a raw property write by its property names', () => {
    const text = describeCommand({ commandName: 'composite', payloadJson: '{"state_l1":true,"brightness":50,"effect":{"a":1}}' })

    expect(text).toBe('Channel 1 turned on, Brightness set to 50, Effect changed')
  })

  it('reads a raw channel property by its own token and a driver\'s ON/OFF text as the toggle it is', () => {
    const text = describeCommand({ commandName: 'composite', payloadJson: '{"state_l2":"ON","State 1":"off","state":"ON"}' })

    expect(text).toBe('Channel 2 turned on, Channel 1 turned off, Turned on')
    expect(describeCommand({ commandName: 'composite', payloadJson: '{"state":true}' })).toBe('Turned on')
  })

  it('names a raw gang key by the gang the descriptor links to its source id, the same name the control shows', () => {
    const linked: CapabilityAvailability = {
      key: 'outlet.channels',
      kind: CapabilityKind.Channel,
      controllable: true,
      label: 'Channels',
      channels: [
        { number: 5, sourceId: 'state_l2', label: 'State', controllable: true },
        { number: 6, sourceId: 'state_l3', label: 'Espresso', controllable: true },
      ],
    }
    const linkedInfo = buildCommandKeyInfo([linked])

    expect(describeCommand({ commandName: 'composite', payloadJson: '{"state_l2":"ON","state_l3":"OFF"}' }, linkedInfo)).toBe(
      'Channel 1 turned on, Espresso turned off',
    )
  })

  it('words a command enum as the action performed, not as a setting that was set', () => {
    const start = { key: 'vacuum.command', kind: 'Enum', tokenValue: 'start' }
    const dock = { key: 'vacuum.command', kind: 'Enum', tokenValue: 'return_to_base' }
    const pause = { key: 'mediaplayer.command', kind: 'Enum', tokenValue: 'pause' }
    const unknown = { key: 'vacuum.command', kind: 'Enum', tokenValue: 'deep_clean' }

    expect(describeCommand(canonical([start]))).toBe('Vacuum started')
    expect(describeCommand(canonical([dock]))).toBe('Vacuum returned to base')
    expect(describeCommand(canonical([pause]))).toMatch(/paused$/)
    expect(describeCommand(canonical([unknown]))).toBe('Sent deep clean command')
    expect(describeCommand({ commandName: 'composite', payloadJson: '{"command":"stop"}' })).toBe('Stopped')
    for (const value of [start, dock, pause, unknown]) expect(describeCommand(canonical([value]))).not.toContain('Command set to')
  })

  it('falls back to the command name when the payload is missing or unreadable', () => {
    expect(describeCommand({ commandName: 'light.colorTemperature', payloadJson: null })).toBe('Color temperature changed')
    expect(describeCommand({ commandName: 'composite', payloadJson: 'not json' })).toBe('Several settings changed')
  })
})
