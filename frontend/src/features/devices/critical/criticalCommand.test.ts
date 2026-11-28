import { describe, expect, it } from 'vitest'
import {
  CapabilityKind,
  canonicalNumber,
  canonicalToggle,
  type CapabilityAvailability,
} from '../../../contracts/capabilityAvailability'
import { criticalItemsOfCommand, criticalItemsOfValues, criticalRequestIdentity } from './criticalCommand'

const power: CapabilityAvailability = {
  key: 'outlet.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power', isCritical: true,
}
const backlight: CapabilityAvailability = {
  key: 'outlet.backlight', kind: CapabilityKind.Toggle, controllable: true, label: 'Backlight', isCritical: false,
}
const setpoint: CapabilityAvailability = {
  key: 'climate.targetTemperature', kind: CapabilityKind.Number, controllable: true, label: 'Target',
  unit: 'celsius', isCritical: true,
}
const gangs: CapabilityAvailability = {
  key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Sockets', isCritical: true,
  channels: [
    { number: 0, sourceId: null, label: 'Server', controllable: true },
    { number: 1, sourceId: null, label: 'Lamp', controllable: true },
  ],
}

const scope = { deviceName: 'Rack', capabilities: [power, backlight, setpoint, gangs] }

describe('critical command items', () => {
  it('names only the critical values a command writes', () => {
    const items = criticalItemsOfCommand('dev', scope, [
      canonicalToggle('outlet.backlight', true),
      canonicalToggle('outlet.isOn', false),
    ])

    expect(items.map((item) => `${item.capabilityLabel}: ${item.valueText}`)).toEqual(['Power: Off'])
    expect(items[0].deviceName).toBe('Rack')
  })

  it('treats a gang as critical when its channel capability is', () => {
    const items = criticalItemsOfCommand('dev', scope, [canonicalToggle('outlet.channels[0].isOn', false)])

    expect(items.map((item) => `${item.capabilityLabel}: ${item.valueText}`)).toEqual(['Server: Off'])
  })

  it('asks for every value when the flags cannot be read', () => {
    const items = criticalItemsOfValues('dev', { deviceName: 'Rack', capabilities: 'unknown' }, { 'outlet.backlight': true })

    expect(items.map((item) => item.capabilityKey)).toEqual(['outlet.backlight'])
  })

  it('asks for nothing when no written capability is flagged', () => {
    expect(criticalItemsOfValues('dev', scope, { 'outlet.backlight': true })).toEqual([])
  })

  it('keeps two values apart even when they display alike', () => {
    const first = criticalItemsOfCommand('dev', scope, [canonicalNumber('climate.targetTemperature', 21.001)])
    const second = criticalItemsOfCommand('dev', scope, [canonicalNumber('climate.targetTemperature', 21.002)])

    expect(first[0].valueText).toBe(second[0].valueText)
    expect(criticalRequestIdentity(first)).not.toBe(criticalRequestIdentity(second))
  })

  it('gives one request the same identity whatever the order of its values', () => {
    const forward = criticalItemsOfCommand('dev', scope, [
      canonicalToggle('outlet.isOn', true),
      canonicalToggle('outlet.channels[1].isOn', true),
    ])
    const backward = criticalItemsOfCommand('dev', scope, [
      canonicalToggle('outlet.channels[1].isOn', true),
      canonicalToggle('outlet.isOn', true),
    ])

    expect(criticalRequestIdentity(forward)).toBe(criticalRequestIdentity(backward))
  })
})
