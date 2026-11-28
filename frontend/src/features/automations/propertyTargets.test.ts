import { describe, expect, it } from 'vitest'
import { CapabilityKind, type CapabilityAvailability } from '../../contracts/capabilityAvailability'
import { channelAtomOfTerm, propertyArgumentOfTerm, propertyChoices } from './propertyTargets'

const channels = (key: string): CapabilityAvailability => ({
  key,
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [
    { number: 1, sourceId: 'one', label: 'Left', controllable: true },
    { number: 2, sourceId: 'two', label: 'Right', controllable: true },
  ],
})
const toggle = (key: string): CapabilityAvailability => ({ key, kind: CapabilityKind.Toggle, controllable: true, label: 'On' })

describe('channel atoms as Property<Boolean> sites', () => {
  it.each(['OutletChannel', 'SwitchChannel?'])('reads %s as a Boolean property site', (term) => {
    expect(propertyArgumentOfTerm(term)).toBe('Boolean')
  })

  it.each(['Device', 'Collection<OutletChannel>', 'outletchannel'])('reads %s as no property site', (term) => {
    expect(propertyArgumentOfTerm(term)).toBeNull()
  })

  it('names the device type and key prefix an atom takes, nullable or not, and none for another term', () => {
    expect(channelAtomOfTerm('OutletChannel')).toEqual({ name: 'OutletChannel', deviceType: 'Outlet', path: 'outlet' })
    expect(channelAtomOfTerm('SwitchChannel?')).toEqual({ name: 'SwitchChannel', deviceType: 'Switch', path: 'switch' })
    expect(channelAtomOfTerm('Property<Boolean>')).toBeNull()
    expect(channelAtomOfTerm('LightDevice')).toBeNull()
  })

  it('offers only the members of the atom\'s channel list, not another list\'s or a plain Boolean key', () => {
    const capabilities = [channels('outlet.channels'), toggle('light.isOn'), channels('switch.channels')]

    expect(propertyChoices(capabilities, { argument: 'Boolean', channelPath: 'outlet' }).map((c) => c.key))
      .toEqual(['outlet.channels[1].isOn', 'outlet.channels[2].isOn'])
    expect(propertyChoices(capabilities, { argument: 'Boolean', channelPath: 'switch' }).map((c) => c.key))
      .toEqual(['switch.channels[1].isOn', 'switch.channels[2].isOn'])
    expect(propertyChoices(capabilities, { argument: 'Boolean' }).map((c) => c.key)).toContain('light.isOn')
  })
})
